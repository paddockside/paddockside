using System.Globalization;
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
    private sealed record HomeLine(string Title, string Summary, string When, string Path, bool Fresh, bool Mine);

    private sealed record HomeSocialLine(Guid Id, string Title, string When, string Count);

    private sealed record HomeTopView(List<HomeLine> Mine, int Others, List<HomeLine> FromContacts, List<HomeSocialLine> ThisWeek);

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
        Assert.Contains(home.FromContacts, c => c.Title.StartsWith("Trainer Tess Trainer on Bel Esprit", StringComparison.Ordinal));
        var week = Assert.Single(home.ThisWeek);
        Assert.Equal(("Stable visit", "0 of 20 places"), (week.Title, week.Count));

        // Sam sent nothing: nothing is his, and both are the team's.
        var his = (await sam.GetFromJsonAsync<HomeTopView>("/api/home"))!;
        Assert.Empty(his.Mine);
        Assert.Equal(2, his.Others);
        var all = (await sam.GetFromJsonAsync<List<HomeLine>>("/api/home/waiting"))!;
        Assert.Equal(2, all.Count);
        Assert.DoesNotContain(all, w => w.Mine);
    }
}
