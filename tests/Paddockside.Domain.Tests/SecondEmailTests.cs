using static Paddockside.Domain.Tests.Stable;

namespace Paddockside.Domain.Tests;

/// <summary>
/// A second email address for the same person, kept as a backup for clients whose main address sometimes doesn't
/// receive (David, 21 Dec 2026): everything sent to them goes to every address that still works.
/// </summary>
public sealed class SecondEmailTests
{
    [Fact]
    public void A_second_address_is_kept_beside_the_main_one_and_both_are_sent_to()
    {
        var ann = new Stable().NewParty("Ann Lee");
        ann.AddEmail("ann@home.test");

        ann.SetSecondEmail(" Ann@Work.test ");

        Assert.Equal("ann@home.test", ann.PrimaryEmail!.Value);
        Assert.Equal("Ann@Work.test", ann.SecondEmail!.Value);
        Assert.Equal(["ann@home.test", "Ann@Work.test"], ann.SendableEmails);
        Assert.False(ann.EmailBounces);
    }

    [Fact]
    public void One_address_failing_leaves_the_other_and_only_both_failing_bounces()
    {
        var ann = new Stable().NewParty("Ann Lee");
        ann.AddEmail("ann@home.test");
        ann.SetSecondEmail("ann@work.test");

        ann.MarkUndeliverable("ann@home.test", On(2026, 12, 21));
        Assert.Equal(["ann@work.test"], ann.SendableEmails);
        Assert.False(ann.EmailBounces);

        ann.MarkUndeliverable("ann@work.test", On(2026, 12, 21));
        Assert.Empty(ann.SendableEmails);
        Assert.True(ann.EmailBounces);
    }

    [Fact]
    public void The_second_address_is_replaced_cleared_and_never_the_main_one()
    {
        var ann = new Stable().NewParty("Ann Lee");
        ann.AddEmail("ann@home.test");
        ann.SetSecondEmail("ann@work.test");

        ann.SetSecondEmail("ann@other.test");
        Assert.Equal("ann@other.test", ann.SecondEmail!.Value);
        Assert.Equal(2, ann.Contacts.Count(c => c.Kind == ContactKind.Email));

        ann.SetSecondEmail("ANN@home.test"); // the same as the main one: there's no second
        Assert.Null(ann.SecondEmail);

        ann.SetSecondEmail("ann@work.test");
        ann.SetSecondEmail(" ");
        Assert.Null(ann.SecondEmail);
        Assert.Equal(["ann@home.test"], ann.SendableEmails);

        Assert.Throws<DomainException>(() => ann.SetSecondEmail("not an address"));
    }

    [Fact]
    public void Swapping_makes_the_second_address_the_main_one_and_keeps_the_old_main_as_second()
    {
        var ann = new Stable().NewParty("Ann Lee");
        ann.AddEmail("ann@home.test");
        ann.SetSecondEmail("ann@work.test");

        ann.ChangeEmail("ann@work.test");
        ann.SetSecondEmail("ann@home.test");

        Assert.Equal("ann@work.test", ann.PrimaryEmail!.Value);
        Assert.Equal("ann@home.test", ann.SecondEmail!.Value);
        Assert.Equal(2, ann.Contacts.Count(c => c.Kind == ContactKind.Email));
    }

    [Fact]
    public void Changing_the_main_address_keeps_the_second()
    {
        var ann = new Stable().NewParty("Ann Lee");
        ann.AddEmail("ann@home.test");
        ann.SetSecondEmail("ann@work.test");

        ann.ChangeEmail("ann@new-home.test");

        Assert.Equal("ann@new-home.test", ann.PrimaryEmail!.Value);
        Assert.Equal("ann@work.test", ann.SecondEmail!.Value);
    }

    [Fact]
    public void A_second_address_needs_a_main_one()
    {
        var ann = new Stable().NewParty("Ann Lee");
        Assert.Throws<DomainException>(() => ann.SetSecondEmail("ann@work.test"));
    }

    [Fact]
    public void A_mailout_recipient_with_a_working_second_address_is_queued_not_skipped()
    {
        var s = new Stable();
        var ann = s.NewParty("Ann Lee");
        ann.AddEmail("ann@home.test");
        ann.SetSecondEmail("ann@work.test");
        ann.MarkUndeliverable("ann@home.test", On(2026, 12, 21));
        var mailout = new Mailout(s.Tenant.Id, "News", "Body", "Everyone", "Kate", On(2026, 12, 21));

        var recipient = new MailoutRecipient(mailout, ann, RoutingToken.New(), On(2026, 12, 21));

        Assert.Equal(MailoutRecipientStatus.Queued, recipient.Status);
    }
}
