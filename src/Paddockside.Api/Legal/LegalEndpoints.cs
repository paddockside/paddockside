using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Owners;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Legal;

/// <summary>
/// Accepting Paddockside's terms (David, 4 Dec 2026). Off until Legal:Ask is switched on, so nobody agrees to draft terms.
/// Then each member of staff accepts the Terms of Service and Fair Use Policy (and reads the Privacy Policy) once per
/// version; the first admin also accepts them for the business. Each owner accepts the owners' portal terms. An operator
/// on a support session is never asked.
/// </summary>
public static class LegalEndpoints
{
    /// <summary>The current version of the terms. Change it (and the pages' dates) when the terms change: everyone is asked again.</summary>
    public const string Version = "2026-12-30";

    public const string VersionLabel = "Version 1, 30 December 2026";

    /// <summary>Whether people are asked to accept: false until the terms are final.</summary>
    public static bool Ask(IConfiguration configuration) => configuration.GetValue<bool>("Legal:Ask");

    /// <param name="Needed">Asked now: show the terms before anything else.</param>
    /// <param name="ForBusiness">An admin, and the business hasn't accepted: they accept for it too.</param>
    public sealed record LegalStatus(bool Needed, string Version, string VersionLabel, bool ForBusiness, string TenantName);

    public sealed record AcceptRequest(string? Version, bool ForBusiness);

    public static void MapLegalEndpoints(this IEndpointRouteBuilder app)
    {
        var staff = app.MapGroup("/api/legal/staff").RequireAuthorization(StaffPolicy.Name);
        staff.MapGet("/", StaffStatus);
        staff.MapPost("/", StaffAccept);

        var owner = app.MapGroup("/api/legal/owner").RequireAuthorization(ClientPolicy.Name);
        owner.MapGet("/", OwnerStatus);
        owner.MapPost("/", OwnerAccept);
    }

    private static Guid PersonId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static bool OnSupport(ClaimsPrincipal user) => user.HasClaim(c => c.Type == SessionClaims.SupportSession);

    private static bool IsAdmin(ClaimsPrincipal user) => user.FindFirstValue(SessionClaims.Role) == nameof(MemberRole.TenantAdmin);

    private static Task<bool> AcceptedAsync(PaddocksideIdentityDbContext identity, Guid personId, string document, CancellationToken cancellationToken) =>
        identity.LegalAcceptances.AnyAsync(a => a.PersonId == personId && a.Document == document && a.Version == Version, cancellationToken);

    private static async Task<IResult> StaffStatus(ClaimsPrincipal user, PaddocksideDbContext db, PaddocksideIdentityDbContext identity, IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (tenant is null) return Results.Forbid();
        if (!Ask(configuration) || OnSupport(user)) return Results.Ok(new LegalStatus(false, Version, VersionLabel, false, tenant.Name));

        var forBusiness = IsAdmin(user) && tenant.TermsVersion != Version;
        var needed = forBusiness || !await AcceptedAsync(identity, PersonId(user), LegalAcceptance.Staff, cancellationToken);
        return Results.Ok(new LegalStatus(needed, Version, VersionLabel, forBusiness, tenant.Name));
    }

    private static async Task<IResult> StaffAccept(AcceptRequest request, HttpContext http, PaddocksideDbContext db, PaddocksideIdentityDbContext identity,
        AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        var user = http.User;
        if (OnSupport(user)) return Results.Forbid();
        if (request.Version != Version)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The terms have changed since this page opened. Reload it to read the new version.");
        var tenant = await db.Tenants.SingleOrDefaultAsync(cancellationToken);
        if (tenant is null) return Results.Forbid();

        var forBusiness = IsAdmin(user) && tenant.TermsVersion != Version;
        if (forBusiness && !request.ForBusiness)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: $"Tick that you accept them for {tenant.Name}: an admin accepts them for the business.");

        var now = clock.GetUtcNow();
        var personId = PersonId(user);
        var email = user.FindFirstValue(ClaimTypes.Email) ?? user.Identity!.Name!;
        if (!await AcceptedAsync(identity, personId, LegalAcceptance.Staff, cancellationToken))
        {
            identity.LegalAcceptances.Add(Record(http, personId, LegalAcceptance.Staff, tenant.Id, now));
            await identity.SaveChangesAsync(cancellationToken);
            await audit.RecordAsync(tenant.Id, "legal.accepted", $"Accepted the Terms of Service and Fair Use Policy ({VersionLabel})", cancellationToken: cancellationToken);
        }

        if (forBusiness)
        {
            tenant.AcceptTerms(Version, email, now);
            await db.SaveChangesAsync(cancellationToken);
            await audit.RecordAsync(tenant.Id, "legal.accepted-for-business", $"Accepted the Terms of Service and Fair Use Policy for {tenant.Name} ({VersionLabel})",
                cancellationToken: cancellationToken);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> OwnerStatus(ClaimsPrincipal user, PaddocksideDbContext db, PaddocksideIdentityDbContext identity, IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (tenant is null) return Results.Forbid();
        var needed = Ask(configuration) && !await AcceptedAsync(identity, PersonId(user), LegalAcceptance.Owner, cancellationToken);
        return Results.Ok(new LegalStatus(needed, Version, VersionLabel, false, tenant.Name));
    }

    private static async Task<IResult> OwnerAccept(AcceptRequest request, HttpContext http, PaddocksideDbContext db, PaddocksideIdentityDbContext identity,
        AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (request.Version != Version)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The terms have changed since this page opened. Reload it to read the new version.");
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (tenant is null) return Results.Forbid();

        var personId = PersonId(http.User);
        if (!await AcceptedAsync(identity, personId, LegalAcceptance.Owner, cancellationToken))
        {
            identity.LegalAcceptances.Add(Record(http, personId, LegalAcceptance.Owner, tenant.Id, clock.GetUtcNow()));
            await identity.SaveChangesAsync(cancellationToken);
            await audit.RecordAsync(tenant.Id, "legal.owner-accepted", $"Owner accepted the owners' portal terms ({VersionLabel})", "Party",
                Guid.Parse(http.User.FindFirstValue(SessionClaims.Party)!), cancellationToken: cancellationToken);
        }

        return Results.NoContent();
    }

    private static LegalAcceptance Record(HttpContext http, Guid personId, string document, Guid tenantId, DateTimeOffset now)
    {
        var agent = http.Request.Headers.UserAgent.ToString();
        return new LegalAcceptance
        {
            PersonId = personId, Document = document, Version = Version, TenantId = tenantId, AcceptedAt = now,
            IpAddress = AuditLog.IpAddress(http), UserAgent = agent.Length > 300 ? agent[..300] : agent,
        };
    }
}
