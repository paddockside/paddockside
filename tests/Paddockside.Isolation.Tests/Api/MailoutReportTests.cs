using System.Globalization;
using System.Net.Http.Json;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The at-a-glance report on a mailout and a social event (David, 3 Dec 2026): sent, delivered, opened, replied, when it
/// was opened, and who didn't open it; and how many opened an event's invitation.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record ReportStats(int Sent, int Sending, int Delivered, int Opened, int Replied, int Bounced, int LeftOut, int NotOpened, List<int> Opens);

    private sealed record ReportRecipient(Guid PartyId, string Name, string Status, string Code);

    private sealed record ReportPage(List<ReportRecipient> Recipients, ReportStats Stats);

    private sealed record ReportInvitation(Guid MailoutId);

    private sealed record ReportEvent(List<ReportInvitation> Invitations, int InvitationsSent, int InvitationsOpened);

    [Fact]
    public async Task A_mailout_and_a_social_event_report_how_their_emails_did()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(20).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await staff.PostApiAsync("/api/social", new { title = "Stable morning", kind = "StableVisit", date = day })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        await staff.PostApiAsync($"/api/social/{id}/invite", new { subject = "Stable morning", body = "Come and see the yearlings.",
            listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId, seed.BobId } });
        await DispatchAsync();
        var mailoutId = Assert.Single((await staff.GetFromJsonAsync<ReportEvent>($"/api/social/{id}"))!.Invitations).MailoutId;

        // Ann's opened an hour after it went; Bob's only delivered.
        var annsEmail = Api.Emails.Sent.Last(e => e.Email.Subject == "Stable morning" && e.Email.ToAddress == seed.AnnEmail);
        var bobsEmail = Api.Emails.Sent.Last(e => e.Email.Subject == "Stable morning" && e.Email.ToAddress != seed.AnnEmail);
        var opened = DateTimeOffset.UtcNow.AddHours(1).ToString("O");
        await PostmarkEventAsync(new { RecordType = "Delivery", MessageID = bobsEmail.MessageId, DeliveredAt = DateTimeOffset.UtcNow.ToString("O"), Metadata = bobsEmail.Email.Metadata });
        await PostmarkEventAsync(new { RecordType = "Open", MessageID = annsEmail.MessageId, ReceivedAt = opened, Metadata = annsEmail.Email.Metadata });

        var page = (await staff.GetFromJsonAsync<ReportPage>($"/api/mailouts/{mailoutId}"))!;
        Assert.Equal((2, 0, 2, 1, 0, 0, 0, 1), (page.Stats.Sent, page.Stats.Sending, page.Stats.Delivered, page.Stats.Opened, page.Stats.Replied, page.Stats.Bounced,
            page.Stats.LeftOut, page.Stats.NotOpened));
        Assert.Equal(12, page.Stats.Opens.Count);
        Assert.Equal(1, page.Stats.Opens[0]); // in its first 4 hours
        Assert.Equal(("Opened", "Delivered"), (page.Recipients.Single(r => r.PartyId == seed.AnnId).Code, page.Recipients.Single(r => r.PartyId == seed.BobId).Code));

        // The event's report: two invitations went, one was opened.
        var e = (await staff.GetFromJsonAsync<ReportEvent>($"/api/social/{id}"))!;
        Assert.Equal((2, 1), (e.InvitationsSent, e.InvitationsOpened));
    }
}
