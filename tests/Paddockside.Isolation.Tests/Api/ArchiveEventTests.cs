using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Events;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Finished events put themselves away after a week with nothing new, and anyone who can post can archive one once its day has
/// passed (David, 2 Jan 2027). Shares the sign-in tests' seed: Bel Esprit, with a Caulfield race in five days.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record ListedEvent(Guid Id, string Type, string KeyDate, string Status, bool Standing, bool Over, bool Dated);

    private async Task<Guid> PastEventAsync(Guid tenantId, Guid horseId, string type, string title, int daysAgo)
    {
        await using var context = db.ContextFor(tenantId);
        var horse = await context.Horses.SingleAsync(h => h.Id == horseId);
        var e = new Paddockside.Domain.Event(horse, type, title, DateTimeOffset.UtcNow.AddDays(-daysAgo));
        e.Open(DateTimeOffset.UtcNow.AddDays(-daysAgo - 10));
        context.Add(e);
        await context.SaveChangesAsync();
        return e.Id;
    }

    [Fact]
    public async Task A_finished_event_archives_itself_after_a_week_and_posting_on_it_brings_it_back()
    {
        var seed = await SeedAsync();
        var old = await PastEventAsync(seed.TenantId, seed.HorseId, "RaceStart", "Randwick, long gone", 9);
        var recent = await PastEventAsync(seed.TenantId, seed.HorseId, "General", "Lunch on Tuesday", 3);
        var busy = await PastEventAsync(seed.TenantId, seed.HorseId, "General", "Old lunch, still talked about", 20);
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        object Note(string body) => new { audience = "InternalNote", scope = "Internal", step = (string?)null, channel = "Preferred", namedParties = (Guid[]?)null, body };
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/events/{busy}/items", Note("They want another."))).StatusCode);

        async Task<IReadOnlyList<Guid>> ArchiveAsync()
        {
            await using var context = db.ContextFor(seed.TenantId);
            return (await EventArchiver.ArchiveAsync(context, DateTimeOffset.UtcNow, CancellationToken.None)).Select(e => e.Id).ToList();
        }

        Assert.Equal([old], await ArchiveAsync());
        var page = (await staff.GetFromJsonAsync<ClosedPage>($"/api/events/{old}"))!;
        Assert.Equal("Closed", page.Event.Status);
        Assert.StartsWith("Archived ", page.Closed);

        var listed = (await staff.GetFromJsonAsync<List<ListedEvent>>($"/api/horses/{seed.HorseId}/events"))!;
        Assert.True(listed.Single(e => e.Id == recent) is { Over: true, Dated: true, Status: "Open", Type: "Other event" });
        Assert.False(listed.Single(e => e.Id == seed.EventId).Over);

        // Posting reopens it, and it isn't put away again the same night.
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/events/{old}/items", Note("Prize money came through."))).StatusCode);
        Assert.Equal("Open", (await staff.GetFromJsonAsync<ClosedPage>($"/api/events/{old}"))!.Event.Status);
        Assert.Empty(await ArchiveAsync());
    }

    [Fact]
    public async Task Anyone_who_can_post_archives_a_finished_event_without_a_reason_but_not_one_still_to_come()
    {
        var seed = await SeedAsync();
        var race = await PastEventAsync(seed.TenantId, seed.HorseId, "RaceStart", "Randwick, two days ago", 2);
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        using var coordinator = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostApiAsync($"/api/events/{race}/close", new { reason = (string?)null })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await coordinator.PostApiAsync($"/api/events/{seed.EventId}/close", new { reason = "Scratched" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await coordinator.PostApiAsync($"/api/events/{race}/close", new { reason = (string?)null })).StatusCode);
        Assert.Equal("Closed", (await coordinator.GetFromJsonAsync<ClosedPage>($"/api/events/{race}"))!.Event.Status);
        await using var check = db.ContextFor(seed.TenantId);
        Assert.Contains(check.AuditEntries, e => e.Action == "event.archived" && e.EntityId == race);
    }
}
