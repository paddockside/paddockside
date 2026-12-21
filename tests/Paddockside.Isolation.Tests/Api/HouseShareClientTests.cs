using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The house share is held by one of the business's own clients (Laurel Oak's racing@, David 21 Dec 2026): it gets a copy
/// of everything the owners get and is a client like any other, but is never sent a portal invitation, and isn't added
/// as an ordinary owner beside its house share.
/// </summary>
public sealed partial class OwnerSignInTests
{
    [Fact]
    public async Task The_client_holding_the_house_share_gets_a_copy_of_owner_updates_but_no_invitation()
    {
        var seed = await SeedAsync();
        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);
        var racing = $"racing-{Guid.NewGuid():N}@laureloak.test";
        var houseId = (await (await manager.PostApiAsync("/api/clients", new { name = "Laurel Oak Racing", email = racing, howWeKnowThem = "Ourselves" }))
            .Content.ReadFromJsonAsync<ClientCreated>())!.Id;
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var tenant = await context.Tenants.SingleAsync();
            var horse = await context.Horses.Include(h => h.ManagementPeriods).Include(h => h.Interests).SingleAsync(h => h.Id == seed.HorseId);
            var house = await context.Parties.SingleAsync(p => p.Id == houseId);
            tenant.SetHouseParty(house); // a client, not a separate business entry
            var bob = await context.Parties.SingleAsync(p => p.Id == seed.BobId);
            var bobs = horse.Interests.Single(i => i.PartyId == seed.BobId && i.IsActive);
            horse.TransferInterest(bobs.Id, DateTimeOffset.UtcNow.AddDays(-1), [(bob, 400), (house, 100)]);
            await context.SaveChangesAsync();
        }

        // An owner update reaches the house share's holder too.
        var update = await PostUpdateAsync(manager, seed, $"Galloped well {Guid.NewGuid():N}");
        await DispatchAsync();
        Assert.Contains(Api.Emails.Sent, e => e.Email.TextBody.Contains(update) && e.Email.ToAddress == racing);

        // It's on the Clients page, and was never sent a portal invitation.
        Assert.Contains("Laurel Oak Racing", await manager.GetStringAsync("/api/clients"));
        await using (var check = db.ContextFor(seed.TenantId))
            Assert.False(await check.OwnerInvitations.AnyAsync(i => i.PartyId == houseId));

        // It holds the house share, so it isn't added again as an ordinary owner.
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostApiAsync($"/api/horses/{seed.HorseId}/owners", new { clientId = houseId, percent = 1m })).StatusCode);
    }
}
