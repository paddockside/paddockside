using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Account;
using Paddockside.Api.Audit;
using Paddockside.Api.Digests;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Today;

/// <summary>
/// The top of the Home screen (David, 3 Dec 2026, the mobile redesign; reworked 29 Dec 2026): what's waiting for you
/// (clients' replies to what you sent), how much more is waiting for the team, what the team sent and trainers wrote
/// lately, and this week's social events. A waiting message can be set aside for everyone and put back; one nobody has
/// dealt with in a week moves to Older. Summaries the AI already wrote for the emails are used; nothing new is asked of it.
/// </summary>
public static class HomeEndpoints
{
    /// <param name="Summary">What it says: the AI's line, or its first words.</param>
    /// <param name="Fresh">Came in within 72 hours.</param>
    /// <param name="Mine">A reply to something this person sent.</param>
    /// <param name="Key">"stream:…" for a message on a horse, "reply:…" for a reply to a mailout or invitation: what's set aside or put back.</param>
    /// <param name="SetAside">Who said it needs no reply ("a colleague" before that was kept); null while it waits.</param>
    public sealed record WaitingLine(string Title, string Summary, string When, string Path, bool Fresh, bool Mine, string Key, string? SetAside = null);

    /// <param name="Count">"38 of 60 places · 9 still to answer".</param>
    public sealed record SocialSoon(Guid Id, string Title, string When, string Count);

    /// <summary>Something sent, or that came in from a trainer or an invitation.</summary>
    /// <param name="Note">"9 have opened it", or when.</param>
    public sealed record LatelyLine(string Title, string Detail, string? Note, string Path);

    /// <param name="Others">How many more are waiting for the team, beyond <paramref name="Mine"/>.</param>
    /// <param name="Older">This person's: unanswered for a week, or set aside in the last month.</param>
    /// <param name="OthersOlder">How many for the rest of the team have waited over a week.</param>
    public sealed record HomeTop(IReadOnlyList<WaitingLine> Mine, int Others, IReadOnlyList<WaitingLine> Older, int OthersOlder, IReadOnlyList<LatelyLine> Lately,
        IReadOnlyList<SocialSoon> ThisWeek, string? FirstName, bool ShowGuide, bool CanSetAside);

    public sealed record WaitingPage(IReadOnlyList<WaitingLine> Waiting, IReadOnlyList<WaitingLine> Older, bool CanSetAside);

    public sealed record KeyRequest(string? Key);

    /// <summary>How long a message waits before it moves to Older by itself (David, 29 Dec 2026).</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromDays(7);

    /// <summary>How long one set aside is listed under Older; it stays on its own page for good.</summary>
    public static readonly TimeSpan SetAsideShown = TimeSpan.FromDays(30);

    /// <summary>How far back Home shows what was sent and what came in from trainers and others.</summary>
    public static readonly TimeSpan LatelyShown = TimeSpan.FromDays(7);

    private static readonly string[] CanSetAside = [nameof(MemberRole.Coordinator), nameof(MemberRole.Manager), nameof(MemberRole.TenantAdmin)];

    public static void MapHomeEndpoints(this IEndpointRouteBuilder app)
    {
        var home = app.MapGroup("/api/home").RequireAuthorization(StaffPolicy.Name);
        home.MapGet("/", Get);
        home.MapGet("/waiting", AllWaiting);
        home.MapPost("/waiting/set-aside", SetAside);
        home.MapPost("/waiting/put-back", PutBack);
        home.MapPost("/guide/hide", HideGuide);
    }

    private static bool MaySetAside(ClaimsPrincipal user) => CanSetAside.Contains(user.FindFirstValue(SessionClaims.Role));

    private static string? EmailOf(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Email)?.Trim().ToLowerInvariant();

    private static IReadOnlyDictionary<string, Guid> Me(ClaimsPrincipal user) =>
        StaffNames.PersonOf(user) is { } me && EmailOf(user) is { } email ? new Dictionary<string, Guid> { [email] = me } : new Dictionary<string, Guid>();

    /// <summary>Every client message waiting for a reply, newest first, marked when it's this person's; and those a week old or more.</summary>
    private static async Task<(List<WaitingLine> Recent, List<WaitingLine> Old)> WaitingAsync(PaddocksideDbContext db, ClaimsPrincipal user, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var me = StaffNames.PersonOf(user);
        var found = await DigestBuilder.FindAsync(db, DateTimeOffset.MinValue, now.AddSeconds(1), Me(user), cancellationToken, incomingOnly: true);
        var items = (await DigestWording.StoredAsync(db, found.Items.Where(i => i.Kind == DigestBuilder.Kind.Waiting).ToList(), cancellationToken))
            .OrderByDescending(i => i.At).ToLookup(i => now - i.At < Stale);
        WaitingLine Line(DigestBuilder.Item i)
        {
            var lines = i.Detail.Split('\n');
            return new WaitingLine(i.Title, lines[0], lines.Length > 1 ? lines[^1] : "", i.Path, now - i.At <= Horses.WaitingReplies.Fresh, me is not null && i.For == me, i.Key!);
        }

        return (items[true].Select(Line).ToList(), items[false].Select(Line).ToList());
    }

    /// <summary>What was set aside in the last month, the latest first.</summary>
    private static async Task<List<WaitingLine>> SetAsideAsync(PaddocksideDbContext db, ClaimsPrincipal user, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - SetAsideShown;
        var me = StaffNames.PersonOf(user);
        var myEmail = EmailOf(user);
        var found = new List<(DateTimeOffset At, WaitingLine Line)>();

        var messages = await db.StreamItems.AsNoTracking().Where(i => i.NoReplyNeededAt >= since)
            .Select(i => new { i.Id, i.HorseId, i.EventId, i.AuthorName, i.Body, i.Title, i.RecordedAt, i.InReplyToId, At = i.NoReplyNeededAt!.Value, By = i.NoReplyNeededBy })
            .ToListAsync(cancellationToken);
        var horseIds = messages.Select(m => m.HorseId).Distinct().ToList();
        var horses = await db.Horses.AsNoTracking().Where(h => horseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.Name, cancellationToken);
        var eventIds = messages.Where(m => m.EventId != null).Select(m => m.EventId!.Value).Distinct().ToList();
        var events = await db.Events.AsNoTracking().Where(e => eventIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Title, cancellationToken);
        var repliedTo = messages.Where(m => m.InReplyToId != null).Select(m => m.InReplyToId!.Value).Distinct().ToList();
        var senders = await db.StreamItems.AsNoTracking().Where(i => repliedTo.Contains(i.Id) && i.SentByPersonId != null)
            .ToDictionaryAsync(i => i.Id, i => i.SentByPersonId!.Value, cancellationToken);
        foreach (var m in messages)
        {
            var on = horses.GetValueOrDefault(m.HorseId) ?? "A horse";
            if (m.EventId is { } e && events.TryGetValue(e, out var title)) on = $"{on} · {title}";
            var mine = me is not null && m.InReplyToId is { } r && senders.TryGetValue(r, out var sender) && sender == me;
            found.Add((m.At, new WaitingLine($"{m.AuthorName ?? "A client"} on {on}", DigestBuilder.Excerpt(m.Body.Length > 0 ? m.Body : m.Title ?? ""), Words.Recently(m.RecordedAt, now),
                m.EventId is { } id ? $"events/{id}" : $"horses/{m.HorseId}", false, mine, $"stream:{m.Id}", m.By ?? "a colleague")));
        }

        var replies = await db.MailoutReplies.AsNoTracking().Where(r => r.SetAsideBy != null && r.HandledAt >= since)
            .Join(db.Mailouts.AsNoTracking(), r => r.MailoutId, m => m.Id, (r, m) => new { Reply = r, m.Subject, m.SocialEventId, m.SentBy })
            .ToListAsync(cancellationToken);
        var socialIds = replies.Where(r => r.SocialEventId != null).Select(r => r.SocialEventId!.Value).Distinct().ToList();
        var socials = await db.SocialEvents.AsNoTracking().Where(e => socialIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Title, cancellationToken);
        var partyIds = replies.Select(r => r.Reply.PartyId).Distinct().ToList();
        var names = await db.Parties.AsNoTracking().Where(p => partyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.DisplayName, cancellationToken);
        foreach (var r in replies)
        {
            var about = r.SocialEventId is { } s ? socials.GetValueOrDefault(s) ?? r.Subject : r.Subject;
            found.Add((r.Reply.HandledAt!.Value, new WaitingLine($"{names.GetValueOrDefault(r.Reply.PartyId) ?? r.Reply.FromAddress} replied about {about}",
                DigestBuilder.Excerpt(r.Reply.Body), Words.Recently(r.Reply.ReceivedAt, now), r.SocialEventId is { } social ? $"social/{social}#messages-heading" : $"mailouts/{r.Reply.MailoutId}",
                false, me is not null && myEmail == r.SentBy.Trim().ToLowerInvariant(), $"reply:{r.Reply.Id}", r.Reply.SetAsideBy)));
        }

        return found.OrderByDescending(x => x.At).Select(x => x.Line).ToList();
    }

    private static async Task<HomeTop> Get(ClaimsPrincipal user, PaddocksideDbContext db, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var (recent, old) = await WaitingAsync(db, user, now, cancellationToken);
        var mine = recent.Where(w => w.Mine).Take(10).ToList();
        var older = old.Where(w => w.Mine).Concat((await SetAsideAsync(db, user, now, cancellationToken)).Where(w => w.Mine)).ToList();

        var today = Words.FromLocal(Words.Local(now).Date);
        var socials = await db.SocialEvents.AsNoTracking()
            .Where(e => e.StartsAt >= today && e.StartsAt < today.AddDays(8) && e.Status != SocialStatus.Cancelled && e.ArchivedAt == null)
            .OrderBy(e => e.StartsAt).ToListAsync(cancellationToken);
        var ids = socials.Select(e => e.Id).ToList();
        var attendees = (await db.SocialAttendees.AsNoTracking().Where(a => ids.Contains(a.SocialEventId)).ToListAsync(cancellationToken)).ToLookup(a => a.SocialEventId);
        var week = socials.Select(e =>
        {
            var s = Social.SocialEndpoints.Summary(e, attendees[e.Id].ToList(), now);
            var count = string.Join(" · ", new[]
            {
                s.Places is { } places ? $"{s.Coming} of {places} places" : $"{s.Coming} coming",
                s.Invited > 0 ? $"{s.Invited} still to answer" : null,
            }.Where(x => x is not null));
            return new SocialSoon(e.Id, e.Title, s.When, count);
        }).ToList();

        var person = StaffNames.PersonOf(user);
        var name = person is null ? null
            : await db.StaffSignatures.AsNoTracking().Where(s => s.PersonId == person).Select(s => s.Name).SingleOrDefaultAsync(cancellationToken);
        if (person is not null && string.IsNullOrWhiteSpace(name))
        {
            var tenantId = await db.Tenants.Select(t => t.Id).SingleAsync(cancellationToken);
            name = await identity.Memberships.AsNoTracking().Where(m => m.PersonId == person && m.TenantId == tenantId && m.Name != null).Select(m => m.Name).FirstOrDefaultAsync(cancellationToken);
        }

        var showGuide = person is not null && await identity.Users.AsNoTracking().AnyAsync(p => p.Id == person && p.HomeGuideHiddenAt == null, cancellationToken);
        return new HomeTop(mine, recent.Count - mine.Count, older, old.Count(w => !w.Mine), await LatelyAsync(db, user, now, cancellationToken), week,
            name?.Trim().Split(' ')[0] is { Length: > 0 } first ? first : null, showGuide, MaySetAside(user));
    }

    /// <summary>What the team sent, mail from trainers and others, and clients' answers to invitations: up to four of each, newest first.</summary>
    private static async Task<List<LatelyLine>> LatelyAsync(PaddocksideDbContext db, ClaimsPrincipal user, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var from = now - LatelyShown;
        var found = await DigestBuilder.FindAsync(db, from, now.AddSeconds(1), Me(user), cancellationToken);
        var lines = new List<(DateTimeOffset At, LatelyLine Line)>();

        var sent = found.Items.Where(i => i.Kind == DigestBuilder.Kind.Sent).Take(4).ToList();
        var sentIds = sent.Where(i => i.SentId != null).Select(i => i.SentId!.Value).ToList();
        // One person can be told by email and in the app: each is counted once.
        var opened = (await db.Deliveries.AsNoTracking()
                .Where(d => sentIds.Contains(d.StreamItemId) && (d.Status == DeliveryStatus.Opened || d.Status == DeliveryStatus.Replied))
                .Select(d => new { Id = d.StreamItemId, d.PartyId }).Distinct().ToListAsync(cancellationToken))
            .Concat(await db.MailoutRecipients.AsNoTracking().Where(r => sentIds.Contains(r.MailoutId) && r.Status == MailoutRecipientStatus.Opened)
                .Select(r => new { Id = r.MailoutId, r.PartyId }).ToListAsync(cancellationToken))
            .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Count());
        foreach (var i in sent)
        {
            var count = i.SentId is { } id ? opened.GetValueOrDefault(id) : 0;
            lines.Add((i.At, new LatelyLine(i.Title, i.Detail, count == 0 ? null : count == 1 ? "1 person has opened it" : $"{count} people have opened it", i.Path)));
        }

        var contacts = await DigestWording.StoredAsync(db, found.Items.Where(i => i.Kind == DigestBuilder.Kind.Contact).Take(4).ToList(), cancellationToken);
        foreach (var i in contacts)
        {
            var parts = i.Detail.Split('\n');
            lines.Add((i.At, new LatelyLine(i.Title, parts[0], parts.Length > 1 ? parts[^1] : null, i.Path)));
        }

        var answers = await db.SocialAttendees.AsNoTracking().Where(a => a.AnsweredBy == "them" && a.UpdatedAt >= from)
            .Join(db.SocialEvents.AsNoTracking().Where(e => e.Status != SocialStatus.Cancelled && e.ArchivedAt == null), a => a.SocialEventId, e => e.Id,
                (a, e) => new { e.Id, e.Title, a.Status, a.UpdatedAt }).ToListAsync(cancellationToken);
        foreach (var g in answers.GroupBy(a => a.Id).OrderByDescending(g => g.Max(a => a.UpdatedAt)).Take(4))
        {
            var latest = g.Max(a => a.UpdatedAt);
            var coming = g.Count(a => a.Status == AttendeeStatus.Coming);
            lines.Add((latest, new LatelyLine(g.First().Title, $"{(g.Count() == 1 ? "1 person" : $"{g.Count()} people")} answered the invitation, {coming} coming",
                Words.Recently(latest, now), $"social/{g.Key}")));
        }

        return lines.OrderByDescending(x => x.At).Take(8).Select(x => x.Line).ToList();
    }

    private static async Task<WaitingPage> AllWaiting(ClaimsPrincipal user, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var (recent, old) = await WaitingAsync(db, user, now, cancellationToken);
        return new WaitingPage(recent, [.. old, .. await SetAsideAsync(db, user, now, cancellationToken)], MaySetAside(user));
    }

    private static (string Kind, Guid Id)? Read(string? key) =>
        key?.Split(':') is [("stream" or "reply") and var kind, var id] && Guid.TryParse(id, out var guid) ? (kind, guid) : null;

    /// <summary>One message needs no reply: it stops waiting for everyone, and is kept where it is. Nothing is sent.</summary>
    private static async Task<IResult> SetAside(KeyRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!MaySetAside(user)) return Forbidden();
        if (Read(request.Key) is not var (kind, id)) return Results.NotFound();
        var (now, by) = (clock.GetUtcNow(), await StaffNames.AuthorAsync(user, db, cancellationToken));
        if (kind == "reply")
        {
            if (await db.MailoutReplies.SingleOrDefaultAsync(r => r.Id == id, cancellationToken) is not { } reply) return Results.NotFound();
            if (!reply.Waiting) return Results.NoContent();
            reply.SetAside(by, now);
            await db.SaveChangesAsync(cancellationToken);
            await audit.RecordAsync(reply.TenantId, "message.no-reply-needed", $"Said no reply is needed to {reply.FromAddress}", "MailoutReply", id, cancellationToken: cancellationToken);
            return Results.NoContent();
        }

        if (await MessageAsync(db, id, cancellationToken) is not { } message) return Results.NotFound();
        if (message.NoReplyNeededAt is not null) return Results.NoContent();
        message.NoReplyNeeded(now, by);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(message.TenantId, "message.no-reply-needed", $"Said no reply is needed to {message.AuthorName ?? "a client"}", "StreamItem", id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>One set aside waits for a reply again, for everyone; unless it has been answered since.</summary>
    private static async Task<IResult> PutBack(KeyRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, CancellationToken cancellationToken)
    {
        if (!MaySetAside(user)) return Forbidden();
        if (Read(request.Key) is not var (kind, id)) return Results.NotFound();
        if (kind == "reply")
        {
            if (await db.MailoutReplies.SingleOrDefaultAsync(r => r.Id == id, cancellationToken) is not { } reply) return Results.NotFound();
            if (reply.Waiting) return Results.NoContent();
            if (reply.SetAsideBy is null || await db.MailoutAnswers.AnyAsync(a => a.RecipientId == reply.RecipientId && a.CreatedAt > reply.ReceivedAt, cancellationToken))
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "This one has been answered, so it isn't waiting any more.");
            reply.WaitAgain();
            await db.SaveChangesAsync(cancellationToken);
            await audit.RecordAsync(reply.TenantId, "message.put-back", $"Put {reply.FromAddress}'s reply back to be answered", "MailoutReply", id, cancellationToken: cancellationToken);
            return Results.NoContent();
        }

        if (await MessageAsync(db, id, cancellationToken) is not { } message) return Results.NotFound();
        if (message.NoReplyNeededAt is null) return Results.NoContent();
        message.WaitAgain();
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(message.TenantId, "message.put-back", $"Put {message.AuthorName ?? "a client"}'s message back to be answered", "StreamItem", id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    private static Task<StreamItem?> MessageAsync(PaddocksideDbContext db, Guid id, CancellationToken cancellationToken) =>
        db.StreamItems.SingleOrDefaultAsync(i => i.Id == id && i.Kind == StreamItemKind.Message && i.Direction == StreamItemDirection.Inbound, cancellationToken);

    private static IResult Forbidden() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can read messages but not set them aside.");

    /// <summary>"Got it, hide this": the guide stays away for this person, on every device.</summary>
    private static async Task<IResult> HideGuide(ClaimsPrincipal user, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (StaffNames.PersonOf(user) is { } person)
        {
            var now = clock.GetUtcNow();
            await identity.Users.Where(p => p.Id == person && p.HomeGuideHiddenAt == null).ExecuteUpdateAsync(s => s.SetProperty(p => p.HomeGuideHiddenAt, now), cancellationToken);
        }

        return Results.NoContent();
    }
}
