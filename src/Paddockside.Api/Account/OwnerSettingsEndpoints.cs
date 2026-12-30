using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Clients;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Account;

/// <summary>
/// How a business starts with its owners (David, 30 Dec 2026, for setting a new client up by hand): portal invitations held
/// until everything is entered, then sent together; and which client holds the business's own share of its horses.
/// Everyone on staff can read it, because the horse pages say what will happen; admins change it.
/// </summary>
public static class OwnerSettingsEndpoints
{
    public sealed record HouseView(Guid ClientId, string Name, string? Email, int Horses);

    /// <param name="Held">New owners aren't sent their portal invitation yet.</param>
    /// <param name="Waiting">Current owners never invited who can be emailed: how many the button would invite.</param>
    /// <param name="WithoutEmail">Current owners never invited who have no working email address.</param>
    public sealed record OwnerSettings(bool Held, int Waiting, int WithoutEmail, HouseView? House, bool CanChange);

    /// <param name="Expected">The number shown when they pressed the button, so nobody is invited they weren't told about.</param>
    public sealed record InviteRequest(int Expected);

    public sealed record Invited(int Count);

    public sealed record HouseRequest(Guid? ClientId);

    public static void MapOwnerSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var owners = app.MapGroup("/api/account/owners").RequireAuthorization(StaffPolicy.Name);
        owners.MapGet("/", Get);
        owners.MapPost("/hold", Hold);
        owners.MapPost("/invite", Invite);
        owners.MapPut("/house", SetHouse);
    }

    private static bool IsAdmin(ClaimsPrincipal user) => user.FindFirstValue(SessionClaims.Role) == nameof(MemberRole.TenantAdmin);

    private static IResult AdminsOnly() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only an admin can change this.");

    private static IResult Problem(string title, int status = StatusCodes.Status400BadRequest) => Results.Problem(statusCode: status, title: title);

    private static async Task<IResult> Get(ClaimsPrincipal user, PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var waiting = await NeverInvitedAsync(db, tenant, cancellationToken);
        HouseView? house = null;
        if (tenant.HousePartyId is { } id)
        {
            var party = await db.Parties.AsNoTracking().SingleAsync(p => p.Id == id, cancellationToken);
            house = new HouseView(id, party.DisplayName, party.PrimaryEmail?.Value, await db.Horses.CountAsync(h => h.Interests.Any(i => i.PartyId == id && i.State == InterestState.Active), cancellationToken));
        }

        var reachable = waiting.Count(w => w.Party.SendableEmails.Count > 0);
        return Results.Ok(new OwnerSettings(!tenant.InviteOwnersOnFirstInterest, reachable, waiting.Count - reachable, house, IsAdmin(user)));
    }

    private static async Task<IResult> Hold(ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, CancellationToken cancellationToken)
    {
        if (!IsAdmin(user)) return AdminsOnly();
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        if (!tenant.InviteOwnersOnFirstInterest) return Results.NoContent();
        tenant.InviteOwnersOnFirstInterest = false;
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(tenant.Id, "owners.invitations-held", "Put owners' portal invitations on hold", "Tenant", tenant.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Everyone waiting is invited, once, and from now on new owners are invited with their first share.</summary>
    private static async Task<IResult> Invite(InviteRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!IsAdmin(user)) return AdminsOnly();
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        if (tenant.InviteOwnersOnFirstInterest) return Problem("Invitations aren't on hold, so there is nobody waiting.", StatusCodes.Status409Conflict);
        var waiting = await NeverInvitedAsync(db, tenant, cancellationToken);
        var reachable = waiting.Where(w => w.Party.SendableEmails.Count > 0).ToList();
        if (reachable.Count != request.Expected)
            return Problem($"The owners have changed since this page opened: {reachable.Count} would be invited now. Check the number, then press it again.", StatusCodes.Status409Conflict);

        var now = clock.GetUtcNow();
        foreach (var (party, horseId) in reachable) db.OwnerInvitations.Add(new OwnerInvitation(tenant.Id, party.Id, horseId, now));
        tenant.InviteOwnersOnFirstInterest = true;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Someone else invited one of them at the same moment (one invitation each, ever): nothing was saved.
            return Problem("Someone else was inviting owners at the same time. Look at the number again, then press it again.", StatusCodes.Status409Conflict);
        }

        await audit.RecordAsync(tenant.Id, "owners.invited", $"Took owners' portal invitations off hold and invited {reachable.Count}", "Tenant", tenant.Id, cancellationToken: cancellationToken);
        return Results.Ok(new Invited(reachable.Count));
    }

    /// <summary>
    /// The client that holds the business's own share. It can change until it holds a share of a horse; after that the shares
    /// would have to move with it, which Paddockside does by hand.
    /// </summary>
    private static async Task<IResult> SetHouse(HouseRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, CancellationToken cancellationToken)
    {
        if (!IsAdmin(user)) return AdminsOnly();
        if (await ClientEndpoints.ClientAsync(db, request.ClientId, cancellationToken) is not { } party) return Problem("Choose one of your clients. If the business isn't there yet, add it in Clients first.");
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        if (tenant.HousePartyId == party.Id) return Results.NoContent();
        if (tenant.HousePartyId is { } current && await HasSharesAsync(db, current, cancellationToken))
            return Problem("The house share is already in use on a horse. Contact Paddockside to move it to someone else.", StatusCodes.Status409Conflict);
        if (await HasSharesAsync(db, party.Id, cancellationToken))
            return Problem($"{party.DisplayName} already has a share of a horse as an owner. Choose a client that is the business itself.", StatusCodes.Status409Conflict);

        tenant.SetHouseParty(party);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(tenant.Id, "house-share.set", $"{party.DisplayName} now holds the house share", "Party", party.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    private static Task<bool> HasSharesAsync(PaddocksideDbContext db, Guid partyId, CancellationToken cancellationToken) =>
        db.Horses.AnyAsync(h => h.Interests.Any(i => i.PartyId == partyId), cancellationToken);

    /// <summary>
    /// Owners now, of a horse still managed, who have never been invited and don't sign in, each with the horse their first
    /// share is in. Never the business itself, and never a share still to confirm.
    /// </summary>
    private static async Task<List<(Party Party, Guid HorseId)>> NeverInvitedAsync(PaddocksideDbContext db, Tenant tenant, CancellationToken cancellationToken)
    {
        var shares = await (from i in db.Set<ManagedInterest>()
                            join p in db.Set<ManagementPeriod>() on i.ManagementPeriodId equals p.Id
                            where i.State == InterestState.Active && p.To == null && i.PartyId != tenant.HousePartyId
                                && !db.OwnerInvitations.Any(o => o.PartyId == i.PartyId)
                            select new { i.PartyId, i.HorseId, i.EffectiveFrom }).ToListAsync(cancellationToken);
        var first = shares.GroupBy(s => s.PartyId).ToDictionary(g => g.Key, g => g.OrderBy(s => s.EffectiveFrom).First().HorseId);
        var ids = first.Keys.ToList();
        var parties = await db.Parties.Where(p => ids.Contains(p.Id) && p.PersonId == null).ToListAsync(cancellationToken);
        return parties.Select(p => (p, first[p.Id])).ToList();
    }
}
