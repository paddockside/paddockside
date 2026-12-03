using System.Net.Http.Json;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>The Clients page loads 100 at a time (David, 3 Dec 2026); the pages add up to the whole list, in name order.</summary>
public sealed partial class OwnerSignInTests
{
    private sealed record PagedRow(Guid Id, string Name, string Status, string? Horses, List<string> Lists);

    private sealed record PagedClients(List<PagedRow> Rows, int Total);

    [Fact]
    public async Task The_client_list_comes_a_page_at_a_time_and_the_pages_add_up_to_the_whole_list()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        var everyone = (await staff.GetFromJsonAsync<List<PagedRow>>("/api/clients"))!;

        var first = (await staff.GetFromJsonAsync<PagedClients>("/api/clients/page?skip=0&take=1"))!;
        var second = (await staff.GetFromJsonAsync<PagedClients>("/api/clients/page?skip=1&take=1"))!;
        Assert.Equal(everyone.Count, first.Total);
        Assert.Equal([everyone[0].Id], first.Rows.Select(r => r.Id));
        Assert.Equal([everyone[1].Id], second.Rows.Select(r => r.Id));

        // The same row as the whole list gives: their horse and share, worked out the faster way.
        var ann = (await staff.GetFromJsonAsync<PagedClients>("/api/clients/page?q=ann%20owner"))!.Rows.Single();
        Assert.Equal(everyone.Single(c => c.Id == seed.AnnId).Horses, ann.Horses);
        Assert.StartsWith("Bel Esprit", ann.Horses);
        Assert.Equal("Current owner", ann.Status);

        // Past the end: none, with the total still right.
        var beyond = (await staff.GetFromJsonAsync<PagedClients>($"/api/clients/page?skip={everyone.Count}&take=100"))!;
        Assert.Equal((0, everyone.Count), (beyond.Rows.Count, beyond.Total));
    }
}
