using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The owner home, horse timeline and event page (search-reporting.md §3): unread counts per person per item,
/// "Contact {tenant}" landing in the stream for staff and that owner only, and other owners named only when the
/// tenant allows. Shares the sign-in tests' seed: Bel Esprit, owned by Ann and Bob.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record HomeHorse(Guid Id, string Name, int Unread);

    private sealed record Card(Guid Id, string Status, int Unread);

    private sealed record Update(Guid ItemId, string Summary, bool Unread);

    private sealed record PortalItem(Guid Id, string Kind, string Body, string? Author, bool Unread, bool Mine);

    private sealed record PortalEvent(Card Event, List<PortalItem> Items);

    [Fact]
    public async Task New_items_count_as_unread_until_the_owner_opens_the_event()
    {
        var seed = await SeedAsync();
        using var ann = await SignInAsync(seed.AnnEmail);

        // The tickets message and the (corrected) barrier draw: two new things, on the horse and on its race.
        Assert.Equal(2, (await ann.GetFromJsonAsync<List<HomeHorse>>("/api/my/horses"))!.Single().Unread);
        Assert.Equal(2, (await ann.GetFromJsonAsync<List<Card>>($"/api/my/horses/{seed.HorseId}/events"))!.Single(e => e.Id == seed.EventId).Unread);
        var page = await ann.GetFromJsonAsync<PortalEvent>($"/api/my/events/{seed.EventId}");
        Assert.Equal(2, page!.Items.Count(i => i.Unread));

        Assert.Equal(HttpStatusCode.NoContent, (await ann.PostApiAsync($"/api/my/events/{seed.EventId}/seen", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ann.PostApiAsync($"/api/my/events/{seed.EventId}/seen", new { })).StatusCode); // twice is fine

        Assert.Equal(0, (await ann.GetFromJsonAsync<List<HomeHorse>>("/api/my/horses"))!.Single().Unread);
        Assert.DoesNotContain((await ann.GetFromJsonAsync<PortalEvent>($"/api/my/events/{seed.EventId}"))!.Items, i => i.Unread);
        Assert.DoesNotContain((await ann.GetFromJsonAsync<List<Update>>("/api/my/updates"))!, u => u.Unread);

        // Per person: Ann reading it doesn't mark it read for Bob.
        using var bob = await SignInAsync(BobEmail(seed));
        Assert.Equal(2, (await bob.GetFromJsonAsync<List<HomeHorse>>("/api/my/horses"))!.Single().Unread);

        // Another tenant's event cannot be marked.
        Assert.Equal(HttpStatusCode.NotFound, (await ann.PostApiAsync($"/api/my/events/{db.A.EventId}/seen", new { })).StatusCode);
    }

    [Fact]
    public async Task Contact_reaches_staff_on_the_horse_and_only_the_owner_who_wrote_it()
    {
        var seed = await SeedAsync();
        using var ann = await SignInAsync(seed.AnnEmail);

        Assert.Equal(HttpStatusCode.BadRequest, (await ann.PostApiAsync($"/api/my/events/{seed.EventId}/contact", new { body = "  " })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.PostApiAsync($"/api/my/events/{db.A.EventId}/contact", new { body = "Hello" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await ann.PostApiAsync($"/api/my/events/{seed.EventId}/contact", new { body = "Can we visit the stable on Friday?" })).StatusCode);

        // Ann sees it as hers, and it isn't news to her.
        var mine = (await ann.GetFromJsonAsync<PortalEvent>($"/api/my/events/{seed.EventId}"))!.Items.Single(i => i.Body == "Can we visit the stable on Friday?");
        Assert.True(mine.Mine);
        Assert.False(mine.Unread);
        Assert.Equal("You", mine.Author);
        Assert.DoesNotContain((await ann.GetFromJsonAsync<List<Update>>("/api/my/updates"))!, u => u.Summary.Contains("visit the stable"));

        // Staff see it on the race, from her, through the portal.
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var staffPage = await staff.GetStringAsync($"/api/events/{seed.EventId}");
        Assert.Contains("Can we visit the stable on Friday?", staffPage);
        Assert.Contains("Ann Owner", staffPage);

        // Bob never does.
        using var bob = await SignInAsync(BobEmail(seed));
        Assert.DoesNotContain((await bob.GetFromJsonAsync<PortalEvent>($"/api/my/events/{seed.EventId}"))!.Items, i => i.Body.Contains("visit the stable"));
    }

    [Fact]
    public async Task Other_owners_are_never_named()
    {
        var seed = await SeedAsync();
        using var ann = await SignInAsync(seed.AnnEmail);
        var page = await ann.GetStringAsync($"/api/my/events/{seed.EventId}");
        Assert.DoesNotContain("Bob Owner", page);
    }

    private sealed record GlanceField(string Label, string Value);

    private sealed record ShareView(string Line, string Detail);

    private sealed record PortalEventPanel(string Heading, string GlanceTitle, List<GlanceField> Glance, ShareView Share, object? Tickets, List<object> Earlier);

    [Fact]
    public async Task The_event_page_says_what_is_happening_and_their_share_without_naming_anyone()
    {
        var seed = await SeedAsync();
        using var ann = await SignInAsync(seed.AnnEmail);
        var page = (await ann.GetFromJsonAsync<PortalEventPanel>($"/api/my/events/{seed.EventId}"))!;

        // Caulfield is five days away: named by its weekday.
        var sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
        var weekday = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddDays(5), sydney).ToString("dddd", System.Globalization.CultureInfo.GetCultureInfo("en-AU"));
        Assert.Equal($"Bel Esprit races at Caulfield on {weekday}", page.Heading);
        Assert.Equal($"{weekday} at a glance", page.GlanceTitle);
        Assert.Equal(new GlanceField("Barrier", "9"), Assert.Single(page.Glance)); // the corrected barrier, once

        // Half the horse, with one other owner: counted, never named.
        Assert.Equal("50% of Bel Esprit", page.Share.Line);
        Assert.EndsWith("with 1 other owner", page.Share.Detail);
        Assert.Null(page.Tickets); // she hasn't been asked
        Assert.Empty(page.Earlier);
    }

    private sealed record RaceDay(string? Gate, string? Dining, string? Note);

    private sealed record WithRaceDay(RaceDay? RaceDay);

    [Fact]
    public async Task Staff_give_owners_the_gate_and_dining_for_a_race_and_saving_sends_nothing()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        using var ann = await SignInAsync(seed.AnnEmail);
        var sentBefore = Api.Emails.Sent.Count;

        Assert.Equal(HttpStatusCode.NoContent, (await staff.PutApiAsync($"/api/events/{seed.EventId}/race-day",
            new { gate = "  Owners' entrance, bring your phone ", dining = "Chairman's dining room", note = "" })).StatusCode);
        Assert.Equal(new RaceDay("Owners' entrance, bring your phone", "Chairman's dining room", null),
            (await staff.GetFromJsonAsync<WithRaceDay>($"/api/events/{seed.EventId}"))!.RaceDay);

        Assert.Equal("Chairman's dining room", (await ann.GetFromJsonAsync<WithRaceDay>($"/api/my/events/{seed.EventId}"))!.RaceDay!.Dining);
        Assert.Equal(sentBefore, Api.Emails.Sent.Count);

        // Cleared, owners see nothing; too long, or not a race, is refused; a viewer can't; another tenant's isn't found.
        await staff.PutApiAsync($"/api/events/{seed.EventId}/race-day", new { gate = "", dining = " ", note = (string?)null });
        Assert.Null((await ann.GetFromJsonAsync<WithRaceDay>($"/api/my/events/{seed.EventId}"))!.RaceDay);
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PutApiAsync($"/api/events/{seed.EventId}/race-day", new { gate = new string('x', 201), dining = "", note = "" })).StatusCode);
        var vet = (await (await staff.PostApiAsync($"/api/horses/{seed.HorseId}/events", new { type = "Veterinary", title = "Scope", keyDate = (string?)null, open = true }))
            .Content.ReadFromJsonAsync<CreatedEvent>())!.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PutApiAsync($"/api/events/{vet}/race-day", new { gate = "Main gate", dining = "", note = "" })).StatusCode);
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutApiAsync($"/api/events/{seed.EventId}/race-day", new { gate = "Main gate", dining = "", note = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await staff.PutApiAsync($"/api/events/{db.A.EventId}/race-day", new { gate = "Main gate", dining = "", note = "" })).StatusCode);
    }

    [Fact]
    public async Task Staff_view_an_event_as_one_owner_sees_it_and_nothing_is_marked_seen()
    {
        var seed = await SeedAsync();
        using var ann = await SignInAsync(seed.AnnEmail);
        Assert.Equal(HttpStatusCode.Created, (await ann.PostApiAsync($"/api/my/events/{seed.EventId}/contact", new { body = "Ann's private question" })).StatusCode);

        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var asAnn = await staff.GetFromJsonAsync<PortalEvent>($"/api/events/{seed.EventId}/as-owner/{seed.AnnId}");
        var asBob = await staff.GetFromJsonAsync<PortalEvent>($"/api/events/{seed.EventId}/as-owner/{seed.BobId}");

        // The same page each owner gets: no staff notes, her own message only for her, and nobody else named.
        Assert.DoesNotContain(asAnn!.Items, i => i.Id == seed.NoteId);
        Assert.Contains(asAnn.Items, i => i.Body == "Ann's private question" && i.Mine);
        Assert.DoesNotContain(asBob!.Items, i => i.Body == "Ann's private question");
        Assert.DoesNotContain("Ann Owner", await staff.GetStringAsync($"/api/events/{seed.EventId}/as-owner/{seed.BobId}"));

        // Looking as Bob doesn't read his updates for him.
        using var bob = await SignInAsync(BobEmail(seed));
        Assert.Equal(2, (await bob.GetFromJsonAsync<List<HomeHorse>>("/api/my/horses"))!.Single().Unread);

        // Not someone who isn't an owner here, not another tenant's event, and not for owners themselves.
        Assert.Equal(HttpStatusCode.NotFound, (await staff.GetAsync($"/api/events/{seed.EventId}/as-owner/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await staff.GetAsync($"/api/events/{db.A.EventId}/as-owner/{seed.AnnId}")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await ann.GetAsync($"/api/events/{seed.EventId}/as-owner/{seed.AnnId}")).StatusCode);
    }

    private sealed record Choice(string Code, bool Important, string Email, string Text);

    private sealed record Choices(List<Choice> Categories, string? Email, string? Mobile, bool TextsAvailable, bool TextsStopped);

    private sealed record Sent(Guid Id, int Recipients);

    [Fact]
    public async Task Owners_choose_what_they_are_sent_and_important_news_still_reaches_them()
    {
        var seed = await SeedAsync();
        using var ann = await SignInAsync(seed.AnnEmail);
        using var bob = await SignInAsync(BobEmail(seed));

        var page = (await ann.GetFromJsonAsync<Choices>("/api/my/notifications"))!;
        var results = page.Categories.Single(c => c.Code == "results");
        Assert.Equal((true, "on", "on"), (results.Important, results.Email, results.Text));        // Ann has both an address and a mobile
        Assert.Equal("unavailable", (await bob.GetFromJsonAsync<Choices>("/api/my/notifications"))!.Categories.Single(c => c.Code == "results").Text); // Bob has no mobile

        // Bob switches off stable updates by email; switching off his only way to hear results is refused.
        Assert.Equal(HttpStatusCode.NoContent, (await bob.PutApiAsync("/api/my/notifications", new { category = "stable-updates", channel = "Email", enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await bob.PutApiAsync("/api/my/notifications", new { category = "results", channel = "Email", enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await bob.PutApiAsync("/api/my/notifications", new { category = "results", channel = "Text", enabled = true })).StatusCode); // no number
        // Ann keeps text on for results, so she may switch email off.
        Assert.Equal(HttpStatusCode.NoContent, (await ann.PutApiAsync("/api/my/notifications", new { category = "results", channel = "Email", enabled = false })).StatusCode);
        Assert.Equal("off", (await ann.GetFromJsonAsync<Choices>("/api/my/notifications"))!.Categories.Single(c => c.Code == "results").Email);

        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);

        // A stable update: Ann by email; Bob switched those off, so only the portal has it for him.
        var update = await (await staff.PostApiAsync($"/api/events/{seed.EventId}/items",
            new { audience = "Owners", scope = "Owners", step = (string?)null, channel = "Preferred", namedParties = (Guid[]?)null, body = "Worked well this morning." })).Content.ReadFromJsonAsync<Sent>();
        Assert.Equal(1, update!.Recipients);
        Assert.Contains((await bob.GetFromJsonAsync<PortalEvent>($"/api/my/events/{seed.EventId}"))!.Items, i => i.Body == "Worked well this morning.");

        // A result: Ann chose text only, but texts can't be sent yet, so it comes by email rather than not at all.
        var result = await (await staff.PostApiAsync($"/api/events/{seed.EventId}/items",
            new { audience = "Owners", scope = "Owners", step = "Result", channel = "Preferred", namedParties = (Guid[]?)null, body = "Second, beaten a nose." })).Content.ReadFromJsonAsync<Sent>();
        Assert.Equal(2, result!.Recipients);
    }

    /// <summary>Bob's address follows the seed's pattern: "bob-{suffix}@owners.test", the suffix ending the tenant name.</summary>
    private static string BobEmail(Seed seed) => $"bob-{seed.TenantName["Owners ".Length..]}@owners.test";
}
