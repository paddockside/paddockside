using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// A list holds only people the business can write to (David, 21 Dec 2026): someone unsubscribed or with no email address
/// isn't put back on a list by "Undo the last change" or by adding them. Removing a bounced address takes a client off
/// every list, shown as archived on their page; adding an address puts them back. "No active email" lists them all, with
/// the notes staff keep while chasing a new address.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record ArchivedLine(Guid Id, string Name, string Why, string When);

    private sealed record ClientWithLists(Guid Id, List<ListOn> Lists, List<ArchivedLine>? Archived);

    private sealed record ListOn(Guid Id, string Name);

    private sealed record NoEmailRow(Guid Id, string Name, string? Email, string? Notes);

    private sealed record NoEmailPage(List<NoEmailRow> Rows, int Total);

    [Fact]
    public async Task Undo_and_adding_never_put_an_unsubscribed_client_back_on_a_list()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var rob = (await (await staff.PostApiAsync("/api/clients", new { name = "Rob Prospect", email = $"rob-{Guid.NewGuid():N}@prospects.test", howWeKnowThem = "Asked about shares" }))
            .Content.ReadFromJsonAsync<ClientCreated>())!.Id;
        var list = (await (await staff.PostApiAsync("/api/client-lists", new { name = "Yearling buyers" })).Content.ReadFromJsonAsync<ListCreated>())!.Id;
        await staff.PostApiAsync($"/api/client-lists/{list}/add", new { clientIds = new[] { seed.AnnId, rob } });
        await staff.PostApiAsync($"/api/client-lists/{list}/remove", new { clientIds = new[] { seed.AnnId } }); // the copy kept holds Ann and Rob

        await using (var context = db.ContextFor(seed.TenantId))
        {
            (await context.Parties.SingleAsync(p => p.Id == rob)).Unsubscribe(DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        await staff.PostApiAsync($"/api/client-lists/{list}/undo", new { });
        await using (var context = db.ContextFor(seed.TenantId))
            Assert.Equal([seed.AnnId], (await context.ClientLists.SingleAsync(l => l.Id == list)).Members.Select(m => m.PartyId));

        var added = await (await staff.PostApiAsync($"/api/client-lists/{list}/add", new { clientIds = new[] { rob } })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, added.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Removing_a_bounced_email_archives_every_list_until_an_address_is_added_again()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var bad = $"tom-{Guid.NewGuid():N}@bounces.test";
        var tom = (await (await staff.PostApiAsync("/api/clients", new { name = "Tom Bounce", email = bad, howWeKnowThem = "Easter sale" }))
            .Content.ReadFromJsonAsync<ClientCreated>())!.Id;
        async Task<Guid> List(string name)
        {
            var id = (await (await staff.PostApiAsync("/api/client-lists", new { name })).Content.ReadFromJsonAsync<ListCreated>())!.Id;
            await staff.PostApiAsync($"/api/client-lists/{id}/add", new { clientIds = new[] { tom, seed.AnnId } });
            return id;
        }

        var drinks = await List("Christmas drinks");
        var buyers = await List("Yearling buyers");

        // Staff take the bad address out, note it, and save: he comes off both lists, which show on his page as archived.
        const string notes = "Email bounced. Rang him 3/12/26, getting a new email.";
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PutApiAsync($"/api/clients/{tom}", new { name = "Tom Bounce", email = (string?)null, mobile = (string?)null,
            howWeKnowThem = "Easter sale", details = new { notes } })).StatusCode);
        var page = (await staff.GetFromJsonAsync<ClientWithLists>($"/api/clients/{tom}"))!;
        Assert.Empty(page.Lists);
        Assert.Equal([("Christmas drinks", "No email address"), ("Yearling buyers", "No email address")],
            page.Archived!.Select(a => (a.Name, a.Why)).Order());
        var gone = Assert.Single(await staff.GetFromJsonAsync<List<UnsubscribedLine>>($"/api/client-lists/{drinks}/unsubscribed") ?? []);
        Assert.Equal((tom, false), (gone.PartyId, gone.OnList));

        // "No active email" lists him with his notes; adding him to a list meanwhile does nothing.
        var chasing = (await staff.GetFromJsonAsync<NoEmailPage>($"/api/clients/page?status={Uri.EscapeDataString("No active email")}"))!;
        Assert.Equal(notes, chasing.Rows.Single(r => r.Id == tom).Notes);
        Assert.DoesNotContain(chasing.Rows, r => r.Id == seed.AnnId);
        Assert.Equal(0, (await (await staff.PostApiAsync($"/api/client-lists/{buyers}/add", new { clientIds = new[] { tom } })).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("count").GetInt32());

        // A new address puts him back on both; the lists keep that he came off.
        await staff.PutApiAsync($"/api/clients/{tom}", new { name = "Tom Bounce", email = $"tom-{Guid.NewGuid():N}@works.test", mobile = (string?)null, howWeKnowThem = "Easter sale" });
        page = (await staff.GetFromJsonAsync<ClientWithLists>($"/api/clients/{tom}"))!;
        Assert.Equal(["Christmas drinks", "Yearling buyers"], page.Lists.Select(l => l.Name).Order());
        Assert.Empty(page.Archived!);
        gone = Assert.Single(await staff.GetFromJsonAsync<List<UnsubscribedLine>>($"/api/client-lists/{buyers}/unsubscribed") ?? []);
        Assert.Equal((true, true, "No email address"), (gone.OnList, gone.BackOn, gone.Why));
    }
}
