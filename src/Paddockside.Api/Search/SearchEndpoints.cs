using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Search;

/// <summary>
/// Search, at the top of every screen (David, 3 Dec 2026, the mobile redesign; stage A): by name. Clients (by name or email
/// address), with what's gone back and forth with the closest matches; then horses, events, social events and client lists.
/// Every word typed has to match, in any order ("david rei" finds David Reichard).
/// </summary>
public static class SearchEndpoints
{
    /// <param name="In">They wrote to us; otherwise we sent it.</param>
    /// <param name="Waiting">Theirs, and nobody has answered it yet.</param>
    public sealed record Activity(bool In, string Title, string Detail, string When, string Path, bool Waiting = false);

    /// <param name="Detail">"Owns 3 horses · last wrote Monday".</param>
    /// <param name="Latest">The latest to and fro, for the closest few clients.</param>
    public sealed record ClientHit(Guid Id, string Name, string Detail, IReadOnlyList<Activity> Latest);

    /// <param name="Kind">"Horse", "Event", "Social", "List".</param>
    public sealed record Hit(string Kind, Guid Id, string Title, string Detail, string Path);

    /// <param name="Messages">Messages with every word in them (stage B, 3 Dec 2026): updates, client and trainer mail, replies to emails.</param>
    public sealed record SearchResults(string Query, IReadOnlyList<ClientHit> Clients, IReadOnlyList<Hit> Others, IReadOnlyList<Activity>? Messages = null);

    private const int MostClients = 6, WithActivity = 3, MostOfEach = 5, LatestShown = 3, MostMessages = 8;

    public static void MapSearchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/search", SearchAsync).RequireAuthorization(StaffPolicy.Name);
        app.MapGet("/api/clients/{id:guid}/latest", ClientLatestAsync).RequireAuthorization(StaffPolicy.Name);
    }

    private static string[] Terms(string? q) =>
        (q ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(t => t.Length > 0).Take(5).ToArray();

    private static async Task<IResult> SearchAsync(string? q, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var terms = Terms(q);
        if (terms.Length == 0 || string.Concat(terms).Length < 2) return Results.Ok(new SearchResults(q ?? "", [], []));
        var now = clock.GetUtcNow();

        // Clients: every word in the name, or one word that's part of an email address.
        var parties = db.Parties.AsNoTracking().AsQueryable();
        foreach (var t in terms) parties = parties.Where(p => p.DisplayName.Contains(t));
        var byName = await parties.OrderBy(p => p.DisplayName).Take(40).Select(p => p.Id).ToListAsync(cancellationToken);
        var byEmail = terms.Length == 1 && terms[0].Length >= 3
            ? await db.Parties.AsNoTracking().Where(p => p.Contacts.Any(c => c.Kind == ContactKind.Email && c.Value.Contains(terms[0]))).Take(20).Select(p => p.Id).ToListAsync(cancellationToken)
            : [];
        var ids = byName.Concat(byEmail).Distinct().ToList();
        var clientIds = ids.Count == 0 ? [] : await Clients.ClientEndpoints.ClientsAmongAsync(db, ids, cancellationToken);
        var found = await db.Parties.AsNoTracking().Where(p => clientIds.Contains(p.Id)).ToListAsync(cancellationToken);
        var first = terms[0];
        var clients = found
            .OrderBy(p => p.DisplayName.StartsWith(first, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(p => p.DisplayName)
            .Take(MostClients).ToList();

        var horses = await db.Horses.AsNoTracking().Include(h => h.Interests).Include(h => h.ManagementPeriods).AsSplitQuery().ToListAsync(cancellationToken);
        var owned = clients.ToDictionary(c => c.Id, c => horses.Where(h => h.Interests.Any(i => i.PartyId == c.Id && i.IsActive)).ToList());

        var clientHits = new List<ClientHit>();
        for (var n = 0; n < clients.Count; n++)
        {
            var c = clients[n];
            var latest = n < WithActivity ? await LatestAsync(db, c, owned[c.Id], now, cancellationToken) : [];
            var lastIn = latest.FirstOrDefault(a => a.In);
            var detail = string.Join(" · ", new[]
            {
                owned[c.Id].Count switch { 0 => "Client", 1 => $"Owns {owned[c.Id][0].Name}", var k => $"Owns {k} horses" },
                lastIn is not null ? $"last wrote {Horses.WaitingReplies.Lower(lastIn.When)}" : c.PrimaryEmail?.Value,
            }.Where(x => !string.IsNullOrEmpty(x)));
            clientHits.Add(new ClientHit(c.Id, c.DisplayName, detail, latest));
        }

        // Horses, events, social events and lists, by name.
        var others = new List<Hit>();
        bool Matches(string s) => terms.All(t => s.Contains(t, StringComparison.OrdinalIgnoreCase));
        others.AddRange(horses.Where(h => Matches(h.Name)).OrderBy(h => h.Name).Take(MostOfEach)
            .Select(h => new Hit("Horse", h.Id, h.Name, h.Interests.Count(i => i.IsActive) is var owners && owners == 1 ? "1 owner" : $"{h.Interests.Count(i => i.IsActive)} owners", $"horses/{h.Id}")));

        var events = db.Events.AsNoTracking().AsQueryable();
        foreach (var t in terms) events = events.Where(e => e.Title.Contains(t));
        var horseNames = horses.ToDictionary(h => h.Id, h => h.Name);
        foreach (var e in await events.OrderByDescending(e => e.KeyDate ?? e.OpenedAt).Take(MostOfEach).ToListAsync(cancellationToken))
            others.Add(new Hit("Event", e.Id, $"{horseNames.GetValueOrDefault(e.HorseId) ?? "A horse"} · {e.Title}",
                $"{EventTypes.Find(e.EventType).Name}{(e.KeyDate is { } k ? $", {Words.Day(k, now)}" : "")}", $"events/{e.Id}"));

        var socials = db.SocialEvents.AsNoTracking().AsQueryable();
        foreach (var t in terms) socials = socials.Where(e => e.Title.Contains(t));
        foreach (var s in await socials.OrderByDescending(s => s.StartsAt).Take(MostOfEach).ToListAsync(cancellationToken))
            others.Add(new Hit("Social", s.Id, s.Title, Social.SocialEndpoints.When(s), $"social/{s.Id}"));

        foreach (var l in (await db.ClientLists.AsNoTracking().ToListAsync(cancellationToken)).Where(l => Matches(l.Name)).OrderBy(l => l.Name).Take(MostOfEach))
            others.Add(new Hit("List", l.Id, l.Name, l.Members.Count == 1 ? "Client list · 1 person" : $"Client list · {l.Members.Count} people", $"clients?list={l.Id}"));

        return Results.Ok(new SearchResults(q!, clientHits, others, string.Concat(terms).Length >= 3 ? await MessagesAsync(db, terms, horseNames, now, cancellationToken) : []));
    }

    /// <summary>The newest messages with every word in them, each with the words around the first match.</summary>
    private static async Task<List<Activity>> MessagesAsync(PaddocksideDbContext db, string[] terms, IReadOnlyDictionary<Guid, string> horseNames, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var found = new List<(DateTimeOffset At, Activity Activity)>();
        var items = db.StreamItems.AsNoTracking().Where(i => i.Kind == StreamItemKind.Message || i.Kind == StreamItemKind.Media || i.Kind == StreamItemKind.Note);
        foreach (var t in terms) items = items.Where(i => i.Body.Contains(t) || (i.Title != null && i.Title.Contains(t)));
        var hits = await items.OrderByDescending(i => i.RecordedAt).Take(MostMessages).ToListAsync(cancellationToken);
        var eventIds = hits.Where(i => i.EventId != null).Select(i => i.EventId!.Value).Distinct().ToList();
        var events = await db.Events.AsNoTracking().Where(e => eventIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Title, cancellationToken);
        foreach (var i in hits)
        {
            var where = horseNames.GetValueOrDefault(i.HorseId) ?? "A horse";
            if (i.EventId is { } e && events.TryGetValue(e, out var title)) where += $" · {title}";
            var who = i.Direction == StreamItemDirection.Inbound ? $"{i.AuthorName ?? "Someone"} on {where}" : i.Kind == StreamItemKind.Note ? $"Note on {where}" : $"Sent on {where}";
            found.Add((i.RecordedAt, new Activity(i.Direction == StreamItemDirection.Inbound, who, Snippet($"{i.Title} {i.Body}".Trim(), terms), Words.Recently(i.RecordedAt, now),
                i.EventId is { } ev ? $"events/{ev}" : $"horses/{i.HorseId}")));
        }

        var replies = db.MailoutReplies.AsNoTracking().AsQueryable();
        foreach (var t in terms) replies = replies.Where(r => r.Body.Contains(t));
        foreach (var r in await replies.OrderByDescending(r => r.ReceivedAt).Take(MostMessages)
                     .Join(db.Mailouts.AsNoTracking(), r => r.MailoutId, m => m.Id, (r, m) => new { r.ReceivedAt, r.Body, r.FromAddress, r.PartyId, m.Subject, m.SocialEventId, MailoutId = m.Id })
                     .ToListAsync(cancellationToken))
            found.Add((r.ReceivedAt, new Activity(true, $"{r.FromAddress} replied about {r.Subject}", Snippet(r.Body, terms), Words.Recently(r.ReceivedAt, now),
                r.SocialEventId is { } s ? $"social/{s}#messages-heading" : $"mailouts/{r.MailoutId}")));

        var mailouts = db.Mailouts.AsNoTracking().AsQueryable();
        foreach (var t in terms) mailouts = mailouts.Where(m => m.Body.Contains(t) || m.Subject.Contains(t));
        foreach (var m in await mailouts.OrderByDescending(m => m.CreatedAt).Take(MostMessages).ToListAsync(cancellationToken))
            found.Add((m.CreatedAt, new Activity(false, $"Email to clients: {m.Subject}", Snippet(m.Body, terms), Words.Recently(m.CreatedAt, now),
                m.SocialEventId is { } s ? $"social/{s}" : $"mailouts/{m.Id}")));

        return found.OrderByDescending(f => f.At).Take(MostMessages).Select(f => f.Activity).ToList();
    }

    /// <summary>The words around the first match, on one line: "…would she stay 1600 at Randwick…".</summary>
    public static string Snippet(string text, IReadOnlyList<string> terms)
    {
        var flat = string.Join(' ', text.Split((char[])['\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        var at = terms.Select(t => flat.IndexOf(t, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var start = Math.Max(0, at - 50);
        var end = Math.Min(flat.Length, at + 90);
        return (start > 0 ? "…" : "") + flat[start..end].Trim() + (end < flat.Length ? "…" : "");
    }

    /// <summary>
    /// What's gone back and forth with a client, newest first: their messages and replies (marked while they wait for an
    /// answer), our updates to their horses' owners, our direct replies to them, and emails and invitations sent to them.
    /// </summary>
    internal static async Task<List<Activity>> LatestAsync(PaddocksideDbContext db, Party client, IReadOnlyList<Horse> owned, DateTimeOffset now,
        CancellationToken cancellationToken, int take = LatestShown)
    {
        var all = new List<(DateTimeOffset At, Activity Activity)>();
        var id = client.Id;
        var waiting = (await Horses.WaitingReplies.ForAsync(db, null, cancellationToken)).Where(w => w.PartyId == id).Select(w => w.ItemId).ToHashSet();

        var theirs = await db.StreamItems.AsNoTracking().Where(i => i.AuthorPartyId == id && i.Direction == StreamItemDirection.Inbound)
            .OrderByDescending(i => i.RecordedAt).Take(take).ToListAsync(cancellationToken);
        foreach (var i in theirs)
            all.Add((i.RecordedAt, new Activity(true, "Wrote", Digests.DigestBuilder.Excerpt(i.Title is { Length: > 0 } t && i.Body.Length == 0 ? t : i.Body, 140),
                Words.Recently(i.RecordedAt, now), i.EventId is { } e ? $"events/{e}" : $"horses/{i.HorseId}", waiting.Contains(i.Id))));

        foreach (var r in await db.MailoutReplies.AsNoTracking().Where(r => r.PartyId == id).OrderByDescending(r => r.ReceivedAt).Take(take)
                     .Join(db.Mailouts.AsNoTracking(), r => r.MailoutId, m => m.Id, (r, m) => new { r.ReceivedAt, r.Body, r.HandledAt, m.Subject, m.SocialEventId, MailoutId = m.Id })
                     .ToListAsync(cancellationToken))
            all.Add((r.ReceivedAt, new Activity(true, $"Replied about {r.Subject}", Digests.DigestBuilder.Excerpt(r.Body, 140), Words.Recently(r.ReceivedAt, now),
                r.SocialEventId is { } s ? $"social/{s}#messages-heading" : $"mailouts/{r.MailoutId}", r.HandledAt is null)));

        // Ours: updates to the owners of their horses, and anything sent to them by name (a direct reply) on those horses or where they wrote.
        var horseIds = owned.Select(h => h.Id).Concat(theirs.Select(i => i.HorseId)).Distinct().ToList();
        var names = await db.Horses.AsNoTracking().Where(h => horseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.Name, cancellationToken);
        var ownedIds = owned.Select(h => h.Id).ToHashSet();
        var ours = await db.StreamItems.AsNoTracking()
            .Where(i => horseIds.Contains(i.HorseId) && i.Direction == StreamItemDirection.Outbound
                        && (i.Scope == StreamItemScope.Owners || i.Scope == StreamItemScope.OwnersAtTheTime || i.Scope == StreamItemScope.NamedParties))
            .OrderByDescending(i => i.RecordedAt).Take(take * 4).ToListAsync(cancellationToken);
        foreach (var i in ours.Where(i => i.Scope == StreamItemScope.NamedParties ? i.NamedPartyIds.Contains(id) : ownedIds.Contains(i.HorseId)).Take(take))
            all.Add((i.RecordedAt, new Activity(false, i.Scope == StreamItemScope.NamedParties ? $"Sent to them on {names.GetValueOrDefault(i.HorseId)}" : $"Update on {names.GetValueOrDefault(i.HorseId)}",
                i.Title is { Length: > 0 } title && !title.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? title : Digests.DigestBuilder.Excerpt(i.Body, 140),
                Words.Recently(i.RecordedAt, now), i.EventId is { } e ? $"events/{e}" : $"horses/{i.HorseId}")));

        foreach (var m in await db.MailoutRecipients.AsNoTracking().Where(r => r.PartyId == id && r.Status != MailoutRecipientStatus.Skipped)
                     .Join(db.Mailouts.AsNoTracking(), r => r.MailoutId, m => m.Id, (r, m) => new { m.Id, m.Subject, m.CreatedAt, m.SocialEventId })
                     .OrderByDescending(m => m.CreatedAt).Take(take).ToListAsync(cancellationToken))
            all.Add((m.CreatedAt, new Activity(false, m.SocialEventId is null ? "Email" : "Invitation", m.Subject, Words.Recently(m.CreatedAt, now),
                m.SocialEventId is { } s ? $"social/{s}" : $"mailouts/{m.Id}")));

        return all.OrderByDescending(a => a.At).Take(take).Select(a => a.Activity).ToList();
    }

    /// <summary>A client's page: the latest 20 to and fro (David, 3 Dec 2026, the mobile redesign).</summary>
    private static async Task<IResult> ClientLatestAsync(Guid id, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await Clients.ClientEndpoints.ClientAsync(db, id, cancellationToken) is not { } client) return Results.NotFound();
        var owned = (await db.Horses.AsNoTracking().Include(h => h.Interests).Include(h => h.ManagementPeriods).AsSplitQuery()
            .Where(h => h.Interests.Any(i => i.PartyId == id)).ToListAsync(cancellationToken))
            .Where(h => h.Interests.Any(i => i.PartyId == id && i.IsActive)).ToList();
        return Results.Ok(await LatestAsync(db, client, owned, clock.GetUtcNow(), cancellationToken, take: 20));
    }
}
