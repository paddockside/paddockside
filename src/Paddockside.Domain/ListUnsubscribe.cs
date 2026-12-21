namespace Paddockside.Domain;

/// <summary>
/// Someone unsubscribed while they were on a list (David, 21 Dec 2026: "if you go into any list it keeps a track of who
/// unsubscribed over the entire life of that list"). Kept even after they leave the list, are put back on, or the list is
/// deleted and brought back: one line per person per list, with the latest time.
/// </summary>
public sealed class ListUnsubscribe
{
    /// <summary>For EF Core materialisation.</summary>
    private ListUnsubscribe() { }

    public ListUnsubscribe(ClientList list, Guid partyId, Guid? mailoutId, DateTimeOffset at)
    {
        TenantId = list.TenantId;
        ClientListId = list.Id;
        PartyId = partyId;
        MailoutId = mailoutId;
        At = at;
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public Guid TenantId { get; }

    public Guid ClientListId { get; }

    public Guid PartyId { get; }

    /// <summary>The mailout whose link they clicked; null when it isn't known (before 21 Dec 2026, or not from a mailout).</summary>
    public Guid? MailoutId { get; private set; }

    public DateTimeOffset At { get; private set; }

    /// <summary>They unsubscribed again (after being put back on): the latest one is kept.</summary>
    public void Again(Guid? mailoutId, DateTimeOffset at) => (MailoutId, At) = (mailoutId, at);
}
