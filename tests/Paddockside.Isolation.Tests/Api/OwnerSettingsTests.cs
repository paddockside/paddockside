using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Setting a new business up by hand (David, 30 Dec 2026): owners' portal invitations wait until an admin sends them together,
/// a business says which client holds its house share, and no business is ever told about another by name.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record HouseRow(Guid ClientId, string Name, string? Email, int Horses);

    private sealed record OwnerSettingsRow(bool Held, int Waiting, int WithoutEmail, HouseRow? House, bool CanChange);

    private sealed record HeldOwners(bool InvitesHeld);

    private static async Task<Guid> NewClientAsync(HttpClient staff, string name, string? email, string? mobile = null)
    {
        var made = await staff.PostApiAsync("/api/clients", new { name, email, mobile, howWeKnowThem = "Test" });
        Assert.True(made.IsSuccessStatusCode, await made.Content.ReadAsStringAsync());
        return (await made.Content.ReadFromJsonAsync<ClientCreated>())!.Id;
    }

    private static async Task<string> TitleAsync(HttpResponseMessage response) => await response.Content.ReadAsStringAsync();

    [Fact]
    public async Task Held_invitations_wait_and_then_go_together_once_each()
    {
        var seed = await SeedAsync(); // Ann and Bob are invited as usual
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);
        await DispatchAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostApiAsync("/api/account/owners/hold", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostApiAsync("/api/account/owners/hold", new { })).StatusCode);

        var horse = (await (await manager.PostApiAsync("/api/horses", new { name = $"Held {Guid.NewGuid():N}", nameKind = "Registered", managedFrom = DateTimeOffset.UtcNow.AddDays(-2).ToString("yyyy-MM-dd") }))
            .Content.ReadFromJsonAsync<ClientCreated>())!.Id;
        var (cal, dee) = ($"cal-{Guid.NewGuid():N}@owners.test", $"dee-{Guid.NewGuid():N}@owners.test");
        foreach (var (client, percent) in new[] { (await NewClientAsync(manager, "Cal New", cal), 10m), (await NewClientAsync(manager, "Dee New", dee), 20m), (await NewClientAsync(manager, "Mo Mobile", null, "0400 123 456"), 5m) })
            Assert.Equal(HttpStatusCode.Created, (await manager.PostApiAsync($"/api/horses/{horse}/owners", new { clientId = client, percent })).StatusCode);
        Assert.True((await manager.GetFromJsonAsync<HeldOwners>($"/api/horses/{horse}/owners"))!.InvitesHeld);

        var sent = Api.Emails.Sent.Count;
        await DispatchAsync();
        Assert.DoesNotContain(Api.Emails.Sent.Skip(sent), e => e.Email.ToAddress == cal || e.Email.ToAddress == dee);

        // Only the two who can be emailed count; Ann and Bob were invited before. A stale number is refused and sends nothing.
        var settings = (await admin.GetFromJsonAsync<OwnerSettingsRow>("/api/account/owners"))!;
        Assert.Equal((true, 2, 1, true), (settings.Held, settings.Waiting, settings.WithoutEmail, settings.CanChange));
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostApiAsync("/api/account/owners/invite", new { expected = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostApiAsync("/api/account/owners/invite", new { expected = 1 })).StatusCode);
        Assert.True((await admin.GetFromJsonAsync<OwnerSettingsRow>("/api/account/owners"))!.Held);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostApiAsync("/api/account/owners/invite", new { expected = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostApiAsync("/api/account/owners/invite", new { expected = 2 })).StatusCode); // pressed twice
        await DispatchAsync();
        await DispatchAsync();
        Assert.Single(Api.Emails.Sent.Skip(sent), e => e.Email.ToAddress == cal);
        Assert.Single(Api.Emails.Sent.Skip(sent), e => e.Email.ToAddress == dee);

        // Off hold: the next new owner is invited with their first share, as before.
        var eve = $"eve-{Guid.NewGuid():N}@owners.test";
        await manager.PostApiAsync($"/api/horses/{horse}/owners", new { clientId = await NewClientAsync(manager, "Eve Later", eve), percent = 1m });
        await DispatchAsync();
        Assert.Single(Api.Emails.Sent, e => e.Email.ToAddress == eve);
    }

    [Fact]
    public async Task A_new_business_sets_its_house_share_and_gives_it_part_of_new_and_existing_horses()
    {
        var seed = await SeedAsync();
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);
        var from = DateTimeOffset.UtcNow.AddDays(-2).ToString("yyyy-MM-dd");
        async Task<HttpResponseMessage> AddHorseAsync(decimal? houseShare) =>
            await manager.PostApiAsync("/api/horses", new { name = $"House {Guid.NewGuid():N}", nameKind = "Registered", managedFrom = from, houseShare });
        var earlier = (await (await AddHorseAsync(null)).Content.ReadFromJsonAsync<ClientCreated>())!.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await AddHorseAsync(10m)).StatusCode);

        var first = await NewClientAsync(manager, "Wrong One", $"wrong-{Guid.NewGuid():N}@house.test");
        var houseEmail = $"house-{Guid.NewGuid():N}@house.test";
        var house = await NewClientAsync(manager, "The Business", houseEmail);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PutApiAsync("/api/account/owners/house", new { clientId = house })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutApiAsync("/api/account/owners/house", new { clientId = seed.AnnId })).StatusCode); // an owner already
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutApiAsync("/api/account/owners/house", new { clientId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutApiAsync("/api/account/owners/house", new { clientId = first })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutApiAsync("/api/account/owners/house", new { clientId = house })).StatusCode); // changed before it's used

        Assert.Equal(HttpStatusCode.Created, (await AddHorseAsync(10m)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await manager.PostApiAsync($"/api/horses/{earlier}/owners", new { clientId = house, percent = 25m })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostApiAsync($"/api/horses/{earlier}/owners", new { clientId = house, percent = 5m })).StatusCode); // it's there now
        var row = Assert.Single((await manager.GetFromJsonAsync<OwnerList>($"/api/horses/{earlier}/owners"))!.Owners);
        Assert.Equal(("The Business", "25%", true), (row.Name, row.Percent, row.IsHouse));

        Assert.Equal(new HouseRow(house, "The Business", houseEmail, 2), (await admin.GetFromJsonAsync<OwnerSettingsRow>("/api/account/owners"))!.House);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutApiAsync("/api/account/owners/house", new { clientId = first })).StatusCode); // in use

        // It is the business, so it is never invited, even by hand.
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostApiAsync($"/api/clients/{house}/invitation", new { })).StatusCode);
        await using var check = db.ContextFor(seed.TenantId);
        Assert.False(await check.OwnerInvitations.AnyAsync(i => i.PartyId == house));
        Assert.Equal(2, await check.HoldingEntities.CountAsync(h => h.Type == HoldingEntityType.HouseShare));
    }

    [Fact]
    public async Task Owner_settings_never_reach_another_business()
    {
        var (mine, theirs) = (await SeedAsync(invite: false), await SeedAsync(invite: false));
        using var admin = await Api.SignedInAsync(mine.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutApiAsync("/api/account/owners/house", new { clientId = theirs.AnnId })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostApiAsync("/api/account/owners/invite", new { expected = 2 })).StatusCode);
        await using var check = db.ContextFor(theirs.TenantId);
        Assert.False(await check.OwnerInvitations.AnyAsync());
        Assert.False((await check.Tenants.SingleAsync()).InviteOwnersOnFirstInterest);
    }

    [Fact]
    public async Task A_refused_date_never_names_another_business()
    {
        var seed = await SeedAsync();
        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);
        var noDate = await TitleAsync(await manager.PostApiAsync("/api/horses", new { name = $"Dated {Guid.NewGuid():N}", nameKind = "Registered", managedFrom = "" }));
        var client = await NewClientAsync(manager, "Early Bird", $"early-{Guid.NewGuid():N}@owners.test");
        var tooEarly = await TitleAsync(await manager.PostApiAsync($"/api/horses/{seed.HorseId}/owners", new { clientId = client, percent = 1m, since = "2001-01-01" }));
        Assert.Contains("Give the date you took the horse on", noDate);
        Assert.Contains("a share can't start before that", tooEarly);
        Assert.DoesNotContain("Laurel Oak", noDate + tooEarly);
    }

    [Fact]
    public async Task A_business_set_up_by_hand_can_start_with_invitations_on_hold()
    {
        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
            foreach (var hold in new[] { true, false })
            {
                var made = await ops.PostApiAsync("/api/ops/tenants", new { name = "Set Up By Hand", slug = $"h{Guid.NewGuid():N}"[..20], adminEmail = $"a-{Guid.NewGuid():N}@byhand.test", holdInvitations = hold });
                var id = (await made.Content.ReadFromJsonAsync<ClientCreated>())!.Id;
                await using var check = db.ContextFor(id);
                Assert.Equal(!hold, (await check.Tenants.SingleAsync()).InviteOwnersOnFirstInterest);
            }
    }
}
