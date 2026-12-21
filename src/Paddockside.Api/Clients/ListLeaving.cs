using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Clients;

/// <summary>
/// A list holds only people the business can write to (David, 21 Dec 2026). Unsubscribing, or staff removing a bounced
/// email address, takes someone off every list they're on; each list keeps who came off, why and when, and their client
/// page shows those lists as archived. No list copy is kept for it, so "Undo the last change" undoes the staff's own
/// change, not this.
/// </summary>
public static class ListLeaving
{
    /// <summary>
    /// Takes them off every list they're on, keeping the reason on each list for its life. Unsubscribing stops all of the
    /// business's mailouts, so it's every list, not only the one an email went to.
    /// </summary>
    public static async Task TakeOffAsync(PaddocksideDbContext db, Guid partyId, ListLeaveReason reason, Guid? mailoutId, DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        var lists = await db.ClientLists.Where(l => l.Members.Any(m => m.PartyId == partyId)).ToListAsync(cancellationToken);
        if (lists.Count == 0) return;
        var listIds = lists.Select(l => l.Id).ToList();
        var kept = await db.ListUnsubscribes.Where(u => u.PartyId == partyId && listIds.Contains(u.ClientListId)).ToDictionaryAsync(u => u.ClientListId, cancellationToken);
        foreach (var list in lists)
        {
            if (kept.TryGetValue(list.Id, out var record)) record.Again(reason, mailoutId, at);
            else db.ListUnsubscribes.Add(new ListUnsubscribe(list, partyId, reason, mailoutId, at));
            list.Remove([partyId]);
        }
    }

    /// <summary>
    /// An email address added again: back on the lists they came off for having none (lists since deleted stay gone).
    /// Someone unsubscribed stays off until staff add them, once they ask to be put back on. Returns how many lists.
    /// </summary>
    public static async Task<int> PutBackAsync(PaddocksideDbContext db, Party party, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (!ClientList.CanBeOn(party)) return 0;
        var listIds = await db.ListUnsubscribes.Where(u => u.PartyId == party.Id && u.Reason == ListLeaveReason.NoEmail).Select(u => u.ClientListId).ToListAsync(cancellationToken);
        if (listIds.Count == 0) return 0;
        var back = 0;
        foreach (var list in await db.ClientLists.Where(l => listIds.Contains(l.Id)).ToListAsync(cancellationToken))
            back += list.Add([party], at);
        return back;
    }
}
