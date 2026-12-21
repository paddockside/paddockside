using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Clients;

/// <summary>
/// The copies kept just before a list changes (David, 1 Dec 2026), so a mistake can be put back: the last
/// <see cref="ClientListVersion.Kept"/> per list, and a deleted list's for <see cref="ClientListVersion.DeletedKeptFor"/>.
/// </summary>
public static class ListHistory
{
    /// <summary>Keeps who was on the list before this change, unless nothing changed. Saved with the change.</summary>
    public static async Task KeepAsync(PaddocksideDbContext db, ClientList list, IReadOnlyList<ListPlace> before, string change, DateTimeOffset now,
        CancellationToken cancellationToken, bool deleted = false)
    {
        if (!deleted && SamePeople(before, list.Snapshot())) return;
        var older = await db.ClientListVersions.Where(v => v.ListId == list.Id).OrderByDescending(v => v.At).Skip(ClientListVersion.Kept - 1)
            .ToListAsync(cancellationToken);
        var cutoff = now - ClientListVersion.DeletedKeptFor;
        var stale = await db.ClientListVersions.Where(v => v.Deleted && v.At < cutoff).ToListAsync(cancellationToken);
        db.ClientListVersions.RemoveRange(older.Concat(stale).DistinctBy(v => v.Id));
        db.ClientListVersions.Add(new ClientListVersion(list, before, change, now, deleted));
    }

    private static bool SamePeople(IReadOnlyList<ListPlace> a, IReadOnlyList<ListPlace> b) =>
        a.Count == b.Count && a.Select(p => p.PartyId).ToHashSet().SetEquals(b.Select(p => p.PartyId));

    /// <summary>The newest copy for each list, to show "Undo: …". Deleted-list copies aren't undo steps.</summary>
    public static async Task<Dictionary<Guid, ClientListVersion>> LatestAsync(PaddocksideDbContext db, CancellationToken cancellationToken) =>
        (await db.ClientListVersions.AsNoTracking().Where(v => !v.Deleted).ToListAsync(cancellationToken))
            .GroupBy(v => v.ListId).ToDictionary(g => g.Key, g => g.MaxBy(v => v.At)!);

    /// <summary>
    /// The places that still belong to clients: anyone deleted since is left out, and so is anyone who has unsubscribed
    /// or lost their email address since, so an undo never puts them back on (David, 21 Dec 2026).
    /// </summary>
    public static async Task<List<ListPlace>> StillHereAsync(PaddocksideDbContext db, ClientListVersion version, CancellationToken cancellationToken)
    {
        var places = version.Places();
        var ids = places.Select(p => p.PartyId).ToList();
        var here = (await db.Parties.AsNoTracking().Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken)).Where(ClientList.CanBeOn).Select(p => p.Id).ToHashSet();
        return places.Where(p => here.Contains(p.PartyId)).ToList();
    }
}
