using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Search by name (David, 3 Dec 2026): every word must match, in any order; clients by name or email address, with the
/// latest to and fro; then horses, events, social events and lists. Only the business's own.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record FoundActivity(bool In, string Title, string Detail, string When, string Path);

    private sealed record FoundClient(Guid Id, string Name, string Detail, List<FoundActivity> Latest);

    private sealed record FoundHit(string Kind, Guid Id, string Title, string Detail, string Path);

    private sealed record Found(string Query, List<FoundClient> Clients, List<FoundHit> Others);

    [Fact]
    public async Task Search_finds_a_client_by_any_of_their_words_or_email_with_the_latest_to_and_fro_and_the_rest_by_name()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var horse = await context.Horses.SingleAsync(h => h.Id == seed.HorseId);
            var e = await context.Events.SingleAsync(x => x.Id == seed.EventId);
            var annParty = await context.Parties.SingleAsync(p => p.Id == seed.AnnId);
            context.StreamItems.Add(StreamItem.FromOwner(horse, e, annParty, "Is she still racing on Saturday?", DateTimeOffset.UtcNow));
            context.ClientLists.Add(new ClientList(seed.TenantId, "Bel Esprit syndicate", DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        async Task<Found> SearchAsync(HttpClient who, string q) => (await who.GetFromJsonAsync<Found>($"/api/search?q={Uri.EscapeDataString(q)}"))!;

        // "owner ann" finds Ann Owner, words in any order, with what she wrote and the update she was sent.
        var found = await SearchAsync(staff, "owner ann");
        var ann = found.Clients[0];
        Assert.Equal((seed.AnnId, "Ann Owner"), (ann.Id, ann.Name));
        Assert.StartsWith("Owns Bel Esprit · last wrote today", ann.Detail);
        Assert.Contains(ann.Latest, a => a.In && a.Detail.Contains("still racing on Saturday") && a.Path == $"events/{seed.EventId}");
        Assert.Contains(ann.Latest, a => !a.In && a.Title == "Update on Bel Esprit");
        Assert.DoesNotContain(found.Clients, c => c.Name == "Bob Owner");

        // By email address; and the horse, its event and the list by name.
        Assert.Equal(seed.AnnId, (await SearchAsync(staff, seed.AnnEmail[..8])).Clients.Single().Id);
        var esprit = await SearchAsync(staff, "esprit");
        Assert.Contains(esprit.Others, h => h is { Kind: "Horse", Title: "Bel Esprit" } && h.Path == $"horses/{seed.HorseId}");
        Assert.Contains(esprit.Others, h => h.Kind == "List" && h.Title == "Bel Esprit syndicate" && h.Detail == "Client list · 0 people");
        Assert.Contains((await SearchAsync(staff, "caulfield")).Others, h => h.Kind == "Event" && h.Path == $"events/{seed.EventId}");

        // One letter is too little; another business sees none of it.
        var tiny = await SearchAsync(staff, "a");
        Assert.Empty(tiny.Clients);
        Assert.Empty(tiny.Others);
        using var elsewhere = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);
        var theirs = await SearchAsync(elsewhere, "owner ann");
        Assert.DoesNotContain(theirs.Clients, c => c.Id == seed.AnnId);
        Assert.DoesNotContain((await SearchAsync(elsewhere, "esprit")).Others, h => h.Id == seed.HorseId);
    }
}
