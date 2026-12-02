using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Account;
using Paddockside.Api.Digests;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Today;

/// <summary>
/// The top of the Home screen (David, 3 Dec 2026, the mobile redesign): what's waiting for you (clients' replies to what you
/// sent), how much more is waiting for the team, what trainers and others sent in the last few days, and this week's social
/// events. Summaries the AI already wrote for the emails are used; nothing new is asked of it here.
/// </summary>
public static class HomeEndpoints
{
    /// <param name="Summary">What it says: the AI's line, or its first words.</param>
    /// <param name="Fresh">Came in within 72 hours.</param>
    /// <param name="Mine">A reply to something this person sent.</param>
    public sealed record WaitingLine(string Title, string Summary, string When, string Path, bool Fresh, bool Mine);

    /// <param name="Count">"38 of 60 places · 9 still to answer".</param>
    public sealed record SocialSoon(Guid Id, string Title, string When, string Count);

    /// <param name="Others">How many more are waiting for the team, beyond <paramref name="Mine"/>.</param>
    public sealed record HomeTop(IReadOnlyList<WaitingLine> Mine, int Others, IReadOnlyList<WaitingLine> FromContacts, IReadOnlyList<SocialSoon> ThisWeek);

    /// <summary>How far back Home shows mail from trainers and others.</summary>
    public static readonly TimeSpan ContactsShown = TimeSpan.FromDays(3);

    public static void MapHomeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/home", Get).RequireAuthorization(StaffPolicy.Name);
        app.MapGet("/api/home/waiting", AllWaiting).RequireAuthorization(StaffPolicy.Name);
    }

    private static IReadOnlyDictionary<string, Guid> Me(ClaimsPrincipal user) =>
        StaffNames.PersonOf(user) is { } me && user.FindFirstValue(ClaimTypes.Email) is { } email
            ? new Dictionary<string, Guid> { [email.Trim().ToLowerInvariant()] = me }
            : new Dictionary<string, Guid>();

    /// <summary>Every client message waiting for a reply, newest first, marked when it's this person's.</summary>
    private static async Task<List<WaitingLine>> WaitingAsync(PaddocksideDbContext db, ClaimsPrincipal user, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var me = StaffNames.PersonOf(user);
        var found = await DigestBuilder.FindAsync(db, DateTimeOffset.MinValue, now.AddSeconds(1), Me(user), cancellationToken, incomingOnly: true);
        var items = await DigestWording.StoredAsync(db, found.Items.Where(i => i.Kind == DigestBuilder.Kind.Waiting).ToList(), cancellationToken);
        return items.OrderByDescending(i => i.At).Select(i => Line(i, now, me is not null && i.For == me)).ToList();
    }

    private static WaitingLine Line(DigestBuilder.Item i, DateTimeOffset now, bool mine)
    {
        var lines = i.Detail.Split('\n');
        return new WaitingLine(i.Title, lines[0], lines.Length > 1 ? lines[^1] : "", i.Path, now - i.At <= Horses.WaitingReplies.Fresh, mine);
    }

    private static async Task<HomeTop> Get(ClaimsPrincipal user, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var waiting = await WaitingAsync(db, user, now, cancellationToken);
        var mine = waiting.Where(w => w.Mine).ToList();

        var recent = await DigestBuilder.FindAsync(db, now - ContactsShown, now.AddSeconds(1), Me(user), cancellationToken, incomingOnly: true);
        var contacts = (await DigestWording.StoredAsync(db, recent.Items.Where(i => i.Kind == DigestBuilder.Kind.Contact).ToList(), cancellationToken))
            .OrderByDescending(i => i.At).Take(5).Select(i => Line(i, now, false)).ToList();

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

        return new HomeTop(mine.Take(10).ToList(), waiting.Count - Math.Min(mine.Count, 10), contacts, week);
    }

    private static async Task<List<WaitingLine>> AllWaiting(ClaimsPrincipal user, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken) =>
        await WaitingAsync(db, user, clock.GetUtcNow(), cancellationToken);
}
