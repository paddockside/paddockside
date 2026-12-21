using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Paddockside.Application.Messaging;

namespace Paddockside.Infrastructure.Email;

/// <summary>
/// Postmark settings, section "Postmark". In Azure the values come from Key Vault (secrets
/// <c>Postmark--ServerToken</c>, <c>Postmark--WebhookUsername</c>, <c>Postmark--WebhookPassword</c>).
/// Locally the server token may be Postmark's test token <c>POSTMARK_API_TEST</c>, which exercises the API without
/// delivering anything.
/// </summary>
public sealed class PostmarkOptions
{
    public const string Section = "Postmark";

    public string? ServerToken { get; set; }

    /// <summary>Postmark has no webhook signatures; it sends these as HTTP Basic credentials in the webhook URL.</summary>
    public string? WebhookUsername { get; set; }

    public string? WebhookPassword { get; set; }

    /// <summary>The transactional stream.</summary>
    public string MessageStream { get; set; } = "outbound";

    /// <summary>
    /// The broadcast stream for mailouts (Postmark: Servers → your server → Message Streams → Broadcasts). Unset, no
    /// mailout can be sent: Postmark doesn't allow promotional email on the transactional stream.
    /// </summary>
    public string? BroadcastStream { get; set; }
}

/// <summary>Sends through Postmark's single-email API. Reports provider errors rather than throwing.</summary>
public sealed class PostmarkEmailSender(HttpClient http, IOptions<PostmarkOptions> options, ILogger<PostmarkEmailSender> logger) : IEmailSender
{
    // Postmark error codes that will never succeed on retry for this recipient.
    private static readonly HashSet<int> PermanentRecipientErrors =
    [
        300, // invalid email request (e.g. a malformed address)
        406, // inactive recipient: Postmark suppressed the address after a hard bounce or complaint
    ];

    // The From address, not the recipient: its domain isn't in our Postmark account, or isn't verified there.
    private static readonly HashSet<int> SenderErrors = [400, 401];

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.ServerToken);

    public bool CanBroadcast => IsConfigured && !string.IsNullOrWhiteSpace(options.Value.BroadcastStream);

    public async Task<EmailSendResult> SendAsync(OutboundEmail email, CancellationToken cancellationToken)
    {
        if (!IsConfigured) return EmailSendResult.Failed("Email is not configured (no Postmark server token).", permanent: false);
        if (email.Broadcast && !CanBroadcast) return EmailSendResult.Failed("Mailouts need Postmark's broadcast stream, which isn't set up.", permanent: false);

        using var request = new HttpRequestMessage(HttpMethod.Post, "email")
        {
            Content = JsonContent.Create(new PostmarkEmail(
                Mailbox(email.FromName, email.FromAddress),
                string.Join(", ", email.AllTo.Select(a => Mailbox(email.ToName, a))),
                // A reply address that can never exist (the demo's .test domain) is left off: filters treat it as forgery.
                EmailAddresses.CanReceive(email.ReplyTo) ? Mailbox(email.ReplyToName ?? "", email.ReplyTo) : null,
                email.Subject,
                email.HtmlBody,
                email.TextBody,
                email.Broadcast ? options.Value.BroadcastStream! : options.Value.MessageStream,
                email.TrackOpens,
                email.Metadata,
                email.Headers?.Select(h => new PostmarkHeader(h.Key, h.Value)).ToList(),
                email.Attachments is { Count: > 0 } files
                    ? files.Select(f => new PostmarkAttachment(f.Name, Convert.ToBase64String(f.Content), f.ContentType)).ToList()
                    : null)),
        };
        request.Headers.Add("X-Postmark-Server-Token", options.Value.ServerToken);
        request.Headers.Accept.ParseAdd("application/json");

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadFromJsonAsync<PostmarkResponse>(cancellationToken);

            if (response.IsSuccessStatusCode && body is { ErrorCode: 0, MessageID: { Length: > 0 } id })
                return EmailSendResult.Sent(id);

            var error = $"Postmark {(int)response.StatusCode}, code {body?.ErrorCode}: {body?.Message}";
            var permanent = response.StatusCode == HttpStatusCode.UnprocessableEntity && body is not null && PermanentRecipientErrors.Contains(body.ErrorCode);
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body is not null && SenderErrors.Contains(body.ErrorCode))
                return new EmailSendResult(false, null, false, error, SenderRefused: true);
            if (!permanent) logger.LogWarning("Email not accepted; will retry. {Error}", error);
            return EmailSendResult.Failed(error, permanent);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            logger.LogWarning(ex, "Could not reach Postmark; will retry.");
            return EmailSendResult.Failed($"Could not reach Postmark: {ex.Message}", permanent: false);
        }
    }

    /// <summary>"Display Name" &lt;address&gt;, with the name quoted so commas and brackets are safe.</summary>
    private static string Mailbox(string name, string address) =>
        string.IsNullOrWhiteSpace(name) ? address : $"\"{name.Replace("\\", "\\\\").Replace("\"", "\\\"")}\" <{address}>";

    private sealed record PostmarkEmail(
        string From,
        string To,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReplyTo,
        string Subject,
        string HtmlBody,
        string TextBody,
        string MessageStream,
        bool TrackOpens,
        IReadOnlyDictionary<string, string> Metadata,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PostmarkHeader>? Headers,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PostmarkAttachment>? Attachments);

    private sealed record PostmarkHeader(string Name, string Value);

    private sealed record PostmarkAttachment(string Name, string Content, string ContentType);

    private sealed record PostmarkResponse(
        [property: JsonPropertyName("ErrorCode")] int ErrorCode,
        [property: JsonPropertyName("Message")] string? Message,
        [property: JsonPropertyName("MessageID")] string? MessageID);
}
