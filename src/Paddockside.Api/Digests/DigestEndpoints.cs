using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Account;
using Paddockside.Api.Audit;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Digests;

/// <summary>
/// The summary emails' settings on the Account page (David, 2 Dec 2026): how often each person gets their own, and (admins)
/// the hours they go at. A preview shows what an email would hold now, without sending it or moving anything on.
/// </summary>
public static class DigestEndpoints
{
    public sealed record FrequencyOption(string Code, string Label);

    /// <param name="TeamTo">Where the team's email goes, in words.</param>
    public sealed record DigestSettings(string Frequency, IReadOnlyList<FrequencyOption> Options, IReadOnlyList<int> Hours, bool CanChangeHours, string TeamTo,
        string? LastTeam);

    public sealed record FrequencyRequest(string Frequency);

    public sealed record HoursRequest(IReadOnlyList<int>? Hours);

    public static void MapDigestEndpoints(this IEndpointRouteBuilder app)
    {
        var digest = app.MapGroup("/api/account/digest").RequireAuthorization(StaffPolicy.Name);
        digest.MapGet("/", Get);
        digest.MapPut("/", SetFrequency);
        digest.MapPut("/hours", SetHours);
        digest.MapGet("/preview", Preview);
    }

    private static bool IsAdmin(ClaimsPrincipal user) => user.FindFirstValue(SessionClaims.Role) == nameof(MemberRole.TenantAdmin);

    private static async Task<IResult> Get(ClaimsPrincipal user, PaddocksideDbContext db, PaddocksideIdentityDbContext identity, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var person = StaffNames.PersonOf(user);
        var frequency = person is { } p
            ? await db.DigestPreferences.AsNoTracking().Where(x => x.PersonId == p).Select(x => (DigestFrequency?)x.Frequency).SingleOrDefaultAsync(cancellationToken) ?? DigestFrequency.EveryTime
            : DigestFrequency.Off;
        var teamTo = tenant.SendsAsSender && tenant.SenderAddress is { } own ? own : "the business's admins, until it has its own address";
        var last = await db.DigestRuns.AsNoTracking().Where(r => r.PersonId == DigestRun.Team && r.SentAt != null && r.Items > 0)
            .MaxAsync(r => (DateTimeOffset?)r.SentAt, cancellationToken);
        return Results.Ok(new DigestSettings(frequency.ToString(),
            Enum.GetValues<DigestFrequency>().Select(f => new FrequencyOption(f.ToString(), DigestSchedule.Label(f))).ToList(),
            tenant.DigestTimes, IsAdmin(user), teamTo, last is { } at ? Words.Recently(at, clock.GetUtcNow()) : null));
    }

    private static async Task<IResult> SetFrequency(FrequencyRequest request, ClaimsPrincipal user, PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        if (StaffNames.PersonOf(user) is not { } person) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "A support session has no summary email of its own.");
        if (!Enum.TryParse<DigestFrequency>(request.Frequency, out var frequency) || !Enum.IsDefined(frequency))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Choose how often.");
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var existing = await db.DigestPreferences.SingleOrDefaultAsync(x => x.PersonId == person, cancellationToken);
        if (existing is null) db.DigestPreferences.Add(new DigestPreference(tenant.Id, person, frequency));
        else existing.Frequency = frequency;
        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> SetHours(HoursRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, CancellationToken cancellationToken)
    {
        if (!IsAdmin(user)) return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only an admin can change when the summary emails go.");
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        try
        {
            tenant.SetDigestHours(request.Hours ?? []);
        }
        catch (DomainException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        var hours = tenant.DigestTimes;
        await audit.RecordAsync(tenant.Id, "digest.hours",
            hours.Count == 0 ? "Turned the summary emails off" : $"Summary emails now go at {string.Join(", ", hours.Select(HourLabel))}", "Tenant", tenant.Id,
            cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    public static string HourLabel(int hour) => hour switch { 0 => "midnight", 12 => "noon", < 12 => $"{hour} am", _ => $"{hour - 12} pm" };

    /// <summary>What the team's email (admins), or the person's own, would hold if it went now. Nothing is sent or recorded.</summary>
    private static async Task<IResult> Preview(bool? team, ClaimsPrincipal user, PaddocksideDbContext db, PaddocksideIdentityDbContext identity, OwnerEmailRenderer renderer,
        IOptions<EmailOptions> options, IDigestWriter writer, TimeProvider clock, CancellationToken cancellationToken)
    {
        var forTeam = team == true;
        if (forTeam && !IsAdmin(user)) return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only an admin can preview the team's email.");
        Guid? person = forTeam ? null : StaffNames.PersonOf(user);
        if (!forTeam && person is null) return Results.NotFound();

        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var whose = person ?? DigestRun.Team;
        var last = await db.DigestRuns.AsNoTracking().Where(r => r.PersonId == whose).MaxAsync(r => (DateTimeOffset?)r.To, cancellationToken);
        var from = last is { } end && now - end < DigestRunner.Longest ? end : now - TimeSpan.FromHours(2);
        var tenantId = tenant.Id;
        var byEmail = (await (from m in identity.Memberships.AsNoTracking()
                              join p in identity.Users.AsNoTracking() on m.PersonId equals p.Id
                              where m.TenantId == tenantId && p.Email != null
                              select new { m.PersonId, p.Email }).ToListAsync(cancellationToken))
            .GroupBy(x => x.Email!.Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().PersonId);
        var found = await DigestBuilder.FindAsync(db, from, now, byEmail, cancellationToken);
        var email = DigestRunner.Compose(tenant, found, from, now, person, options.Value.PortalBaseUrl);
        if (email is not null)
        {
            // As it would go, AI summaries included (kept, so the real email reuses them).
            var (worded, intro, ai) = await DigestWording.ApplyAsync(db, writer, tenant, found, DigestRunner.Shows(person), person is null, now, cancellationToken);
            email = DigestRunner.Compose(tenant, worded, from, now, person, options.Value.PortalBaseUrl, intro, ai);
        }

        if (email is null)
            return Results.Content($"<!DOCTYPE html><html lang=\"en-AU\"><meta charset=\"utf-8\"><title>Nothing new</title><body style=\"font-family:sans-serif;padding:24px\">" +
                                   $"<p>Nothing new since {System.Net.WebUtility.HtmlEncode(Words.Recently(from, now).ToLowerInvariant())}, so no email would go now.</p></body></html>", "text/html");
        return Results.Content(renderer.RenderDigest(EmailBrand.Of(tenant), email).Html, "text/html");
    }
}
