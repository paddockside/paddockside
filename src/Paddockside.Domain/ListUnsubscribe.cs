namespace Paddockside.Domain;

/// <summary>Why someone came off a list without staff taking them off.</summary>
public enum ListLeaveReason
{
    /// <summary>They unsubscribed from the business's mailouts, which takes them off every list.</summary>
    Unsubscribed,

    /// <summary>
    /// Staff removed their email address (it bounced), so they can't be written to; they go back on when an address is
    /// added (David, 21 Dec 2026: "no email address = no active list").
    /// </summary>
    NoEmail,
}

/// <summary>
/// Someone who came off a list because they unsubscribed or their email was removed (David, 21 Dec 2026: "if you go into
/// any list it keeps a track of who unsubscribed over the entire life of that list"). The list shows them as taken off;
/// the client page shows the list as archived. Kept even after they're back on, or the list is deleted and brought back:
/// one line per person per list, with the latest reason and time.
/// </summary>
public sealed class ListUnsubscribe
{
    /// <summary>For EF Core materialisation.</summary>
    private ListUnsubscribe() { }

    public ListUnsubscribe(ClientList list, Guid partyId, ListLeaveReason reason, Guid? mailoutId, DateTimeOffset at)
    {
        TenantId = list.TenantId;
        ClientListId = list.Id;
        PartyId = partyId;
        Reason = reason;
        MailoutId = mailoutId;
        At = at;
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public Guid TenantId { get; }

    public Guid ClientListId { get; }

    public Guid PartyId { get; }

    public ListLeaveReason Reason { get; private set; }

    /// <summary>The mailout whose link they clicked; null when it isn't known (before 21 Dec 2026, or not from a mailout).</summary>
    public Guid? MailoutId { get; private set; }

    public DateTimeOffset At { get; private set; }

    /// <summary>They came off again (after being put back on): the latest reason and time are kept.</summary>
    public void Again(ListLeaveReason reason, Guid? mailoutId, DateTimeOffset at) => (Reason, MailoutId, At) = (reason, mailoutId, at);
}
