using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Formatting;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Horses;

/// <summary>
/// Messages from clients on a horse that nobody has answered (David, 1 Dec 2026): a reply to an update, a message from the
/// owners' portal, a client's email placed on the horse. One is answered once staff send something on its event (or on the
/// horse, if it has none) that reaches that client afterwards, or once staff say it needs no reply. Answers to a question
/// ("My answer: 2") are already recorded, so they don't wait. Trainers, vets and others who aren't clients don't count.
/// </summary>
public static class WaitingReplies
{
    /// <summary>How long a waiting message stands out on the lists; after that it's shown greyed.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(72);

    public sealed record Waiting(Guid ItemId, Guid HorseId, Guid? EventId, Guid PartyId, string From, DateTimeOffset At);

    /// <summary>"1 waiting for a reply · Sam Example, today, 3:15 pm" and the rest, for a list row.</summary>
    /// <param name="Fresh">The newest came in within 72 hours.</param>
    public sealed record Summary(int Count, string Line, bool Fresh, DateTimeOffset LatestAt, Guid? EventId);

    /// <summary>Every client message still waiting for a reply, on one horse or all of them, oldest first.</summary>
    public static async Task<List<Waiting>> ForAsync(PaddocksideDbContext db, Guid? horseId, CancellationToken cancellationToken)
    {
        var candidates = await db.StreamItems.AsNoTracking()
            .Where(i => i.Kind == StreamItemKind.Message && i.Direction == StreamItemDirection.Inbound && i.AuthorPartyId != null && i.NoReplyNeededAt == null
                        && (horseId == null || i.HorseId == horseId)
                        && !(i.InReplyToId != null && (i.Body.StartsWith("My answer:") || i.Body.StartsWith("Changed my answer to"))))
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0) return [];

        var clients = await Clients.ClientEndpoints.ClientsAmongAsync(db, candidates.Select(i => i.AuthorPartyId!.Value).Distinct().ToList(), cancellationToken);
        candidates = candidates.Where(i => clients.Contains(i.AuthorPartyId!.Value)).ToList();
        if (candidates.Count == 0) return [];

        var horseIds = candidates.Select(i => i.HorseId).Distinct().ToList();
        var earliest = candidates.Min(i => i.OccurredAt);
        var sent = (await db.StreamItems.AsNoTracking()
                .Where(i => horseIds.Contains(i.HorseId) && i.OccurredAt > earliest && i.Scope != StreamItemScope.Internal && i.Scope != StreamItemScope.Trainer
                            && (i.Kind == StreamItemKind.Fact || (i.Kind != StreamItemKind.Note && i.Direction == StreamItemDirection.Outbound)))
                .ToListAsync(cancellationToken))
            .ToLookup(i => (i.HorseId, i.EventId));
        var horses = await db.Horses.AsNoTracking().Include(h => h.ManagementPeriods).Include(h => h.Interests).AsSplitQuery()
            .Where(h => horseIds.Contains(h.Id)).ToListAsync(cancellationToken);
        var owners = horses.ToDictionary(h => h.Id, h => h.Interests.Where(i => i.IsActive).Select(i => i.PartyId).ToHashSet());

        bool Reaches(StreamItem o, Guid party) => o.Scope switch
        {
            StreamItemScope.NamedParties => o.NamedPartyIds.Contains(party),
            StreamItemScope.Owners or StreamItemScope.OwnersAtTheTime => owners.GetValueOrDefault(o.HorseId)?.Contains(party) == true,
            _ => false,
        };

        return candidates
            .Where(m => !sent[(m.HorseId, m.EventId)].Any(o => o.OccurredAt > m.OccurredAt && Reaches(o, m.AuthorPartyId!.Value)))
            .OrderBy(m => m.OccurredAt)
            .Select(m => new Waiting(m.Id, m.HorseId, m.EventId, m.AuthorPartyId!.Value, m.AuthorName ?? "A client", m.OccurredAt))
            .ToList();
    }

    /// <summary>A row's line from its waiting messages: how many, and the newest's sender and when.</summary>
    public static Summary? Summarise(IReadOnlyCollection<Waiting> waiting, Func<Guid?, string?> eventTitle, DateTimeOffset now)
    {
        if (waiting.Count == 0) return null;
        var latest = waiting.MaxBy(w => w.At)!;
        var where = eventTitle(latest.EventId) is { } title ? $" · {title}" : "";
        return new Summary(waiting.Count, $"{(waiting.Count == 1 ? "1 waiting" : $"{waiting.Count} waiting")} for a reply · {latest.From}, {Lower(Words.Recently(latest.At, now))}{where}",
            now - latest.At <= Fresh, latest.At, latest.EventId);
    }

    /// <summary>"today, 3:15 pm" reads on after a comma; a day name keeps its capital.</summary>
    public static string Lower(string when) =>
        when.StartsWith("Today", StringComparison.Ordinal) || when.StartsWith("Yesterday", StringComparison.Ordinal) ? char.ToLowerInvariant(when[0]) + when[1..] : when;
}
