using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The top of Home (David, 3 Dec 2026, the mobile redesign): replies waiting for you first, a count of the rest, what
/// trainers sent lately, and this week's social events.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record HomeLine(string Title, string Summary, string When, string Path, bool Fresh, bool Mine, string? Key = null, string? SetAside = null);

    private sealed record HomeSocialLine(Guid Id, string Title, string When, string Count);

    private sealed record HomeLatelyLine(string Title, string Detail, string? Note, string Path);

    private sealed record HomeTopView(List<HomeLine> Mine, int Others, List<HomeLine> Older, int OthersOlder, List<HomeLatelyLine> Lately, List<HomeSocialLine> ThisWeek,
        string? FirstName, bool ShowGuide, bool CanSetAside);

    private sealed record HomeWaitingView(List<HomeLine> Waiting, List<HomeLine> Older, bool CanSetAside);

    [Fact]
    public async Task Home_shows_replies_waiting_for_you_then_the_rest_trainers_and_this_weeks_social()
    {
        var seed = await SeedAsync();
        var (kateEmail, katePassword) = await Api.CreatePersonAsync(seed.TenantId, MemberRole.Coordinator);
        using var kate = await Api.SignedInWithAsync(kateEmail, katePassword);
        using var sam = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var now = DateTimeOffset.UtcNow;
        await using (var context = db.ContextFor(seed.TenantId))
        {
            foreach (var m in await context.StreamItems.Where(i => i.Direction == StreamItemDirection.Inbound && i.Kind == StreamItemKind.Message).ToListAsync())
                m.NoReplyNeeded(now);
            await context.SaveChangesAsync();
        }

        // Kate's update; Ann replies to it. Bob writes to the horse on his own. The trainer writes in.
        await kate.PostApiAsync($"/api/horses/{seed.HorseId}/updates",
            new { key = Guid.NewGuid(), eventId = seed.EventId, scope = "Owners", body = "She galloped well.", uploadIds = Array.Empty<Guid>(), namedParties = Array.Empty<Guid>() });
        var trainer = new Party(seed.TenantId, "Tess Trainer");
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var horse = await context.Horses.SingleAsync(h => h.Id == seed.HorseId);
            var e = await context.Events.SingleAsync(x => x.Id == seed.EventId);
            var update = await context.StreamItems.Where(i => i.EventId == seed.EventId && i.SentByPersonId != null).FirstAsync();
            context.Parties.Add(trainer);
            context.HorseContacts.Add(new HorseContact(horse, trainer, ContactRole.Trainer, now.AddDays(-1)));
            context.StreamItems.AddRange(
                update.Reply(horse, e, "Ann Owner", seed.AnnId, "Email", "What time is she racing?", DateTimeOffset.UtcNow),
                StreamItem.FromOwner(horse, null, await context.Parties.SingleAsync(p => p.Id == seed.BobId), "Any news on the scan?", DateTimeOffset.UtcNow),
                StreamItem.Inbound(horse, e, "Track work", "Worked 800m in 49.", "Tess Trainer", trainer.Id, "Email", DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        var day = DateTime.Today.AddDays(3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await kate.PostApiAsync("/api/social", new { title = "Stable visit", kind = "StableVisit", date = day, places = 20 });
        await kate.PostApiAsync("/api/social", new { title = "Next month's lunch", kind = "Lunch", date = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });

        var home = (await kate.GetFromJsonAsync<HomeTopView>("/api/home"))!;
        var mine = Assert.Single(home.Mine);
        Assert.Equal(("Ann Owner on Bel Esprit · Caulfield, Saturday", true, true, $"events/{seed.EventId}"), (mine.Title, mine.Fresh, mine.Mine, mine.Path));
        Assert.Contains("What time is she racing?", mine.Summary);
        Assert.Equal(1, home.Others); // Bob's
        Assert.Contains(home.Lately, c => c.Title.StartsWith("Trainer Tess Trainer on Bel Esprit", StringComparison.Ordinal));
        Assert.Contains(home.Lately, c => c.Detail.StartsWith("Sent to the owners", StringComparison.Ordinal));
        var week = Assert.Single(home.ThisWeek);
        Assert.Equal(("Stable visit", "0 of 20 places"), (week.Title, week.Count));

        // Sam sent nothing: nothing is his, and both are the team's.
        var his = (await sam.GetFromJsonAsync<HomeTopView>("/api/home"))!;
        Assert.Empty(his.Mine);
        Assert.Equal(2, his.Others);
        var all = (await sam.GetFromJsonAsync<HomeWaitingView>("/api/home/waiting"))!.Waiting;
        Assert.Equal(2, all.Count);
        Assert.DoesNotContain(all, w => w.Mine);
    }

    /// <summary>David, 29 Dec 2026: "I'd really like to be able to dismiss it", and a stale date that moves them to Older.</summary>
    [Fact]
    public async Task A_reply_can_be_set_aside_for_everyone_and_put_back_and_a_week_old_one_moves_to_older()
    {
        var seed = await SeedAsync();
        using var kate = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        using var sam = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        await kate.PostApiAsync($"/api/horses/{seed.HorseId}/updates",
            new { key = Guid.NewGuid(), eventId = seed.EventId, scope = "Owners", body = "She galloped well.", uploadIds = Array.Empty<Guid>(), namedParties = Array.Empty<Guid>() });
        Guid testReply, oldReply;
        await using (var context = db.ContextFor(seed.TenantId))
        {
            foreach (var m in await context.StreamItems.Where(i => i.Direction == StreamItemDirection.Inbound && i.Kind == StreamItemKind.Message).ToListAsync())
                m.NoReplyNeeded(DateTimeOffset.UtcNow.AddDays(-60)); // set aside too long ago to list
            var horse = await context.Horses.SingleAsync(h => h.Id == seed.HorseId);
            var e = await context.Events.SingleAsync(x => x.Id == seed.EventId);
            var update = await context.StreamItems.Where(i => i.EventId == seed.EventId && i.SentByPersonId != null).FirstAsync();
            var test = update.Reply(horse, e, "Ann Owner", seed.AnnId, "Portal", "Test reply, please ignore.", DateTimeOffset.UtcNow);
            var old = update.Reply(horse, e, "Bob Owner", seed.BobId, "Portal", "Will she run if it's wet?", DateTimeOffset.UtcNow);
            context.StreamItems.AddRange(test, old);
            await context.SaveChangesAsync();
            (testReply, oldReply) = (test.Id, old.Id);
            var eightDaysAgo = DateTimeOffset.UtcNow.AddDays(-8);
            await context.StreamItems.Where(i => i.Id == oldReply).ExecuteUpdateAsync(s => s.SetProperty(i => i.RecordedAt, eightDaysAgo));
        }

        async Task<HomeTopView> Home(HttpClient who) => (await who.GetFromJsonAsync<HomeTopView>("/api/home"))!;
        var home = await Home(kate);
        Assert.True(home.CanSetAside);
        var line = Assert.Single(home.Mine);
        Assert.Equal($"stream:{testReply}", line.Key);
        var older = Assert.Single(home.Older);
        Assert.Equal(($"stream:{oldReply}", (string?)null), (older.Key, older.SetAside));
        Assert.Equal((0, 0), (home.Others, home.OthersOlder));
        Assert.Equal((1, 1), ((await Home(sam)).Others, (await Home(sam)).OthersOlder));

        // Read-only staff can't; a made-up message isn't found; another business's staff can't see it.
        Assert.False((await Home(viewer)).CanSetAside);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostApiAsync("/api/home/waiting/set-aside", new { key = line.Key })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await kate.PostApiAsync("/api/home/waiting/set-aside", new { key = "stream:nonsense" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await kate.PostApiAsync("/api/home/waiting/set-aside", new { key = $"reply:{Guid.NewGuid()}" })).StatusCode);
        var other = await SeedAsync();
        using var stranger = await Api.SignedInAsync(other.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostApiAsync("/api/home/waiting/set-aside", new { key = line.Key })).StatusCode);

        // Sam sets it aside: gone for Kate too, kept under Older with who did it.
        Assert.Equal(HttpStatusCode.NoContent, (await sam.PostApiAsync("/api/home/waiting/set-aside", new { key = line.Key })).StatusCode);
        home = await Home(kate);
        Assert.Empty(home.Mine);
        Assert.Equal(2, home.Older.Count);
        var aside = home.Older.Single(o => o.Key == line.Key);
        Assert.Contains("@", aside.SetAside); // Sam has no name set, so the address
        Assert.Contains("Test reply", aside.Summary);
        Assert.True(aside.Mine);

        Assert.Equal(HttpStatusCode.NoContent, (await kate.PostApiAsync("/api/home/waiting/put-back", new { key = line.Key })).StatusCode);
        home = await Home(kate);
        Assert.Equal(line.Key, Assert.Single(home.Mine).Key);
        Assert.Single(home.Older);
    }

    [Fact]
    public async Task The_guide_on_home_shows_until_that_person_hides_it()
    {
        var seed = await SeedAsync();
        using var kate = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        using var sam = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        Assert.True((await kate.GetFromJsonAsync<HomeTopView>("/api/home"))!.ShowGuide);
        Assert.Equal(HttpStatusCode.NoContent, (await kate.PostApiAsync("/api/home/guide/hide", new { })).StatusCode);
        Assert.False((await kate.GetFromJsonAsync<HomeTopView>("/api/home"))!.ShowGuide);
        Assert.True((await sam.GetFromJsonAsync<HomeTopView>("/api/home"))!.ShowGuide);
    }
}
