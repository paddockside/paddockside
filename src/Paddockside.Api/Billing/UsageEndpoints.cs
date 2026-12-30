using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Operators;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Billing;

/// <summary>
/// Plan and usage (David, 4 Dec 2026): for a business's admins and managers, this month's emails against the plan's
/// allowance, what they were, and the horses the plan counts; for admins, a warning near the limit and a way to ask for
/// more (online buying comes with Stripe). For Paddockside, setting each business's plan.
/// </summary>
public static class UsageEndpoints
{
    public sealed record UsageLine(string Kind, string Label, int Count);

    public sealed record UsageView(
        string Month, string Plan, string PlanName, string Billing, decimal MonthlyPrice, bool Quoted,
        int CountedHorses, int? HorseLimit, string? BetterPlan,
        int Allowance, int Used, int Projected, int Percent, decimal ExtraSoFar, decimal ExtraProjected, decimal ExtraPerThousand,
        IReadOnlyList<UsageLine> ByKind, IReadOnlyList<int> Days, int DaysInMonth, int Today, int Texts, bool CanAskForMore);

    public sealed record UsageNotice(int Percent, int Used, int Allowance);

    public sealed record MoreRequest(string? Message);

    public sealed record PlanRequest(string? Plan, string? Billing, int? CustomEmailAllowance, decimal? CustomMonthlyPrice, string? Note);

    public sealed record PlanView(string Plan, string PlanName, string Billing, int? CustomEmailAllowance, decimal? CustomMonthlyPrice, decimal MonthlyPrice, string? Note);

    /// <summary>Where the warning starts, as a percentage of the allowance.</summary>
    public const int WarnAt = 80;

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    public static void MapUsageEndpoints(this IEndpointRouteBuilder app)
    {
        var usage = app.MapGroup("/api/account/usage").RequireAuthorization(StaffPolicy.Name);
        usage.MapGet("/", Get);
        usage.MapGet("/notice", Notice);
        usage.MapPost("/more", AskForMore);

        app.MapGroup("/api/ops/tenants/{id:guid}/plan").RequireAuthorization(OperatorPolicy.Name).MapPut("/", SetPlan);
    }

    /// <summary>The month in Sydney that <paramref name="now"/> falls in, as instants: its start, and the next month's.</summary>
    public static (DateTimeOffset From, DateTimeOffset To, DateTime LocalStart) MonthOf(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, Sydney);
        var start = new DateTime(local.Year, local.Month, 1);
        DateTimeOffset At(DateTime day) => new(day, Sydney.GetUtcOffset(day));
        return (At(start), At(start.AddMonths(1)), start);
    }

    private static string? Role(ClaimsPrincipal user) => user.FindFirstValue(SessionClaims.Role);

    private static bool IsAdmin(ClaimsPrincipal user) => Role(user) == nameof(MemberRole.TenantAdmin);

    private static bool SeesUsage(ClaimsPrincipal user) => Role(user) is nameof(MemberRole.TenantAdmin) or nameof(MemberRole.Manager);

    /// <summary>The figures, shared with the operator console's own view of a business.</summary>
    public static UsageView Build(Tenant tenant, TenantUsage usage, DateTimeOffset now, bool canAskForMore)
    {
        var (from, to, localStart) = MonthOf(now);
        var daysInMonth = DateTime.DaysInMonth(localStart.Year, localStart.Month);
        var today = TimeZoneInfo.ConvertTime(now, Sydney).Day;
        var days = new int[daysInMonth];
        foreach (var e in usage.Emails) days[TimeZoneInfo.ConvertTime(e.At, Sydney).Day - 1]++;

        var allowance = tenant.EmailAllowance(usage.CountedHorses);
        var used = usage.EmailCount;
        var elapsed = Math.Max((now - from).TotalDays, 1);
        var projected = (int)Math.Round(used * ((to - from).TotalDays / elapsed));
        projected = Math.Max(used, projected);
        var terms = Plans.Of(tenant.Plan);
        var better = tenant.CustomMonthlyPrice is null && Plans.For(usage.CountedHorses) is var fits && fits > tenant.Plan ? Plans.Of(fits).Name : null;

        var lines = new[]
        {
            (UsageKind.Updates, "Owner updates"), (UsageKind.Answers, "Answers to owners"), (UsageKind.Mailouts, "Mailouts"),
            (UsageKind.Social, "Social events"), (UsageKind.Invitations, "Portal invitations"),
        }.Select(k => new UsageLine(k.Item1.ToString(), k.Item2, usage.Count(k.Item1))).ToList();

        return new UsageView(
            localStart.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("en-AU")), tenant.Plan.ToString(), terms.Name, tenant.Billing.ToString(), tenant.MonthlyPrice,
            tenant.CustomMonthlyPrice is not null || tenant.CustomEmailAllowance is not null,
            usage.CountedHorses, tenant.CustomMonthlyPrice is null ? terms.HorseLimit : null, better,
            allowance, used, projected, allowance == 0 ? 0 : (int)Math.Floor(used * 100.0 / allowance),
            Plans.ExtraCost(used, allowance), Plans.ExtraCost(projected, allowance), Plans.ExtraPerThousand,
            lines, days, daysInMonth, today, usage.Texts.Count, canAskForMore);
    }

    private static async Task<(Tenant Tenant, TenantUsage Usage)> ReadAsync(PaddocksideDbContext db, UsageReader reader, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var (from, to, _) = MonthOf(now);
        var usage = await reader.ReadAsync(tenant.Id, from, to, cancellationToken);
        return (tenant, usage[tenant.Id]);
    }

    private static async Task<IResult> Get(ClaimsPrincipal user, PaddocksideDbContext db, UsageReader reader, OperatorMail mail, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!SeesUsage(user)) return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only admins and managers can see the plan and usage.");
        var now = clock.GetUtcNow();
        var (tenant, usage) = await ReadAsync(db, reader, now, cancellationToken);
        return Results.Ok(Build(tenant, usage, now, IsAdmin(user) && mail.CanSend));
    }

    /// <summary>For an admin, how close the business is to its allowance, once it's past <see cref="WarnAt"/>%; nothing otherwise.</summary>
    private static async Task<IResult> Notice(ClaimsPrincipal user, PaddocksideDbContext db, UsageReader reader, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!IsAdmin(user)) return Results.NoContent();
        var (tenant, usage) = await ReadAsync(db, reader, clock.GetUtcNow(), cancellationToken);
        var allowance = tenant.EmailAllowance(usage.CountedHorses);
        var percent = (int)Math.Floor(usage.EmailCount * 100.0 / allowance);
        return percent < WarnAt ? Results.NoContent() : Results.Ok(new UsageNotice(percent, usage.EmailCount, allowance));
    }

    /// <summary>An admin asks Paddockside for more emails, or a different plan: an email to Paddockside, until buying online.</summary>
    private static async Task<IResult> AskForMore(MoreRequest request, ClaimsPrincipal user, PaddocksideDbContext db, UsageReader reader, OperatorMail mail,
        AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!IsAdmin(user)) return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only an admin can ask for more.");
        var message = request.Message?.Trim() ?? "";
        if (message.Length > 2000) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Keep the message under 2,000 characters.");

        var now = clock.GetUtcNow();
        var (tenant, usage) = await ReadAsync(db, reader, now, cancellationToken);
        var view = Build(tenant, usage, now, true);
        var who = user.FindFirstValue(ClaimTypes.Email) ?? "an admin";
        var body = string.Join("\n\n",
            $"{who} at {tenant.Name} has asked for more emails or a different plan.",
            $"Plan: {view.PlanName}, {view.Billing.ToLowerInvariant()}{(view.Quoted ? " (quoted)" : "")}\n" +
            $"Horses counted: {view.CountedHorses}\n" +
            $"Emails in {view.Month}: {view.Used:N0} of {view.Allowance:N0} ({view.Percent}%), on track for {view.Projected:N0}\n" +
            $"Texts in {view.Month}: {view.Texts:N0}",
            message.Length > 0 ? $"Their message:\n{message}" : "They didn't add a message.",
            "Reply to this email to answer them. Change their plan in the operator console.");
        var sent = await mail.SendAsync($"{tenant.Name} asked for more emails", body, "plan-more", user.FindFirstValue(ClaimTypes.Email), null, cancellationToken);
        if (!sent) return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Your request didn't send. Try again later, or email us.");

        await audit.RecordAsync(tenant.Id, "plan.more-requested", $"{who} asked Paddockside for more emails", "Tenant", tenant.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Paddockside sets a business's plan, and any quoted allowance or price.</summary>
    private static async Task<IResult> SetPlan(Guid id, PlanRequest request, ClaimsPrincipal user, TenantScopedDb tenants, UserManager<Person> users, AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<PlanSize>(request.Plan, out var plan) || !Enum.TryParse<BillingCycle>(request.Billing, out var billing))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Choose a plan and how they pay.");
        await using var db = tenants.For(id);
        if (await db.Tenants.SingleOrDefaultAsync(cancellationToken) is not { } tenant) return Results.NotFound();
        if (tenant.HasLiveSubscription && (plan != tenant.Plan || billing != tenant.Billing))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "They pay by card, so change the plan on their subscription in Stripe. It updates here by itself.");
        var before = Describe(tenant);
        try
        {
            tenant.SetPlan(plan, billing, request.CustomEmailAllowance, request.CustomMonthlyPrice, request.Note);
        }
        catch (DomainException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        var after = Describe(tenant);
        if (after != before)
        {
            var operatorPerson = await users.FindByIdAsync(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            await audit.RecordAsync(id, "plan.changed", $"Paddockside changed the plan to {after}", "Tenant", id, before, after,
                actor: (operatorPerson!.Id, $"Paddockside: {operatorPerson.Email}"), kind: AuditActorKind.Operator, cancellationToken: cancellationToken);
        }

        return Results.Ok(View(tenant));
    }

    public static PlanView View(Tenant tenant) =>
        new(tenant.Plan.ToString(), Plans.Of(tenant.Plan).Name, tenant.Billing.ToString(), tenant.CustomEmailAllowance, tenant.CustomMonthlyPrice, tenant.MonthlyPrice, tenant.PlanNote);

    private static string Describe(Tenant tenant) =>
        $"{Plans.Of(tenant.Plan).Name}, {tenant.Billing.ToString().ToLowerInvariant()}" +
        (tenant.CustomEmailAllowance is { } a ? $", {a:N0} emails a month" : "") +
        (tenant.CustomMonthlyPrice is { } p ? $", ${p:N2} a month" : "");
}
