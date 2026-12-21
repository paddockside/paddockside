using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// "Take off" on an event takes someone off that event only, their "coming" with it, and keeps them off: the list the
/// invitation went to is untouched, a second invitation to it passes them by, and their old link doesn't bring them back.
/// Adding them by name does (David, 21 Dec 2026).
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record AddedToEvent(int Count, int Already, int TakenOff);

    [Fact]
    public async Task Taking_someone_off_an_event_removes_their_answer_keeps_their_list_and_keeps_them_off()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await staff.PostApiAsync("/api/social", new { title = "Spring Drinks", kind = "Other", date = day, time = "18:00", endDate = (string?)null,
            venue = "The Rocks", places = 10, notes = (string?)null })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        var list = (await (await staff.PostApiAsync("/api/client-lists", new { name = "Drinks crowd" })).Content.ReadFromJsonAsync<ListCreated>())!.Id;
        await staff.PostApiAsync($"/api/client-lists/{list}/add", new { clientIds = new[] { seed.AnnId, seed.BobId } });
        object Invitation(Guid[] listIds, Guid[] clientIds) => new { subject = "Spring Drinks", body = "Come for a drink.", listIds, statuses = Array.Empty<string>(),
            clientIds, horseId = (Guid?)null, signature = (string?)null, attachmentIds = Array.Empty<Guid>() };
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/social/{id}/invite", Invitation([list], []))).StatusCode);
        await DispatchAsync();

        // Ann says she's coming, by accident.
        var email = Api.Emails.Sent.Last(e => e.Email.ToAddress == seed.AnnEmail && e.Email.Subject == "Spring Drinks").Email;
        var link = new Uri(Regex.Match(email.TextBody, @"I'll come: (\S+)").Groups[1].Value);
        using var anyone = Api.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await anyone.PostAsync(link.AbsolutePath, new FormUrlEncodedContent(new Dictionary<string, string> { ["answer"] = "Coming", ["places"] = "2", ["note"] = "" }));
        Assert.Equal(2, (await staff.GetFromJsonAsync<SocialPage>($"/api/social/{id}"))!.Event.Coming);

        // Taken off: her line and her two places go; she stays on the list it was mailed to.
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PostApiAsync($"/api/social/{id}/attendees/{seed.AnnId}/remove", new { })).StatusCode);
        var page = (await staff.GetFromJsonAsync<SocialPage>($"/api/social/{id}"))!;
        Assert.Equal(0, page.Event.Coming);
        Assert.DoesNotContain(page.Attendees, a => a.PartyId == seed.AnnId);
        await using (var context = db.ContextFor(seed.TenantId))
            Assert.Contains((await context.ClientLists.FindAsync(list))!.Members, m => m.PartyId == seed.AnnId);

        // Her old link doesn't put her back, and the list passes her by.
        Assert.Contains("not on the list for Spring Drinks", await anyone.GetStringAsync(link.PathAndQuery));
        Assert.DoesNotContain((await staff.GetFromJsonAsync<SocialPage>($"/api/social/{id}"))!.Attendees, a => a.PartyId == seed.AnnId);
        var added = (await (await staff.PostApiAsync($"/api/social/{id}/attendees", new { listIds = new[] { list } })).Content.ReadFromJsonAsync<AddedToEvent>())!;
        Assert.Equal((0, 1, 1), (added.Count, added.Already, added.TakenOff));
        var before = Api.Emails.Sent.Count(e => e.Email.ToAddress == seed.AnnEmail);
        await staff.PostApiAsync($"/api/social/{id}/invite", Invitation([list], []));
        await DispatchAsync();
        Assert.Equal(before, Api.Emails.Sent.Count(e => e.Email.ToAddress == seed.AnnEmail));

        // Added by name, she's back.
        added = (await (await staff.PostApiAsync($"/api/social/{id}/attendees", new { clientIds = new[] { seed.AnnId } })).Content.ReadFromJsonAsync<AddedToEvent>())!;
        Assert.Equal((1, 0), (added.Count, added.TakenOff));
        Assert.Contains("How many places", await anyone.GetStringAsync(link.PathAndQuery));
    }
}
