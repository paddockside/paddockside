using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Api.Digests;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The summary emails (David, 2 Dec 2026): at set hours, one to the business with everything new since the last, and one to
/// each member of staff with clients' replies to what they sent. Nothing is listed twice; nothing new, no email.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record DigestSettingsView(string Frequency, List<int> Hours, bool CanChangeHours, string TeamTo);

    /// <summary>The business's summary hours set so that one is due now, and the next two hours on.</summary>
    private async Task<int> DueNowAsync(Guid tenantId)
    {
        var hour = Paddockside.Api.Formatting.Words.Local(DateTimeOffset.UtcNow).Hour;
        await using var context = db.ContextFor(tenantId);
        (await context.Tenants.SingleAsync()).SetDigestHours([hour, (hour + 2) % 24, (hour + 4) % 24]);
        await context.SaveChangesAsync();
        return hour;
    }

    /// <summary>Sets when an item arrived here, to stand in for time passing between the emails.</summary>
    private static Task ArrivedAtAsync(Paddockside.Infrastructure.Persistence.PaddocksideDbContext context, Guid id, DateTimeOffset at) =>
        context.Database.ExecuteSqlInterpolatedAsync($"UPDATE StreamItems SET RecordedAt = {at} WHERE Id = {id}");

    private async Task<int> RunDigestsAsync(Guid tenantId, DateTimeOffset now)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DigestRunner>().RunTenantAsync(tenantId, now, CancellationToken.None);
    }

    private List<Paddockside.Application.Messaging.OutboundEmail> DigestsTo(string address) =>
        Api.Emails.Sent.Select(s => s.Email).Where(e => e.ToAddress == address && e.Metadata.GetValueOrDefault("purpose") == "digest").ToList();

    [Fact]
    public async Task Summary_emails_list_whats_new_once_for_the_team_and_each_persons_own_replies()
    {
        var seed = await SeedAsync();
        var (adminEmail, adminPassword) = await Api.CreatePersonAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var admin = await Api.SignedInWithAsync(adminEmail, adminPassword);
        var (kateEmail, katePassword) = await Api.CreatePersonAsync(seed.TenantId, MemberRole.Coordinator);
        using var kate = await Api.SignedInWithAsync(kateEmail, katePassword);
        var (samEmail, samPassword) = await Api.CreatePersonAsync(seed.TenantId, MemberRole.Coordinator);
        using var sam = await Api.SignedInWithAsync(samEmail, samPassword);
        var now = DateTimeOffset.UtcNow;
        await using (var context = db.ContextFor(seed.TenantId)) // the seed's own unanswered messages, set aside to start clean
        {
            foreach (var m in await context.StreamItems.Where(i => i.Direction == StreamItemDirection.Inbound && i.Kind == StreamItemKind.Message).ToListAsync())
                m.NoReplyNeeded(now);
            await context.SaveChangesAsync();
        }

        // Kate sends the owners an update; Ann replies to it. Sam sends nothing. The trainer writes in.
        Assert.Equal(HttpStatusCode.Created, (await kate.PostApiAsync($"/api/horses/{seed.HorseId}/updates",
            new { key = Guid.NewGuid(), eventId = seed.EventId, scope = "Owners", body = "She galloped well this morning.", uploadIds = Array.Empty<Guid>(), namedParties = Array.Empty<Guid>() })).StatusCode);
        var trainer = new Party(seed.TenantId, "Tess Trainer");
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var horse = await context.Horses.SingleAsync(h => h.Id == seed.HorseId);
            var e = await context.Events.SingleAsync(x => x.Id == seed.EventId);
            var update = await context.StreamItems.Where(i => i.EventId == seed.EventId && i.Direction == StreamItemDirection.Outbound).OrderByDescending(i => i.RecordedAt).FirstAsync();
            Assert.NotNull(update.SentByPersonId); // who sent it is recorded
            context.Parties.Add(trainer);
            context.HorseContacts.Add(new HorseContact(horse, trainer, ContactRole.Trainer, now.AddDays(-1)));
            context.StreamItems.AddRange(
                update.Reply(horse, e, "Ann Owner", seed.AnnId, "Email", "Lovely! What time is she racing?", DateTimeOffset.UtcNow),
                StreamItem.Inbound(horse, e, "Track work", "Worked 800m in 49, pulled up well.", "Tess Trainer", trainer.Id, "Email", now));
            await context.SaveChangesAsync();
        }

        var hour = await DueNowAsync(seed.TenantId);
        var first = await RunDigestsAsync(seed.TenantId, DateTimeOffset.UtcNow);
        Assert.True(first >= 2, $"{first} sent: " + string.Join(" | ", Api.Emails.Sent.Select(x => x.Email).Where(x => x.Metadata.GetValueOrDefault("purpose") == "digest").Select(x => x.ToAddress + " " + x.Subject)));

        // The team's: to the admins until the business has its own address. Ann's reply, the trainer, and Kate's update, each linked.
        var team = Assert.Single(DigestsTo(adminEmail));
        Assert.Contains("1 waiting for a reply", team.Subject);
        Assert.Contains("Ann Owner on Bel Esprit", team.TextBody);
        Assert.Contains("What time is she racing?", team.TextBody);
        Assert.Contains("Trainer Tess Trainer on Bel Esprit", team.TextBody);
        Assert.Contains("She galloped well", team.TextBody);
        Assert.Contains($"{ApiFactory.PortalBaseUrl.TrimEnd('/')}/events/{seed.EventId}", team.HtmlBody);
        Assert.Equal("team", team.Headers![DigestRunner.Header]);

        // Kate's own: Ann's reply to her update. Sam sent nothing, so has nothing.
        var mine = Assert.Single(DigestsTo(kateEmail));
        Assert.Equal("1 reply waiting for you", mine.Subject);
        Assert.Contains("Ann Owner on Bel Esprit", mine.TextBody);
        Assert.DoesNotContain("Tess Trainer", mine.TextBody);
        Assert.Empty(DigestsTo(samEmail));

        // The same hour again sends nothing more.
        Assert.Equal(0, await RunDigestsAsync(seed.TenantId, DateTimeOffset.UtcNow));

        // Two hours on: Bob replies too. Ann's isn't listed again, though nobody answered her.
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var horse = await context.Horses.SingleAsync(h => h.Id == seed.HorseId);
            var e = await context.Events.SingleAsync(x => x.Id == seed.EventId);
            var update = await context.StreamItems.Where(i => i.EventId == seed.EventId && i.Direction == StreamItemDirection.Outbound && i.SentByPersonId != null).FirstAsync();
            var bob = update.Reply(horse, e, "Bob Owner", seed.BobId, "Email", "Count me in for Saturday.", DateTimeOffset.UtcNow);
            context.StreamItems.Add(bob);
            await context.SaveChangesAsync();
            await ArrivedAtAsync(context, bob.Id, DateTimeOffset.UtcNow.AddHours(1)); // as if an hour from now, after the 9 am email
        }

        Assert.True(await RunDigestsAsync(seed.TenantId, DateTimeOffset.UtcNow.AddHours(2)) >= 2);
        var later = DigestsTo(kateEmail)[^1];
        Assert.Equal("1 reply waiting for you", later.Subject);
        Assert.Contains("Bob Owner", later.TextBody);
        Assert.DoesNotContain("Ann Owner", later.TextBody);
        var teamLater = DigestsTo(adminEmail)[^1];
        Assert.Contains("Bob Owner", teamLater.TextBody);
        Assert.DoesNotContain("What time is she racing?", teamLater.TextBody);
        Assert.Contains("2 messages are waiting for a reply", teamLater.TextBody); // the total still counts Ann

        // Kate turns hers off: four hours on, another reply goes to the team only.
        Assert.Equal(HttpStatusCode.NoContent, (await kate.PutApiAsync("/api/account/digest", new { frequency = "Off" })).StatusCode);
        Assert.Equal("Off", (await kate.GetFromJsonAsync<DigestSettingsView>("/api/account/digest"))!.Frequency);
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var horse = await context.Horses.SingleAsync(h => h.Id == seed.HorseId);
            var e = await context.Events.SingleAsync(x => x.Id == seed.EventId);
            var update = await context.StreamItems.Where(i => i.EventId == seed.EventId && i.Direction == StreamItemDirection.Outbound && i.SentByPersonId != null).FirstAsync();
            var friend = update.Reply(horse, e, "Ann Owner", seed.AnnId, "Email", "Also, can I bring a friend?", DateTimeOffset.UtcNow);
            context.StreamItems.Add(friend);
            await context.SaveChangesAsync();
            await ArrivedAtAsync(context, friend.Id, DateTimeOffset.UtcNow.AddHours(3));
        }

        var kates = DigestsTo(kateEmail).Count;
        await RunDigestsAsync(seed.TenantId, DateTimeOffset.UtcNow.AddHours(4));
        Assert.Equal(kates, DigestsTo(kateEmail).Count);
        Assert.Contains("can I bring a friend?", DigestsTo(adminEmail)[^1].TextBody);
        _ = hour;
    }

    [Fact]
    public async Task Only_an_admin_sets_the_summary_times_and_previews_send_nothing()
    {
        var seed = await SeedAsync();
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var coordinator = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        using var elsewhere = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);

        var settings = (await admin.GetFromJsonAsync<DigestSettingsView>("/api/account/digest"))!;
        Assert.Equal((true, "EveryTime"), (settings.CanChangeHours, settings.Frequency));
        Assert.Equal([7, 9, 11, 13, 15, 17, 19], settings.Hours);
        Assert.False((await coordinator.GetFromJsonAsync<DigestSettingsView>("/api/account/digest"))!.CanChangeHours);
        Assert.Equal(HttpStatusCode.Forbidden, (await coordinator.PutApiAsync("/api/account/digest/hours", new { hours = new[] { 8 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutApiAsync("/api/account/digest/hours", new { hours = new[] { 8, 25 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await coordinator.PutApiAsync("/api/account/digest", new { frequency = "Hourly" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutApiAsync("/api/account/digest/hours", new { hours = new[] { 18, 8, 12 } })).StatusCode);
        Assert.Equal([8, 12, 18], (await coordinator.GetFromJsonAsync<DigestSettingsView>("/api/account/digest"))!.Hours);
        Assert.Equal([7, 9, 11, 13, 15, 17, 19], (await elsewhere.GetFromJsonAsync<DigestSettingsView>("/api/account/digest"))!.Hours); // theirs is their own

        // Previews: the team's for admins only; nothing is sent or recorded.
        var sent = Api.Emails.Sent.Count;
        var preview = await admin.GetAsync("/api/account/digest/preview?team=true");
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("text/html", preview.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.Forbidden, (await coordinator.GetAsync("/api/account/digest/preview?team=true")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await coordinator.GetAsync("/api/account/digest/preview")).StatusCode);
        Assert.Equal(sent, Api.Emails.Sent.Count);
        await using var context = db.ContextFor(seed.TenantId);
        Assert.False(await context.DigestRuns.AnyAsync());
        Assert.Contains(await context.AuditEntries.Where(a => a.Action == "digest.hours").Select(a => a.Summary).ToListAsync(), s => s == "Summary emails now go at 8 am, noon, 6 pm");
    }

    [Fact]
    public void A_summary_is_due_at_the_latest_hour_passed_for_two_hours_and_by_each_persons_choice()
    {
        var hours = DigestSchedule.DefaultHours;
        var nine = Paddockside.Api.Formatting.Words.FromLocal(new DateTime(2026, 12, 2, 9, 0, 0));
        Assert.Equal((nine, 9), DigestRunner.SlotFor(hours, nine.AddMinutes(1)));
        Assert.Equal((nine, 9), DigestRunner.SlotFor(hours, nine.AddMinutes(119)));
        Assert.Null(DigestRunner.SlotFor([9], nine.AddHours(3)));
        Assert.Null(DigestRunner.SlotFor(hours, nine.AddHours(-3))); // 6 am: yesterday's 7 pm is long gone
        Assert.Null(DigestRunner.SlotFor([], nine));
        Assert.True(DigestSchedule.IsTheirs(DigestFrequency.TwiceDaily, 7, hours));
        Assert.True(DigestSchedule.IsTheirs(DigestFrequency.TwiceDaily, 13, hours));
        Assert.False(DigestSchedule.IsTheirs(DigestFrequency.TwiceDaily, 11, hours));
        Assert.True(DigestSchedule.IsTheirs(DigestFrequency.Daily, 7, hours));
        Assert.False(DigestSchedule.IsTheirs(DigestFrequency.Daily, 9, hours));
        Assert.False(DigestSchedule.IsTheirs(DigestFrequency.Off, 7, hours));
    }
}
