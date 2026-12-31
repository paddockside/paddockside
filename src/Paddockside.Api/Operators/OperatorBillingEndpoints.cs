using System.Net.Mail;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Billing;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Operators;

/// <summary>
/// An operator moving a business on from its free trial (David, 30 Dec 2026): choosing its plan and emailing the button for
/// its card, moving the trial's end, or invoicing it directly instead.
/// </summary>
public static class OperatorBillingEndpoints
{
    /// <param name="Email">Who to suggest sending it to: their own admin, not one of Paddockside's people.</param>
    /// <param name="FitsPlan">The smallest plan that holds their horses.</param>
    public sealed record CardOptions(string? Email, string FitsPlan, int Horses, string Plan, string Billing, string? TrialEnds, string? Asked);

    public sealed record CardRequest(string? Plan, string? Billing, string? Email);

    public sealed record CardAsked(bool Sent, string? Problem, string? Link);

    /// <param name="EndsOn">The trial's last day.</param>
    /// <param name="Direct">No trial: Paddockside invoices them itself.</param>
    public sealed record TrialRequest(DateOnly? EndsOn, bool Direct = false);

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    public static void MapOperatorBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var ops = app.MapGroup("/api/ops/tenants/{id:guid}").RequireAuthorization(OperatorPolicy.Name);
        ops.MapGet("/card", Options);
        ops.MapPost("/card", AskForCard);
        ops.MapPut("/trial", SetTrial);
    }

    private static IResult Problem(int status, string title) => Results.Problem(statusCode: status, title: title);

    private static (Guid?, string) Actor(ClaimsPrincipal user) => (Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!), $"Paddockside: {user.FindFirstValue(ClaimTypes.Email)}");

    private static async Task<IResult> Options(Guid id, TenantScopedDb tenants, PaddocksideIdentityDbContext identity, UsageReader reader, TimeProvider clock, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(id);
        if (await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { } tenant) return Results.NotFound();
        var address = tenant.CardAskedTo
            ?? await (from m in identity.Memberships
                      join p in identity.Users on m.PersonId equals p.Id
                      where m.TenantId == id && m.Role == MemberRole.TenantAdmin && m.Status == MembershipStatus.Active && !p.IsOperator
                      orderby p.Email
                      select p.Email).FirstOrDefaultAsync(cancellationToken)
            ?? await identity.SalesLeads.Where(l => l.TenantId == id).Select(l => l.Email).FirstOrDefaultAsync(cancellationToken);
        var horses = await Upgrades.HorsesAsync(reader, id, clock.GetUtcNow(), cancellationToken);
        var fits = Plans.For(horses);
        return Results.Ok(new CardOptions(address, fits.ToString(), horses, (fits > tenant.Plan ? fits : tenant.Plan).ToString(), tenant.Billing.ToString(),
            tenant.TrialEndsAt is { } end && end > clock.GetUtcNow() ? BillingEndpoints.Day(end) : null,
            tenant.CardAskedAt is { } asked ? $"{BillingEndpoints.Day(asked)} to {tenant.CardAskedTo}" : null));
    }

    private static async Task<IResult> AskForCard(Guid id, CardRequest request, ClaimsPrincipal user, TenantScopedDb tenants, Upgrades upgrades, AuditLog audit, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<PlanSize>(request.Plan, out var plan) || !Enum.IsDefined(plan) || !Enum.TryParse<BillingCycle>(request.Billing, out var billing) || !Enum.IsDefined(billing))
            return Problem(StatusCodes.Status400BadRequest, "Choose a plan and how they pay.");
        var address = request.Email?.Trim() ?? "";
        if (!MailAddress.TryCreate(address, out _) || address.Length > 320) return Problem(StatusCodes.Status400BadRequest, "Type the email address to send it to.");
        await using (var db = tenants.For(id))
            if (!await db.Tenants.AnyAsync(t => t.ClosedAt == null, cancellationToken)) return Results.NotFound();

        var asked = await upgrades.AskAsync(id, plan, billing, address, cancellationToken);
        if (asked.Link is null) return Problem(StatusCodes.Status409Conflict, asked.Problem!);
        await audit.RecordAsync(id, "billing.card-asked", $"Paddockside chose {Plans.Of(plan).Name}, {billing.ToString().ToLowerInvariant()}, and {(asked.Sent ? "emailed" : "tried to email")} {address} a link to add a card",
            "Tenant", id, actor: Actor(user), kind: AuditActorKind.Operator, cancellationToken: cancellationToken);
        return Results.Ok(new CardAsked(asked.Sent, asked.Problem, asked.Link));
    }

    private static async Task<IResult> SetTrial(Guid id, TrialRequest request, ClaimsPrincipal user, TenantScopedDb tenants, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(id);
        if (await db.Tenants.SingleOrDefaultAsync(cancellationToken) is not { IsClosed: false } tenant) return Results.NotFound();
        string what;
        try
        {
            if (request.Direct)
            {
                tenant.BillDirectly();
                what = "Paddockside set the business to be invoiced directly, with no trial";
            }
            else
            {
                if (request.EndsOn is not { } last) return Problem(StatusCodes.Status400BadRequest, "Choose the trial's last day.");
                var next = last.AddDays(1).ToDateTime(TimeOnly.MinValue);
                var end = new DateTimeOffset(next, Sydney.GetUtcOffset(next)).AddSeconds(-1); // the end of that day in Sydney
                var now = clock.GetUtcNow();
                if (end <= now) return Problem(StatusCodes.Status400BadRequest, "Choose today or a later day.");
                if (end > now.AddYears(1)) return Problem(StatusCodes.Status400BadRequest, "Choose a day within the next year.");
                tenant.SetTrial(end);
                what = $"Paddockside set the free trial to end on {BillingEndpoints.Day(end)}";
            }
        }
        catch (DomainException ex)
        {
            return Problem(StatusCodes.Status409Conflict, ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(id, "billing.trial", what, "Tenant", id, actor: Actor(user), kind: AuditActorKind.Operator, cancellationToken: cancellationToken);
        return Results.NoContent();
    }
}
