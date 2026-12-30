using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Security;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Billing;

/// <summary>
/// A free trial ending with no card (David, 30 Dec 2026): its admins, and whoever was sent the card link, get an email a week
/// before it ends, when it ends, and when the business becomes view only a week later. Each once, and each with the same button.
/// </summary>
public sealed class TrialReminders(TenantScopedDb tenants, PaddocksideIdentityDbContext identity, UsageReader reader, Upgrades upgrades, IStripeGateway stripe, TimeProvider clock,
    ILogger<TrialReminders> logger)
{
    /// <summary>The reminder due now; None while the trial has more than a week to run, or a card has been added.</summary>
    public static TrialReminder Due(Tenant tenant, DateTimeOffset now) =>
        !tenant.TrialWithoutCard || tenant.CustomMonthlyPrice is not null ? TrialReminder.None
        : tenant.IsViewOnly(now) ? TrialReminder.ViewOnly
        : tenant.TrialEndsAt <= now ? TrialReminder.Ended
        : tenant.TrialEndsAt <= now.AddDays(BillingEndpoints.RemindDays) ? TrialReminder.WeekLeft
        : TrialReminder.None;

    /// <summary>Sends every reminder that's due; returns how many businesses were reminded.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!stripe.IsConfigured) return 0; // the button would lead nowhere
        var now = clock.GetUtcNow();
        var reminded = 0;
        foreach (var due in (await tenants.AllTenantsAsync(cancellationToken)).Where(t => Due(t, now) > t.TrialReminder))
        {
            var admins = await (from m in identity.Memberships
                                join p in identity.Users on m.PersonId equals p.Id
                                where m.TenantId == due.Id && m.Role == MemberRole.TenantAdmin && m.Status == MembershipStatus.Active && p.Email != null
                                select p.Email!).ToListAsync(cancellationToken);
            await using var db = tenants.For(due.Id);
            var tenant = await db.Tenants.SingleAsync(cancellationToken);
            var reminder = Due(tenant, now);
            var to = admins.Append(tenant.CardAskedTo).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (reminder <= tenant.TrialReminder || to.Count == 0) continue; // nobody has joined: the operator's warning says so

            // The plan in the email is the one the button charges for, so it has to hold their horses.
            var fits = Plans.For(await Upgrades.HorsesAsync(reader, tenant.Id, now, cancellationToken));
            if (fits > tenant.Plan) tenant.SetPlan(fits, tenant.Billing, tenant.CustomEmailAllowance, tenant.CustomMonthlyPrice, tenant.PlanNote);
            var link = upgrades.LinkFor(tenant, null);
            await db.SaveChangesAsync(cancellationToken); // the link has to work before anyone has it

            var viewOnly = BillingEndpoints.Day(tenant.ViewOnlyFrom!.Value);
            var (subject, opening) = reminder switch
            {
                TrialReminder.WeekLeft => ($"Your Paddockside free trial ends on {BillingEndpoints.Day(tenant.TrialEndsAt!.Value)}",
                    $"{tenant.Name}'s free trial of Paddockside ends on {BillingEndpoints.Day(tenant.TrialEndsAt!.Value)}. To carry on without a break, add a card. It takes about two minutes."),
                TrialReminder.Ended => ("Your Paddockside free trial has ended",
                    $"{tenant.Name}'s free trial has ended. Everything still works until {viewOnly}. After that you'll be able to look at everything, but not send or change anything, until you add a card."),
                _ => ("Paddockside is now view only for your business",
                    $"{tenant.Name}'s free trial has ended and no card has been added, so your team can look at everything but can't send or change anything. Nothing has been deleted. Add a card and it all works again within a minute or two."),
            };
            var sent = false;
            foreach (var address in to)
                sent |= await upgrades.SendAsync(address!, subject, $"Hello,\n\n{opening}\n\n{upgrades.Terms(tenant)}", link, Upgrades.HowTo(tenant), "trial-ending", cancellationToken) is null;
            if (!sent) continue; // tried again next hour
            tenant.Reminded(reminder);
            await db.SaveChangesAsync(cancellationToken);
            reminded++;
            logger.LogInformation("Reminded {Business} about its trial: {Reminder}.", tenant.Name, reminder);
        }

        return reminded;
    }
}

/// <summary>Runs <see cref="TrialReminders"/> each hour from 8 am to 6 pm in Sydney, so nobody is emailed overnight.</summary>
public sealed class TrialReminderService(IServiceScopeFactory scopes, IOptions<EmailOptions> options, TimeProvider clock, ILogger<TrialReminderService> logger) : BackgroundService
{
    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        await Task.Delay(TimeSpan.FromMinutes(4), clock, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Sydney).Hour is >= 8 and < 18)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<TrialReminders>().RunAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The trial reminders failed; they run again next hour.");
            }

            var now = clock.GetUtcNow();
            var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 25, 0, TimeSpan.Zero);
            if (next <= now) next = next.AddHours(1);
            await Task.Delay(next - now, clock, stoppingToken);
        }
    }
}

/// <summary>
/// A business whose trial ended over a week ago with no card (David, 30 Dec 2026): its staff can look at everything, but not
/// send or change anything, except to add a card, sign in and out, accept the terms, ask for help or answer a support request.
/// Its owners notice nothing: they can still sign in, read and reply.
/// </summary>
public sealed class ViewOnlyGuard(RequestDelegate next)
{
    private static readonly string[] Allowed = ["/api/auth", "/api/account/billing", "/api/account/usage", "/api/support", "/api/ops", "/api/legal", "/api/account/contact-paddockside",
        "/api/account/phones", "/api/account/devices", "/api/join"];

    public async Task InvokeAsync(HttpContext http, TenantScopedDb tenants, TimeProvider clock)
    {
        var (user, request) = (http.User, http.Request);
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || !request.Path.StartsWithSegments("/api")
            || user.FindFirstValue(SessionClaims.AudienceClass) != nameof(AudienceClass.Staff) || !Guid.TryParse(user.FindFirstValue(SessionClaims.Tenant), out var tenantId)
            || Allowed.Any(a => request.Path.StartsWithSegments(a)))
        {
            await next(http);
            return;
        }

        await using (var db = tenants.For(tenantId))
        {
            if (await db.Tenants.AsNoTracking().SingleOrDefaultAsync(http.RequestAborted) is { } tenant && tenant.IsViewOnly(clock.GetUtcNow()))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                await http.Response.WriteAsJsonAsync(new { title = "Your free trial has ended, so you can look but not send or change anything. An admin can add a card under Plan and usage.", status = 403 },
                    options: null, contentType: "application/problem+json");
                return;
            }
        }

        await next(http);
    }
}
