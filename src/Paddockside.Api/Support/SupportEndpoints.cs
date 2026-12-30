using System.Net.Mail;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Account;
using Paddockside.Api.Formatting;
using Paddockside.Api.Health;
using Paddockside.Api.Security;
using Paddockside.Application.Messaging;
using Paddockside.Application.Tenancy;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Support;

/// <summary>
/// The support inbox in the operator console (David, 8 Dec 2026), and the staff's Contact Paddockside form. Replies go from
/// "Paddockside Support" &lt;support@mail.paddockside.com.au&gt; with Reply-To support@paddockside.com.au and the conversation's
/// number in the subject, and only when an operator presses Send.
/// </summary>
public static class SupportEndpoints
{
    public sealed record Counts(int Needs, int Drafts, int Waiting, int Notices);

    public sealed record SupportRow(Guid Id, int Number, string From, string? Business, string Subject, string? Kind, string? Summary, bool Urgent, string Last);

    public sealed record SupportList(Counts Counts, IReadOnlyList<SupportRow> Rows, bool Connected, string? MailboxProblem, string? LastRead);

    public sealed record SupportMessageView(bool Outgoing, string From, string Text, string At, IReadOnlyList<string> Attachments, string? SentBy,
        string? TextHtml = null);

    public sealed record SupportThread(Guid Id, int Number, string Subject, string FromName, string FromEmail, string Source, string Status, string? Kind, bool Urgent,
        string? Summary, string? Reason, string? Draft, string? Details, string? Business, string Waiting, IReadOnlyList<SupportMessageView> Messages, Guid? LeadId = null);

    public sealed record SendRequest(string? Text, int? Seen = null, string? TextHtml = null);

    public sealed record RedraftRequest(string? Note);

    public sealed record FactSheetView(string Text, bool IsDefault, string? Updated);

    public sealed record FactSheetRequest(string? Text);

    public sealed record ContactRequest(string? Subject, string? Message);

    private static readonly Dictionary<string, SupportStatus[]> Tabs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["needs"] = [SupportStatus.NeedsYou], ["drafts"] = [SupportStatus.DraftReady], ["waiting"] = [SupportStatus.Waiting],
        ["notices"] = [SupportStatus.Notice], ["closed"] = [SupportStatus.Closed], ["spam"] = [SupportStatus.Spam],
    };

    public static void MapSupportEndpoints(this IEndpointRouteBuilder app)
    {
        var support = app.MapGroup("/api/ops/inbox").RequireAuthorization(OperatorPolicy.Name);
        support.MapGet("/", List);
        support.MapGet("/count", Count);
        support.MapGet("/fact-sheet", ReadFactSheet);
        support.MapPut("/fact-sheet", SaveFactSheet);
        support.MapGet("/{id:guid}", Read);
        support.MapPost("/{id:guid}/send", Send);
        support.MapPost("/{id:guid}/redraft", Redraft);
        support.MapPost("/{id:guid}/discard", (Guid id, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken ct) => Change(id, identity, c => c.DiscardDraft(clock.GetUtcNow()), ct));
        support.MapPost("/{id:guid}/close", (Guid id, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken ct) => Change(id, identity, c => c.Close(clock.GetUtcNow()), ct));
        support.MapPost("/{id:guid}/reopen", (Guid id, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken ct) => Change(id, identity, c => c.Reopen(clock.GetUtcNow()), ct));
        support.MapPost("/{id:guid}/spam", (Guid id, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken ct) => Change(id, identity, c => c.MarkSpam(clock.GetUtcNow()), ct));
        support.MapPost("/{id:guid}/not-spam", NotSpam);

        app.MapPost("/api/account/contact-paddockside", Contact).RequireAuthorization(StaffPolicy.Name);
    }

    private static async Task<IResult> List(string? tab, PaddocksideIdentityDbContext identity, ISupportMailbox mailbox, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var statuses = Tabs.TryGetValue(tab ?? "needs", out var s) ? s : Tabs["needs"];
        var byStatus = await identity.SupportConversations.GroupBy(c => c.Status).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
        int Of(SupportStatus status) => byStatus.GetValueOrDefault(status);

        var rows = await identity.SupportConversations.AsNoTracking().Where(c => statuses.Contains(c.Status))
            .OrderByDescending(c => c.Urgent && (c.Status == SupportStatus.NeedsYou || c.Status == SupportStatus.DraftReady)).ThenByDescending(c => c.LastMessageAt)
            .Take(200).ToListAsync(cancellationToken);
        var settings = await identity.PlatformSettings.AsNoTracking().Where(x => x.Key.StartsWith("Support.")).ToDictionaryAsync(x => x.Key, x => x.Value, cancellationToken);
        var problem = settings.GetValueOrDefault(SupportCollector.ProblemKey) is { Length: > 0 } p ? p : null;
        var lastRead = DateTimeOffset.TryParse(settings.GetValueOrDefault(SupportCollector.LastReadKey), out var read) ? Words.Recently(read, now) : null;

        return Results.Ok(new SupportList(new Counts(Of(SupportStatus.NeedsYou), Of(SupportStatus.DraftReady), Of(SupportStatus.Waiting), Of(SupportStatus.Notice)),
            rows.Select(c => new SupportRow(c.Id, c.Number, c.FromName, c.TenantName, c.Subject, KindWords(c.Kind), c.Summary, c.Urgent, Words.Recently(c.LastMessageAt, now))).ToList(),
            mailbox.IsConfigured, problem, lastRead));
    }

    private static async Task<IResult> Count(PaddocksideIdentityDbContext identity, CancellationToken cancellationToken) =>
        Results.Ok(new { needs = await identity.SupportConversations.CountAsync(c => c.Status == SupportStatus.NeedsYou || c.Status == SupportStatus.DraftReady, cancellationToken) });

    public static string? KindWords(SupportKind? kind) => kind switch
    {
        SupportKind.Sales => "Sales enquiry", SupportKind.HowTo => "How-to question", SupportKind.Account => "Account or sign-in",
        SupportKind.Billing => "Billing", SupportKind.Problem => "Problem or bug", SupportKind.Feedback => "Feedback",
        SupportKind.Spam => "Spam", SupportKind.Other => "Other", _ => null,
    };

    private static async Task<IResult> Read(Guid id, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (await identity.SupportConversations.AsNoTracking().Include(c => c.Messages).SingleOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } c) return Results.NotFound();
        return Results.Ok(new SupportThread(c.Id, c.Number, c.Subject, c.FromName, c.FromEmail, c.Source.ToString(), c.Status.ToString(), KindWords(c.Kind), c.Urgent,
            c.Summary, c.Reason, c.Draft, c.Details, c.TenantName, Words.Recently(c.StatusSince, now),
            c.Messages.OrderBy(m => m.At).Select(m => new SupportMessageView(m.Outgoing, m.Outgoing ? "Paddockside Support" : $"{m.FromName} <{m.FromEmail}>", m.Text,
                Words.Recently(m.At, now), m.AttachmentNames.Length == 0 ? [] : m.AttachmentNames.Split(", "), m.SentBy, Formatted.Show(m.TextHtml))).ToList(), c.LeadId));
    }

    private static async Task<IResult> Send(Guid id, SendRequest request, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, IEmailSender sender,
        OwnerEmailRenderer renderer, IOptions<SupportOptions> options, Sales.SalesDesk desk, TimeProvider clock, ILogger<SupportRow> logger, CancellationToken cancellationToken)
    {
        var (written, html) = Formatted.Read(request.Text, request.TextHtml);
        var text = written.Trim();
        if (text.Length == 0) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Write the reply first.");
        if (text.Length > SupportMessage.TextLength) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Keep the reply shorter.");
        if (await identity.SupportConversations.Include(c => c.Messages).SingleOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } c) return Results.NotFound();
        if (c.Status == SupportStatus.Notice || !MailAddress.TryCreate(c.FromEmail, out _))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "There's no one to reply to on this one.");
        if (!sender.IsConfigured) return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Email isn't set up, so the reply can't go.");
        // The page says how many messages it showed: a second tab, or a colleague's page, that is out of date can't send the same reply again.
        if (request.Seen is { } seen && seen != c.Messages.Count) return Changed();

        var settings = options.Value;
        var now = clock.GetUtcNow();
        var plain = SupportIntake.Plain(c.Subject);
        var subject = $"Re: {(plain.Length == 0 ? "your message" : plain)} {SupportIntake.Tag(c.Number)}";

        // Thread it to their latest email, with an id of our own their answer will name, so it finds its way back even without the tag.
        var theirs = c.Messages.Where(m => !m.Outgoing && m.MessageId is not null).OrderBy(m => m.At).LastOrDefault();
        var domain = settings.ReplyFrom.Split('@') is [_, var d] ? d : "mail.paddockside.com.au";
        var ours = $"<support-{Guid.NewGuid():N}@{domain}>";
        var headers = new Dictionary<string, string> { ["Message-ID"] = ours };
        if (theirs is not null)
        {
            var chain = $"{theirs.References} {theirs.MessageId}".Trim();
            headers["In-Reply-To"] = theirs.MessageId!;
            headers["References"] = chain.Length <= SupportMessage.ReferencesLength ? chain : chain[^SupportMessage.ReferencesLength..].TrimStart();
        }

        // Record it before it goes, and only if nobody else got there first: a save that fails then means nothing was sent,
        // and two presses at once send once.
        var claimed = await identity.SupportConversations.Where(x => x.Id == id && x.LastMessageAt == c.LastMessageAt)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastMessageAt, now), cancellationToken);
        if (claimed == 0) return Changed();
        var draft = c.Draft;
        var message = new SupportMessage(true, settings.ReplyFromName, settings.ReplyFrom, text, now, messageId: ours, inReplyTo: theirs?.MessageId,
            sentBy: user.FindFirstValue(ClaimTypes.Email) ?? "an operator");
        message.SetFormatted(html);
        c.Add(message);
        identity.SupportMessages.Add(message);
        c.Sent(now);
        await identity.SaveChangesAsync(cancellationToken);

        var rendered = renderer.RenderSupportReply(subject, text, html);
        var result = await sender.SendAsync(new OutboundEmail(settings.ReplyFrom, settings.ReplyFromName, c.FromEmail, c.FromName, settings.ReplyTo, rendered.Subject,
            rendered.Html, rendered.Text, new Dictionary<string, string> { ["purpose"] = "support-reply", ["support"] = c.Number.ToString() }, TrackOpens: false,
            Headers: headers, ReplyToName: settings.ReplyFromName), cancellationToken);
        if (result.Accepted)
        {
            if (c.LeadId is { } leadId) await desk.AnsweredAsync(leadId, message.SentBy!, CancellationToken.None);
            return Results.NoContent();
        }

        logger.LogError("Support reply to #{Number} not accepted: {Error}", c.Number, result.Error);
        c.Messages.Remove(message);
        identity.SupportMessages.Remove(message);
        c.SetDraft(draft ?? "");
        c.Reopen(now);
        await identity.SaveChangesAsync(CancellationToken.None);
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: $"The reply didn't send: {result.Error ?? "the email service refused it"}. Try again.");

        static IResult Changed() => Results.Problem(statusCode: StatusCodes.Status409Conflict,
            title: "This conversation changed since you opened it. Check the latest before sending.");
    }

    private static async Task<IResult> Redraft(Guid id, RedraftRequest request, PaddocksideIdentityDbContext identity, SupportTriage triage, CancellationToken cancellationToken)
    {
        if (!await identity.SupportConversations.AnyAsync(c => c.Id == id, cancellationToken)) return Results.NotFound();
        await triage.SortAsync(id, request.Note, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> NotSpam(Guid id, PaddocksideIdentityDbContext identity, SupportTriage triage, TimeProvider clock, CancellationToken cancellationToken)
    {
        var result = await Change(id, identity, c => c.Reopen(clock.GetUtcNow()), cancellationToken);
        if (result is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent }) return result;
        await triage.SortAsync(id, null, cancellationToken);
        // An operator said it isn't spam: the AI doesn't get to put it back.
        var c = await identity.SupportConversations.SingleAsync(x => x.Id == id, cancellationToken);
        await identity.Entry(c).ReloadAsync(cancellationToken);
        if (c.Status == SupportStatus.Spam)
        {
            c.Reopen(clock.GetUtcNow());
            await identity.SaveChangesAsync(cancellationToken);
        }

        return result;
    }

    private static async Task<IResult> Change(Guid id, PaddocksideIdentityDbContext identity, Action<SupportConversation> change, CancellationToken cancellationToken)
    {
        if (await identity.SupportConversations.SingleOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } c) return Results.NotFound();
        change(c);
        await identity.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ReadFactSheet(PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        var row = await identity.SupportFactSheets.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return row is { Text.Length: > 0 }
            ? Results.Ok(new FactSheetView(row.Text, false, $"{Words.Recently(row.UpdatedAt, clock.GetUtcNow())} by {row.UpdatedBy}"))
            : Results.Ok(new FactSheetView(DefaultFactSheet.Text, true, null));
    }

    private static async Task<IResult> SaveFactSheet(FactSheetRequest request, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        var text = request.Text?.Trim() ?? "";
        if (text.Length > 20_000) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Keep the fact sheet under 20,000 characters.");
        var by = user.FindFirstValue(ClaimTypes.Email) ?? "an operator";
        var now = clock.GetUtcNow();
        if (await identity.SupportFactSheets.SingleOrDefaultAsync(cancellationToken) is { } row) row.Set(text, by, now);
        else identity.SupportFactSheets.Add(new SupportFactSheet(text, by, now));
        await identity.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> Contact(ContactRequest request, ClaimsPrincipal user, ITenantContext tenant, Paddockside.Infrastructure.Persistence.PaddocksideDbContext db,
        SupportIntake intake, SupportTriage triage, TimeProvider clock, CancellationToken cancellationToken)
    {
        var subject = request.Subject?.Trim() ?? "";
        var message = request.Message?.Trim() ?? "";
        if (subject.Length == 0) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Add a subject.");
        if (message.Length == 0) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Write your message.");
        if (subject.Length > 200 || message.Length > 5000) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Keep it under 5,000 characters.");
        if (tenant.TenantId is not { } tenantId || user.FindFirstValue(ClaimTypes.Email) is not { Length: > 0 } email) return Results.Forbid();

        var business = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Name).FirstOrDefaultAsync(cancellationToken);
        var name = await StaffNames.AuthorAsync(user, db, cancellationToken);
        var filed = await intake.ReceiveAsync(new IncomingSupport(SupportSource.App, name, email, null, subject, message, null, null, null, [], clock.GetUtcNow(),
            TenantId: tenantId, TenantName: business, PersonId: StaffNames.PersonOf(user)), cancellationToken);
        await triage.SortAsync(filed.Conversation.Id, null, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>The Support line on the Health board: red when the mailbox can't be read, amber when someone has waited on David over a day.</summary>
    public static async Task<HealthEndpoints.StatusItem> StatusAsync(PaddocksideIdentityDbContext identity, ISupportMailbox mailbox, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await identity.PlatformAlerts.AsNoTracking().AnyAsync(a => a.Kind == SupportCollector.MailboxAlertKind && a.ClearedAt == null, cancellationToken))
            return new("Support", "red", "The support mailbox can't be read");
        var dayAgo = now.AddDays(-1);
        var waiting = await identity.SupportConversations.CountAsync(c => (c.Status == SupportStatus.NeedsYou || c.Status == SupportStatus.DraftReady), cancellationToken);
        var old = await identity.SupportConversations.CountAsync(c => (c.Status == SupportStatus.NeedsYou || c.Status == SupportStatus.DraftReady) && c.StatusSince < dayAgo, cancellationToken);
        if (old > 0) return new("Support", "amber", $"{old} waiting on you for over a day");
        if (!mailbox.IsConfigured) return new("Support", "amber", "Mailbox not connected yet");
        return new("Support", "green", waiting == 0 ? "Nothing waiting" : $"{waiting} waiting on you");
    }
}
