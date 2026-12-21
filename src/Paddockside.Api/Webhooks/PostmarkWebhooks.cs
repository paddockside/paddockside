using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Domain;
using Microsoft.AspNetCore.Http.Features;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Inbound;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Webhooks;

/// <summary>
/// Delivery, open, bounce and spam-complaint events from Postmark, which update the DELIVERY rows
/// (messaging-channels.md §1.5, §2.4).
/// <para>
/// Postmark does not sign webhooks (no HMAC). Its documented protection is HTTP Basic credentials in the webhook
/// URL, so: the credentials are checked in constant time, and an event is applied only when its metadata names a
/// delivery whose stored Postmark message id matches the event's. A forged or replayed event for another
/// delivery, or another tenant, changes nothing.
/// </para>
/// </summary>
public static class PostmarkWebhooks
{
    public const string Path = "/api/webhooks/postmark";

    /// <summary>Postmark inbound: one email per call, attachments included (messaging-channels.md §3).</summary>
    public const string InboundPath = "/api/webhooks/postmark/inbound";

    /// <summary>Postmark accepts inbound mail up to 35 MB; base64 attachments grow that by a third in the JSON.</summary>
    private const long InboundBodyLimit = 60 * 1024 * 1024;

    public static void MapPostmarkWebhooks(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, Handle).AllowAnonymous();
        app.MapPost(InboundPath, HandleInbound).AllowAnonymous();
    }

    /// <summary>
    /// Stores the email exactly as it arrived, queues it, and acknowledges. Interpretation happens off the queue, so
    /// a slow or failing matcher never makes Postmark give up on a message.
    /// </summary>
    private static async Task<IResult> HandleInbound(
        HttpContext http,
        IOptions<PostmarkOptions> options,
        InboundReceiver receiver,
        CancellationToken cancellationToken)
    {
        if (Refuse(http, options.Value) is { } refused) return refused;

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = InboundBodyLimit;
        using var body = new MemoryStream();
        await http.Request.Body.CopyToAsync(body, cancellationToken);

        try
        {
            await receiver.ReceiveAsync(body.GetBuffer().AsMemory(0, (int)body.Length), cancellationToken);
            return Results.Ok();
        }
        catch (FormatException)
        {
            // Not an inbound email at all. 403 is the one status that stops Postmark retrying something that will
            // never parse.
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    /// <summary>The webhook credentials: 404 when none are configured (the endpoint is off), 401 when wrong.</summary>
    private static IResult? Refuse(HttpContext http, PostmarkOptions options)
    {
        var (username, password) = (options.WebhookUsername, options.WebhookPassword);
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password)) return Results.NotFound();
        if (HasCredentials(http.Request, username, password)) return null;
        http.Response.Headers.WWWAuthenticate = "Basic realm=\"postmark\"";
        return Results.Unauthorized();
    }

    private static async Task<IResult> Handle(
        HttpContext http,
        IOptions<PostmarkOptions> options,
        TenantScopedDb tenants,
        TimeProvider clock,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var logger = loggers.CreateLogger(nameof(PostmarkWebhooks));
        if (Refuse(http, options.Value) is { } refused) return refused;

        JsonDocument payload;
        try
        {
            payload = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        using (payload)
        {
            var root = payload.RootElement;
            var recordType = Text(root, "RecordType");
            var messageId = Text(root, "MessageID");
            var metadata = root.TryGetProperty("Metadata", out var m) && m.ValueKind == JsonValueKind.Object ? m : default;
            if (recordType is not null && messageId is not null
                && Guid.TryParse(Text(metadata, "tenantId"), out var mailoutTenantId)
                && Guid.TryParse(Text(metadata, "mailoutRecipientId"), out var recipientId))
            {
                await RecordMailoutAsync(root, recordType, messageId, mailoutTenantId, recipientId, tenants, clock, logger, cancellationToken);
                return Results.Ok();
            }

            if (recordType is not null && messageId is not null
                && Guid.TryParse(Text(metadata, "tenantId"), out var answerTenantId)
                && Guid.TryParse(Text(metadata, "mailoutAnswerId"), out var answerId))
            {
                await RecordAnswerAsync(root, recordType, messageId, answerTenantId, answerId, tenants, clock, logger, cancellationToken);
                return Results.Ok();
            }

            if (recordType is null || messageId is null
                || !Guid.TryParse(Text(metadata, "tenantId"), out var tenantId)
                || !Guid.TryParse(Text(metadata, "deliveryId"), out var deliveryId))
            {
                // Not one of ours (e.g. Postmark's test payload). Acknowledge so Postmark does not retry.
                return Results.Ok();
            }

            await using var db = tenants.For(tenantId);
            var delivery = await db.Deliveries.SingleOrDefaultAsync(d => d.Id == deliveryId && d.ProviderMessageId == messageId, cancellationToken);
            if (delivery is null)
            {
                logger.LogWarning("Postmark {RecordType} for message {MessageId} matched no delivery; ignored.", recordType, messageId);
                return Results.Ok();
            }

            var at = Time(root, "DeliveredAt") ?? Time(root, "ReceivedAt") ?? Time(root, "BouncedAt") ?? clock.GetUtcNow();
            switch (recordType)
            {
                case "Delivery":
                    delivery.Record(DeliveryStatus.Delivered, at);
                    break;

                case "Open":
                    delivery.Record(DeliveryStatus.Opened, at);
                    break;

                case "Bounce":
                    var hard = Text(root, "Type") == "HardBounce"
                               || (root.TryGetProperty("TypeCode", out var code) && code.TryGetInt32(out var c) && c == 1)
                               || (root.TryGetProperty("Inactive", out var inactive) && inactive.ValueKind == JsonValueKind.True);
                    if (!hard) break; // soft and transient bounces are retried by Postmark (§2.4)
                    var why = $"Bounced: {Text(root, "Description") ?? Text(root, "Name") ?? "the address does not accept mail"}";
                    if (await StrikeAsync(db, root, delivery.PartyId, delivery.Address, at, cancellationToken) is { } still)
                        delivery.Remark(still);
                    else
                        delivery.RecordBounce(why, at);
                    break;

                case "SpamComplaint":
                    delivery.Suppress("Marked as spam by the recipient; no more email to this address.", at);
                    await StrikeAsync(db, root, delivery.PartyId, delivery.Address, at, cancellationToken);
                    break;
            }

            await db.SaveChangesAsync(cancellationToken);
            return Results.Ok();
        }
    }

    /// <summary>
    /// What happened to one mailout email. A hard bounce stops email to the address, as for owner updates; marking a
    /// mailout as spam also unsubscribes them from mailouts, which is what they meant.
    /// </summary>
    private static async Task RecordMailoutAsync(JsonElement root, string recordType, string messageId, Guid tenantId, Guid recipientId, TenantScopedDb tenants,
        TimeProvider clock, ILogger logger, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        var recipient = await db.MailoutRecipients.SingleOrDefaultAsync(r => r.Id == recipientId && r.ProviderMessageId == messageId, cancellationToken);
        if (recipient is null)
        {
            logger.LogWarning("Postmark {RecordType} for message {MessageId} matched no mailout recipient; ignored.", recordType, messageId);
            return;
        }

        var at = Time(root, "DeliveredAt") ?? Time(root, "ReceivedAt") ?? Time(root, "BouncedAt") ?? clock.GetUtcNow();
        var party = await db.Parties.SingleAsync(p => p.Id == recipient.PartyId, cancellationToken);
        switch (recordType)
        {
            case "Delivery":
                recipient.Record(MailoutRecipientStatus.Delivered, at);
                break;
            case "Open":
                recipient.Record(MailoutRecipientStatus.Opened, at);
                break;
            case "Bounce":
                var hard = Text(root, "Type") == "HardBounce"
                           || (root.TryGetProperty("TypeCode", out var code) && code.TryGetInt32(out var c) && c == 1)
                           || (root.TryGetProperty("Inactive", out var inactive) && inactive.ValueKind == JsonValueKind.True);
                if (!hard) break;
                if (await StrikeAsync(db, root, party.Id, recipient.Address, at, cancellationToken) is { } still)
                    recipient.Remark(still);
                else
                    recipient.Record(MailoutRecipientStatus.Bounced, at, $"Bounced: {Text(root, "Description") ?? "the address does not accept mail"}");
                break;
            case "SpamComplaint":
                recipient.Record(MailoutRecipientStatus.Bounced, at, "Marked as spam; unsubscribed from mailouts.");
                party.Unsubscribe(at);
                recipient.Unsubscribed(at);
                await Mailouts.MailoutEndpoints.RecordOnListsAsync(db, party.Id, recipient.MailoutId, at, cancellationToken);
                break;
            case "SubscriptionChange":
                if (root.TryGetProperty("SuppressSending", out var suppress) && suppress.ValueKind == JsonValueKind.True)
                {
                    party.Unsubscribe(at);
                    recipient.Unsubscribed(at);
                    await Mailouts.MailoutEndpoints.RecordOnListsAsync(db, party.Id, recipient.MailoutId, at, cancellationToken);
                }

                break;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>What happened to staff's answer to someone's reply. A hard bounce or a complaint stops email to that address.</summary>
    private static async Task RecordAnswerAsync(JsonElement root, string recordType, string messageId, Guid tenantId, Guid answerId, TenantScopedDb tenants,
        TimeProvider clock, ILogger logger, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        var answer = await db.MailoutAnswers.SingleOrDefaultAsync(a => a.Id == answerId && a.ProviderMessageId == messageId, cancellationToken);
        if (answer is null)
        {
            logger.LogWarning("Postmark {RecordType} for message {MessageId} matched no mailout answer; ignored.", recordType, messageId);
            return;
        }

        var at = Time(root, "DeliveredAt") ?? Time(root, "ReceivedAt") ?? Time(root, "BouncedAt") ?? clock.GetUtcNow();
        switch (recordType)
        {
            case "Delivery":
                answer.Record(MailoutRecipientStatus.Delivered, at);
                break;
            case "Open":
                answer.Record(MailoutRecipientStatus.Opened, at);
                break;
            case "Bounce" when IsHard(root):
                if (await StrikeAsync(db, root, answer.PartyId, answer.ToAddress, at, cancellationToken) is { } still)
                    answer.Remark(still);
                else
                    answer.Record(MailoutRecipientStatus.Bounced, at, $"Bounced: {Text(root, "Description") ?? "the address does not accept mail"}");
                break;
            case "SpamComplaint":
                answer.Record(MailoutRecipientStatus.Bounced, at, "Marked as spam.");
                await StrikeAsync(db, root, answer.PartyId, answer.ToAddress, at, cancellationToken);
                break;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static bool IsHard(JsonElement root) => Text(root, "Type") == "HardBounce"
        || (root.TryGetProperty("TypeCode", out var code) && code.TryGetInt32(out var c) && c == 1)
        || (root.TryGetProperty("Inactive", out var inactive) && inactive.ValueKind == JsonValueKind.True);

    /// <summary>
    /// A hard bounce or complaint stops email to the address Postmark names (or, if it names none, every address the email
    /// went to). An email to someone's main and second address together can bounce at one and still reach them at the
    /// other: then this returns a note saying so, and the send isn't marked bounced. Null when it reached none of them.
    /// </summary>
    private static async Task<string?> StrikeAsync(PaddocksideDbContext db, JsonElement root, Guid partyId, string? sentTo, DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        var went = EmailList.Split(sentTo);
        var named = Text(root, "Email") is { Length: > 0 } one ? one.Trim() : null;
        var struck = named is not null ? [named] : went;
        var party = await db.Parties.SingleOrDefaultAsync(p => p.Id == partyId, cancellationToken);
        if (party is null) return null;
        foreach (var address in struck) party.MarkUndeliverable(address, at);

        var still = went.Where(a => party.SendableEmails.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();
        return still.Count == 0 ? null : $"{string.Join(", ", struck)} bounced; still reaching {string.Join(", ", still)}";
    }

    private static bool HasCredentials(HttpRequest request, string username, string password)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;

        byte[] supplied;
        try
        {
            supplied = Convert.FromBase64String(header["Basic ".Length..].Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = Encoding.UTF8.GetBytes($"{username}:{password}");
        return CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        Text(element, name) is { } text && DateTimeOffset.TryParse(text, out var at) ? at : null;
}
