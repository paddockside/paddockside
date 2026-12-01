using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Social events (David, 22 Nov 2026): invited by list, answered with the invitation's buttons, counted against the
/// places with a waiting list, a later round skipping anyone already invited, and on the calendar. Shares the
/// sign-in tests' seed: Ann and Bob, owners of Bel Esprit.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record SocialMade(Guid Id);

    private sealed record Attendee(Guid PartyId, string Name, string Status, int Places, string? Note, string? AnsweredBy);

    private sealed record SocialHead(string Title, int? Places, int Coming, int Invited, int Waiting);

    private sealed record SocialPage(SocialHead Event, List<Attendee> Attendees);

    [Fact]
    public async Task A_social_event_is_invited_by_list_answered_with_buttons_and_counted_against_its_places()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await staff.PostApiAsync("/api/social", new { title = "Christmas Lunch", kind = "Lunch", date = day, time = "12:30", endDate = (string?)null,
            venue = "The Sydney Club", places = 3, notes = (string?)null })).Content.ReadFromJsonAsync<SocialMade>())!.Id;

        var list = (await (await staff.PostApiAsync("/api/client-lists", new { name = "Sydney Social" })).Content.ReadFromJsonAsync<ListCreated>())!.Id;
        await staff.PostApiAsync($"/api/client-lists/{list}/add", new { clientIds = new[] { seed.AnnId, seed.BobId } });
        var invitation = new { subject = "Christmas Lunch", body = "Join us for lunch.", listIds = new[] { list }, statuses = Array.Empty<string>(),
            clientIds = Array.Empty<Guid>(), horseId = (Guid?)null, signature = (string?)null, attachmentIds = Array.Empty<Guid>() };
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/social/{id}/invite", invitation)).StatusCode);
        var page = (await staff.GetFromJsonAsync<SocialPage>($"/api/social/{id}"))!;
        Assert.Equal(2, page.Event.Invited);

        // Ann's invitation carries her own buttons; opening one asks, and changes nothing until she sends.
        await DispatchAsync();
        var email = Api.Emails.Sent.Last(e => e.Email.ToAddress == seed.AnnEmail && e.Email.Subject == "Christmas Lunch").Email;
        Assert.Contains("I&#39;ll come", email.HtmlBody);
        var link = new Uri(Regex.Match(email.TextBody, @"I'll come: (\S+)").Groups[1].Value);
        using var anyone = Api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Contains("How many places", await anyone.GetStringAsync(link.PathAndQuery));
        Assert.Equal("Invited", (await staff.GetFromJsonAsync<SocialPage>($"/api/social/{id}"))!.Attendees.Single(a => a.PartyId == seed.AnnId).Status);

        async Task<string> Reply(Uri to, string answer, int places, string note) =>
            await (await anyone.PostAsync(to.AbsolutePath, new FormUrlEncodedContent(new Dictionary<string, string> { ["answer"] = answer, ["places"] = $"{places}", ["note"] = note })))
                .Content.ReadAsStringAsync();
        Assert.Contains("down for 2 places", await Reply(link, "Coming", 2, "Vegetarian"));

        // Bob wants two as well, but only one is left: the waiting list.
        var bobs = Api.Emails.Sent.Last(e => e.Email.ToName == "Bob Owner" && e.Email.Subject == "Christmas Lunch").Email;
        Assert.Contains("waiting list", await Reply(new Uri(Regex.Match(bobs.TextBody, @"I'll come: (\S+)").Groups[1].Value), "Coming", 2, ""));
        page = (await staff.GetFromJsonAsync<SocialPage>($"/api/social/{id}"))!;
        Assert.Equal((2, 2), (page.Event.Coming, page.Event.Waiting));
        var ann = page.Attendees.Single(a => a.PartyId == seed.AnnId);
        Assert.Equal(("Coming", 2, "Vegetarian", "them"), (ann.Status, ann.Places, ann.Note, ann.AnsweredBy));

        // A second round to people picked: Ann is already on the list, so she's left out of it.
        var second = new { invitation.subject, invitation.body, listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId },
            horseId = (Guid?)null, signature = (string?)null, attachmentIds = Array.Empty<Guid>() };
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostApiAsync($"/api/social/{id}/invite", second)).StatusCode);

        // Staff take Bob off the waiting list; the calendar shows the lunch with its count.
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PutApiAsync($"/api/social/{id}/attendees/{seed.BobId}", new { status = "Coming", places = 1, note = "" })).StatusCode);
        var calendar = (await staff.GetFromJsonAsync<List<CalendarLine>>($"/api/calendar?from={day}&to={day}"))!;
        var lunch = Assert.Single(calendar, e => e.Kind == "Social");
        Assert.Equal(("Christmas Lunch", "The Sydney Club · 3 of 3 places"), (lunch.Title, lunch.Detail));

        // A viewer reads but can't make one; another business doesn't see it.
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostApiAsync("/api/social", new { title = "Golf", kind = "Golf", date = day })).StatusCode);
        using var otherStaff = await Api.SignedInAsync(db.A.TenantId, MemberRole.Coordinator);
        Assert.Equal(HttpStatusCode.NotFound, (await otherStaff.GetAsync($"/api/social/{id}")).StatusCode);
    }

    private sealed record PortalInvitation(Guid Id, string Title, string? Venue, string Answer, string Line, bool CanAnswer, bool NeedsAnswer);

    private sealed record PortalInvitationPage(PortalInvitation Event, int Places, string? Note, string? Message, bool Full, bool Emailed);

    [Fact]
    public async Task An_owner_sees_and_answers_only_their_own_invitations_in_the_portal()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        using var ann = await SignInAsync(seed.AnnEmail);
        using var bob = await SignInAsync(BobEmail(seed));
        var day = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await staff.PostApiAsync("/api/social", new { title = "Stable Visit", kind = "StableVisit", date = day, venue = "Riverbank", places = 3, notes = "Staff only: keep it small" }))
            .Content.ReadFromJsonAsync<SocialMade>())!.Id;
        async Task<List<PortalInvitation>> Mine(HttpClient who) => (await who.GetFromJsonAsync<List<PortalInvitation>>("/api/my/social"))!;
        async Task<HttpResponseMessage> Answer(HttpClient who, string answer, int places, string? note = null) =>
            await who.PostApiAsync($"/api/my/social/{id}/answer", new { answer, places, note });

        // On the list but not invited yet: nothing to see, or answer.
        await staff.PostApiAsync($"/api/social/{id}/attendees", new { clientIds = new[] { seed.AnnId, seed.BobId } });
        Assert.Empty(await Mine(ann));
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync($"/api/my/social/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Answer(ann, "Coming", 1)).StatusCode);

        // Ann is invited; Bob still isn't. Her page is hers: the message, and nothing of the list or staff's notes.
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/social/{id}/invite", new { subject = "Stable Visit", body = "Come and see the yearlings.",
            listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId } })).StatusCode);
        await DispatchAsync();
        var card = Assert.Single(await Mine(ann));
        Assert.Equal(("Stable Visit", "Riverbank", "Please let us know if you can come", true), (card.Title, card.Venue, card.Line, card.NeedsAnswer));
        Assert.Empty(await Mine(bob));
        var raw = await ann.GetStringAsync($"/api/my/social/{id}");
        Assert.Contains("Come and see the yearlings.", raw);
        Assert.DoesNotContain("Bob", raw);
        Assert.DoesNotContain("keep it small", raw);

        // She answers, and staff see it; she changes it.
        Assert.Equal(HttpStatusCode.BadRequest, (await Answer(ann, "Waiting", 1)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Answer(ann, "Coming", 0)).StatusCode);
        var answered = (await (await Answer(ann, "Coming", 2, "Vegetarian")).Content.ReadFromJsonAsync<PortalInvitationPage>())!;
        Assert.Equal(("You're coming: 2 places", false, 2, "Vegetarian"), (answered.Event.Line, answered.Event.NeedsAnswer, answered.Places, answered.Note));
        var line = (await staff.GetFromJsonAsync<SocialPage>($"/api/social/{id}"))!.Attendees.Single(a => a.PartyId == seed.AnnId);
        Assert.Equal(("Coming", 2, "Vegetarian", "them"), (line.Status, line.Places, line.Note, line.AnsweredBy));
        Assert.Equal("You said maybe", (await (await Answer(ann, "Maybe", 1)).Content.ReadFromJsonAsync<PortalInvitationPage>())!.Event.Line);

        // Staff put Bob down for all three: it's on his page though no invitation went, and Ann's yes now waits.
        await staff.PutApiAsync($"/api/social/{id}/attendees/{seed.BobId}", new { status = "Coming", places = 3, note = "" });
        Assert.Equal("You're coming: 3 places", Assert.Single(await Mine(bob)).Line);
        Assert.True((await ann.GetFromJsonAsync<PortalInvitationPage>($"/api/my/social/{id}"))!.Full);
        Assert.Equal("You're on the waiting list for 1 place", (await (await Answer(ann, "Coming", 1)).Content.ReadFromJsonAsync<PortalInvitationPage>())!.Event.Line);

        // Staff fit Ann in over the number; telling them about her diet doesn't cost her the place.
        await staff.PutApiAsync($"/api/social/{id}/attendees/{seed.AnnId}", new { status = "Coming", places = 1, note = "" });
        Assert.Equal("You're coming: 1 place", (await (await Answer(ann, "Coming", 1, "No nuts")).Content.ReadFromJsonAsync<PortalInvitationPage>())!.Event.Line);

        // Cancelled: still shown, in words, and takes no more answers. Past: gone from the list. Taken off: gone altogether.
        await staff.PostApiAsync($"/api/social/{id}/status", new { status = "Cancelled" });
        Assert.Equal(("Cancelled", false), (Assert.Single(await Mine(ann)).Line, Assert.Single(await Mine(ann)).CanAnswer));
        Assert.Equal(HttpStatusCode.BadRequest, (await Answer(ann, "NotComing", 1)).StatusCode);
        await staff.PostApiAsync($"/api/social/{id}/status", new { status = "Open" });
        await staff.PutApiAsync($"/api/social/{id}", new { title = "Stable Visit", kind = "StableVisit", date = DateTime.Today.AddDays(-5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), venue = "Riverbank", places = 3 });
        Assert.Empty(await Mine(ann));
        Assert.Equal(HttpStatusCode.BadRequest, (await Answer(ann, "NotComing", 1)).StatusCode);
        await staff.PostApiAsync($"/api/social/{id}/attendees/{seed.AnnId}/remove", new { });
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync($"/api/my/social/{id}")).StatusCode);

        // Staff aren't owners: this is the owners' side only.
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/my/social")).StatusCode);
    }

    private sealed record ArchiveRow(Guid Id, bool Past, bool Archived, string? ArchivedNote);

    [Fact]
    public async Task Social_events_are_archived_by_hand_or_30_days_after_and_brought_back()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        using var ann = await SignInAsync(seed.AnnEmail);
        string Day(int days) => DateTime.Today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        async Task<Guid> MakeAsync(string title, int days) =>
            (await (await staff.PostApiAsync("/api/social", new { title, kind = "Lunch", date = Day(days) })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        async Task<ArchiveRow> RowAsync(Guid id) => (await staff.GetFromJsonAsync<List<ArchiveRow>>("/api/social"))!.Single(r => r.Id == id);

        var soon = await MakeAsync("Test lunch", 10);
        var lastWeek = await MakeAsync("Last week's lunch", -7);
        var longAgo = await MakeAsync("Winter lunch", -40);
        Assert.Equal((false, false), ((await RowAsync(soon)).Past, (await RowAsync(soon)).Archived));
        Assert.Equal((true, false), ((await RowAsync(lastWeek)).Past, (await RowAsync(lastWeek)).Archived));
        Assert.Equal((true, "Archived 30 days after it ended"), ((await RowAsync(longAgo)).Archived, (await RowAsync(longAgo)).ArchivedNote));

        // By hand, even before it happens: owners stop seeing it. A viewer can't.
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/social/{soon}/invite", new { subject = "Test lunch", body = "Hello.",
            listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId } })).StatusCode);
        await DispatchAsync();
        Assert.Single((await ann.GetFromJsonAsync<List<PortalInvitation>>("/api/my/social"))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostApiAsync($"/api/social/{soon}/archive", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PostApiAsync($"/api/social/{soon}/archive", new { })).StatusCode);
        Assert.True((await RowAsync(soon)).Archived);
        Assert.StartsWith("Archived ", (await RowAsync(soon)).ArchivedNote);
        Assert.Empty((await ann.GetFromJsonAsync<List<PortalInvitation>>("/api/my/social"))!);
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PostApiAsync($"/api/social/{soon}/bring-back", new { })).StatusCode);
        Assert.False((await RowAsync(soon)).Archived);
        Assert.Single((await ann.GetFromJsonAsync<List<PortalInvitation>>("/api/my/social"))!);

        // Brought back past its 30 days: it stays out until archived again.
        await staff.PostApiAsync($"/api/social/{longAgo}/bring-back", new { });
        Assert.Equal((true, false), ((await RowAsync(longAgo)).Past, (await RowAsync(longAgo)).Archived));
        await staff.PostApiAsync($"/api/social/{longAgo}/archive", new { });
        Assert.True((await RowAsync(longAgo)).Archived);

        // Another business can't touch them.
        using var other = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostApiAsync($"/api/social/{soon}/archive", new { })).StatusCode);
        await using var context = db.ContextFor(seed.TenantId);
        Assert.Contains(await context.AuditEntries.Where(a => a.Action == "social.archived").Select(a => a.Summary).ToListAsync(), s => s == "Archived \"Test lunch\"");
    }

    [Fact]
    public async Task An_admin_deletes_a_test_event_for_good_with_its_invitations_and_replies()
    {
        var seed = await SeedAsync();
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);
        var day = DateTime.Today.AddDays(20).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await admin.PostApiAsync("/api/social", new { title = "Test golf day", kind = "Golf", date = day })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        var keep = (await (await admin.PostApiAsync("/api/social", new { title = "Christmas Lunch", kind = "Lunch", date = day })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        foreach (var e in new[] { id, keep })
            await admin.PostApiAsync($"/api/social/{e}/invite", new { subject = "Test golf day", body = "Tee off at 9.",
                listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId, seed.BobId } });
        await DispatchAsync();
        var invitation = Api.Emails.Sent.First(s => s.Email.Subject == "Test golf day" && s.Email.ToAddress == seed.AnnEmail).Email;
        await InboundEmailAsync(invitation.ReplyTo, seed.AnnEmail, "RE: Test golf day", "Count me in");
        using (var ann = await SignInAsync(seed.AnnEmail))
            await ann.PostApiAsync($"/api/my/social/{id}/answer", new { answer = "Coming", places = 1 });

        // Only an admin, only after typing DELETE, only their own business's.
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostApiAsync($"/api/social/{id}/delete", new { confirm = "DELETE" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostApiAsync($"/api/social/{id}/delete", new { confirm = "delete it" })).StatusCode);
        using var other = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostApiAsync($"/api/social/{id}/delete", new { confirm = "DELETE" })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostApiAsync($"/api/social/{id}/delete", new { confirm = " DELETE " })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/social/{id}")).StatusCode);
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<ArchiveRow>>("/api/social"))!, r => r.Id == id);
        Assert.Equal(2, (await admin.GetFromJsonAsync<SocialPage>($"/api/social/{keep}"))!.Attendees.Count); // the other is untouched
        await using var context = db.ContextFor(seed.TenantId);
        Assert.False(await context.Mailouts.AnyAsync(m => m.SocialEventId == id));
        Assert.False(await context.SocialAttendees.AnyAsync(a => a.SocialEventId == id));
        Assert.True(await context.Mailouts.AnyAsync(m => m.SocialEventId == keep));
        Assert.Contains(await context.AuditEntries.Where(a => a.Action == "social.deleted").Select(a => a.Summary).ToListAsync(),
            s => s.StartsWith("Deleted \"Test golf day\"", StringComparison.Ordinal) && s.EndsWith("with 2 on its guest list and 1 invitations and messages", StringComparison.Ordinal));
    }

    private sealed record UnsentHead(int Invited, int Unsent);

    private sealed record UnsentLine(Guid PartyId, string Status, string StatusLabel, bool Unsent);

    private sealed record UnsentPage(UnsentHead Event, List<UnsentLine> Attendees);

    [Fact]
    public async Task People_added_by_hand_are_not_invited_until_an_invitation_goes_and_then_only_once()
    {
        // David, 25 Nov 2026: people were put on with Add people, shown as invited though nothing had been sent, and
        // then couldn't be invited because they counted as already on the list.
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await staff.PostApiAsync("/api/social", new { title = "Golf Day", kind = "Golf", date = day })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        Assert.Equal(HttpStatusCode.OK, (await staff.PostApiAsync($"/api/social/{id}/attendees", new { clientIds = new[] { seed.AnnId, seed.BobId } })).StatusCode);

        var page = (await staff.GetFromJsonAsync<UnsentPage>($"/api/social/{id}"))!;
        Assert.Equal((0, 2), (page.Event.Invited, page.Event.Unsent));
        Assert.All(page.Attendees, a => Assert.Equal(("Not invited yet", true), (a.StatusLabel, a.Unsent)));

        // Bob rings to say yes: he has answered, so an invitation to both goes to Ann only.
        await staff.PutApiAsync($"/api/social/{id}/attendees/{seed.BobId}", new { status = "Coming", places = 1, note = "" });
        var both = new { listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId, seed.BobId } };
        Assert.Equal([seed.AnnId], (await staff.GetFromJsonAsync<InviteDraft>($"/api/social/{id}/invitation"))!.Going.Select(g => g.PartyId));
        var invitation = new { subject = "Golf Day", body = "Join us.", both.listIds, both.statuses, both.clientIds };
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/social/{id}/invite", invitation)).StatusCode);
        await DispatchAsync();
        Assert.Single(Api.Emails.Sent, e => e.Email.Subject == "Golf Day" && e.Email.ToAddress == seed.AnnEmail);
        Assert.DoesNotContain(Api.Emails.Sent, e => e.Email.Subject == "Golf Day" && e.Email.ToName == "Bob Owner");

        // Still one line each, Ann's now truly invited; a second round has nobody left.
        page = (await staff.GetFromJsonAsync<UnsentPage>($"/api/social/{id}"))!;
        Assert.Equal(2, page.Attendees.Count);
        Assert.Equal((1, 0), (page.Event.Invited, page.Event.Unsent));
        Assert.Equal("Invited", page.Attendees.Single(a => a.PartyId == seed.AnnId).StatusLabel);
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostApiAsync($"/api/social/{id}/invite", invitation)).StatusCode);

        // Adding someone already on the list still doesn't put them on twice.
        await staff.PostApiAsync($"/api/social/{id}/attendees", new { clientIds = new[] { seed.AnnId } });
        Assert.Equal(2, (await staff.GetFromJsonAsync<UnsentPage>($"/api/social/{id}"))!.Attendees.Count);
    }

    private sealed record GuestLine(Guid PartyId, string Name, string Email);

    private sealed record NotReached(string Name, string Why);

    private sealed record InviteDraft(string Subject, string Body, string Signature, List<GuestLine> Going, List<NotReached> LeftOut, string? Problem);

    private sealed record AddedPeople(int Count, int Already);

    private sealed record Line(Guid PartyId, string Status, bool Unsent, string? CantEmail, string? Delivery);

    private sealed record ListPage(List<Line> Attendees);

    private sealed record InviteHtml(string Html);

    [Fact]
    public async Task A_list_is_added_checked_sent_and_topped_up_without_anyone_being_invited_twice()
    {
        // David, 25 Nov 2026: add clients or a client list, then Send invitations shows what's going and sends it; later,
        // add more, and the same list again doesn't send anyone a second one.
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var title = $"Stable Visit {Guid.NewGuid():N}"[..24];
        var id = (await (await staff.PostApiAsync("/api/social", new { title, kind = "StableVisit", date = day, time = "10:00", venue = "Randwick" })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        var list = (await (await staff.PostApiAsync("/api/client-lists", new { name = $"Visit {title}" })).Content.ReadFromJsonAsync<ListCreated>())!.Id;
        await staff.PostApiAsync($"/api/client-lists/{list}/add", new { clientIds = new[] { seed.AnnId } });

        async Task<AddedPeople> Add(object who) => (await (await staff.PostApiAsync($"/api/social/{id}/attendees", who)).Content.ReadFromJsonAsync<AddedPeople>())!;
        async Task<InviteDraft> Draft() => (await staff.GetFromJsonAsync<InviteDraft>($"/api/social/{id}/invitation"))!;
        async Task<List<Line>> Lines() => (await staff.GetFromJsonAsync<ListPage>($"/api/social/{id}"))!.Attendees;
        Task<HttpResponseMessage> Send(InviteDraft d) => staff.PostApiAsync($"/api/social/{id}/invite", new { subject = d.Subject, body = d.Body, signature = d.Signature, clientIds = d.Going.Select(g => g.PartyId) });
        int Emails(string to) => Api.Emails.Sent.Count(e => e.Email.Subject.Contains(title) && e.Email.ToAddress == to);

        // The list goes on; nobody is emailed by that.
        Assert.Equal(new AddedPeople(1, 0), await Add(new { listIds = new[] { list } }));
        await DispatchAsync();
        Assert.Equal(0, Emails(seed.AnnEmail));

        // What Send invitations shows: who, the words made from the event, and the email itself.
        var draft = await Draft();
        Assert.Null(draft.Problem);
        Assert.Equal([seed.AnnEmail], draft.Going.Select(g => g.Email));
        Assert.Equal($"Invitation: {title}", draft.Subject);
        Assert.Contains(title, draft.Body);
        Assert.Contains(seed.TenantName, draft.Signature);
        var html = (await (await staff.PostApiAsync($"/api/social/{id}/invitation/sample", new { subject = draft.Subject, body = "Come and see her <now>.", signature = "" })).Content.ReadFromJsonAsync<InviteHtml>())!.Html;
        Assert.Contains("Hi Ann,", html);
        Assert.Contains("Come and see her &lt;now&gt;.", html);
        Assert.Contains("I&#39;ll come", html);
        Assert.Contains("/email-preview", html);

        Assert.Equal(HttpStatusCode.Created, (await Send(draft)).StatusCode);
        await DispatchAsync();
        Assert.Equal(1, Emails(seed.AnnEmail));
        var ann = Assert.Single(await Lines());
        Assert.Equal((false, "Sent"), (ann.Unsent, ann.Delivery));

        // The same list, now with Bob on it: only Bob is new, and only Bob is sent it, with the same words ready.
        await staff.PostApiAsync($"/api/client-lists/{list}/add", new { clientIds = new[] { seed.BobId } });
        Assert.Equal(new AddedPeople(1, 1), await Add(new { listIds = new[] { list }, clientIds = new[] { seed.AnnId } }));
        Assert.DoesNotContain((await Draft()).Going, g => g.PartyId == seed.AnnId);
        Assert.Equal(HttpStatusCode.Created, (await Send(await Draft())).StatusCode);
        await DispatchAsync();
        Assert.Equal(1, Emails(seed.AnnEmail));
        Assert.Single(Api.Emails.Sent, e => e.Email.Subject.Contains(title) && e.Email.ToName == "Bob Owner");
        Assert.Empty((await Draft()).Going);

        // Nothing to add, not their business's list, or a viewer.
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostApiAsync($"/api/social/{id}/attendees", new { listIds = Array.Empty<Guid>() })).StatusCode);
        using var otherStaff = await Api.SignedInAsync(db.A.TenantId, MemberRole.Coordinator);
        Assert.Equal(HttpStatusCode.NotFound, (await otherStaff.GetAsync($"/api/social/{id}/invitation")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherStaff.PostApiAsync($"/api/social/{id}/attendees", new { listIds = new[] { list } })).StatusCode);
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/api/social/{id}/invitation")).StatusCode);
    }

    [Fact]
    public async Task Someone_an_invitation_could_not_go_to_is_shown_as_not_invited_and_why()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await staff.PostApiAsync("/api/social", new { title = "Tour", kind = "Tour", date = day })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        await staff.PostApiAsync($"/api/social/{id}/attendees", new { clientIds = new[] { seed.AnnId, seed.BobId } });

        // Bob unsubscribes between the invitation being sent and it going out: he's not invited after all.
        await staff.PostApiAsync($"/api/social/{id}/invite", new { subject = "Tour", body = "Join us.", clientIds = new[] { seed.AnnId, seed.BobId } });
        await using (var context = db.ContextFor(seed.TenantId))
        {
            (await context.Parties.SingleAsync(p => p.Id == seed.BobId)).Unsubscribe(DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        await DispatchAsync();
        var lines = (await staff.GetFromJsonAsync<ListPage>($"/api/social/{id}"))!.Attendees;
        var bob = lines.Single(a => a.PartyId == seed.BobId);
        Assert.Equal((true, "Unsubscribed", null), (bob.Unsent, bob.CantEmail, bob.Delivery));
        Assert.Equal("Sent", lines.Single(a => a.PartyId == seed.AnnId).Delivery);

        // Send invitations says so, rather than leaving him out quietly.
        var draft = (await staff.GetFromJsonAsync<InviteDraft>($"/api/social/{id}/invitation"))!;
        Assert.Empty(draft.Going);
        Assert.Equal(["Unsubscribed"], draft.LeftOut.Select(l => l.Why));
    }

    private sealed record SentLine(Guid MailoutId, string Subject, int Recipients, bool ToGuests);

    private sealed record SentPage(List<SentLine> Invitations);

    [Fact]
    public async Task Guests_can_be_written_to_by_their_answer_after_the_invitation()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var title = $"Stable Visit {Guid.NewGuid().ToString("N")[..6]}";
        var id = (await (await staff.PostApiAsync("/api/social", new { title, kind = "StableVisit", date = day, time = "10:00", endDate = (string?)null,
            venue = "The stables", places = (int?)null, notes = (string?)null })).Content.ReadFromJsonAsync<SocialMade>())!.Id;

        // Nobody invited yet: there's nobody to write to.
        object Message(string subject, params string[] statuses) =>
            new { subject, body = "Parking is behind the main barn.", signature = (string?)null, statuses, attachmentIds = Array.Empty<Guid>() };
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostApiAsync($"/api/social/{id}/message", Message("Parking", "Coming", "Invited"))).StatusCode);

        await staff.PostApiAsync($"/api/social/{id}/invite", new { subject = title, body = "Come and see the horses.", listIds = Array.Empty<Guid>(),
            statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId, seed.BobId }, horseId = (Guid?)null, signature = (string?)null, attachmentIds = Array.Empty<Guid>() });
        await DispatchAsync();
        var invitation = Api.Emails.Sent.Last(e => e.Email.ToAddress == seed.AnnEmail && e.Email.Subject == title).Email;
        using var anyone = Api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await anyone.PostAsync(new Uri(Regex.Match(invitation.TextBody, @"I'll come: (\S+)").Groups[1].Value).AbsolutePath,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["answer"] = "Coming", ["places"] = "2", ["note"] = "" }));

        // Who it would go to, by their answer, before anything is sent.
        var coming = (await staff.GetFromJsonAsync<InviteDraft>($"/api/social/{id}/message?statuses=Coming"))!;
        Assert.Equal(["Ann Owner"], coming.Going.Select(g => g.Name));
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostApiAsync($"/api/social/{id}/message", Message("Parking"))).StatusCode); // no answers chosen

        // To those coming: Ann alone, about the event, with no buttons to answer again.
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/social/{id}/message", Message("Parking", "Coming"))).StatusCode);
        await DispatchAsync();
        var parking = Api.Emails.Sent.Where(e => e.Email.Subject == "Parking").Select(e => e.Email).ToList();
        var toAnn = Assert.Single(parking);
        Assert.Equal(seed.AnnEmail, toAnn.ToAddress);
        Assert.Contains(title, toAnn.HtmlBody);
        Assert.Contains("Parking is behind the main barn.", toAnn.TextBody);
        Assert.DoesNotContain("I'll come:", toAnn.TextBody);

        // To those who haven't answered: Bob, whose copy has the buttons.
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/social/{id}/message", Message("Last call", "Invited"))).StatusCode);
        await DispatchAsync();
        var toBob = Assert.Single(Api.Emails.Sent, e => e.Email.Subject == "Last call").Email;
        Assert.Equal("Bob Owner", toBob.ToName);
        Assert.Contains("I'll come:", toBob.TextBody);

        // The page tells messages from invitations; the next invitation keeps the invitation's words; nobody is re-invited.
        var sent = (await staff.GetFromJsonAsync<SentPage>($"/api/social/{id}"))!.Invitations;
        Assert.Equal([false, true, true], sent.Select(s => s.ToGuests));
        Assert.Equal("Come and see the horses.", (await staff.GetFromJsonAsync<InviteDraft>($"/api/social/{id}/invitation"))!.Body);
        var lines = (await staff.GetFromJsonAsync<SocialPage>($"/api/social/{id}"))!.Attendees;
        Assert.Equal(("Coming", "Invited"), (lines.Single(a => a.PartyId == seed.AnnId).Status, lines.Single(a => a.PartyId == seed.BobId).Status));

        // A viewer can't send one.
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostApiAsync($"/api/social/{id}/message", Message("Nope", "Coming"))).StatusCode);
    }
}
