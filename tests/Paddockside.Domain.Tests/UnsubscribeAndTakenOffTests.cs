namespace Paddockside.Domain.Tests;

/// <summary>
/// Who unsubscribed, kept where staff look for it (David, 21 Dec 2026): on the mailout they clicked it in, and on every
/// list they were on at the time, for the life of the list.
/// </summary>
public sealed class UnsubscribeRecordTests
{
    [Fact]
    public void The_recipient_remembers_they_unsubscribed_from_this_mailout_once()
    {
        var s = new Stable();
        var ann = s.NewParty("Ann Lee");
        ann.AddEmail("ann@home.test");
        var mailout = new Mailout(s.Tenant.Id, "Autumn news", "Hello", "Everyone", "Staff", Stable.On(2026, 12, 1));
        var recipient = new MailoutRecipient(mailout, ann, RoutingToken.New(), Stable.On(2026, 12, 1));

        recipient.Unsubscribed(Stable.On(2026, 12, 2));
        recipient.Unsubscribed(Stable.On(2026, 12, 5));

        Assert.Equal(Stable.On(2026, 12, 2), recipient.UnsubscribedAt);
    }

    [Fact]
    public void A_list_holds_only_people_the_business_can_write_to()
    {
        var s = new Stable();
        Party Client(string name, string? email)
        {
            var party = s.NewParty(name);
            if (email is not null) party.AddEmail(email);
            return party;
        }

        var ann = Client("Ann Lee", "ann@home.test");
        var una = Client("Una Gone", "una@home.test");
        una.Unsubscribe(Stable.On(2026, 12, 1));
        var mo = Client("Mo Mobile", null);
        var list = new ClientList(s.Tenant.Id, "2026 prospective", Stable.On(2026, 1, 1));

        Assert.Equal(1, list.Add([ann, una, mo], Stable.On(2026, 12, 2)));
        Assert.Equal([ann.Id], list.Members.Select(m => m.PartyId));
    }

    [Fact]
    public void A_list_keeps_who_unsubscribed_while_on_it_with_the_latest_date()
    {
        var s = new Stable();
        var ann = s.NewParty("Ann Lee");
        ann.AddEmail("ann@home.test");
        var list = new ClientList(s.Tenant.Id, "2026 prospective", Stable.On(2026, 1, 1));
        list.Add([ann], Stable.On(2026, 1, 1));

        var record = new ListUnsubscribe(list, ann.Id, ListLeaveReason.Unsubscribed, Guid.NewGuid(), Stable.On(2026, 12, 2));
        record.Again(ListLeaveReason.NoEmail, null, Stable.On(2026, 12, 9));

        Assert.Equal((list.Id, ann.Id, ListLeaveReason.NoEmail, Stable.On(2026, 12, 9)), (record.ClientListId, record.PartyId, record.Reason, record.At));
        Assert.Null(record.MailoutId);
    }
}

/// <summary>
/// Taking someone off an event takes them off that event only, and they stay off: a later invitation to their list
/// passes them by, and their old link doesn't put them back (David, 21 Dec 2026).
/// </summary>
public sealed class TakenOffTests
{
    [Fact]
    public void Someone_taken_off_an_event_is_remembered_for_that_event()
    {
        var s = new Stable();
        var ann = s.NewParty("Ann Lee");
        var e = new SocialEvent(s.Tenant.Id, "Christmas drinks", SocialKind.Other, Stable.On(2026, 12, 20), null, null, null, null, Stable.On(2026, 12, 1));

        var off = new SocialTakenOff(e, ann, Stable.On(2026, 12, 1));

        Assert.Equal((e.Id, ann.Id, s.Tenant.Id), (off.SocialEventId, off.PartyId, off.TenantId));
        Assert.Throws<DomainException>(() => new SocialTakenOff(e, new Party(Guid.NewGuid(), "Elsewhere", PartyKind.Person), Stable.On(2026, 12, 1)));
    }
}
