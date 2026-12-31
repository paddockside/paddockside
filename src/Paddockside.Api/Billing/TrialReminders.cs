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
/// The emails before a business becomes view only (David, 30 Dec 2026), to its admins and whoever was sent the card link. A free
/// trial with no card: a week before it ends, when it ends, and at view only a week later. A failed payment or a cancelled plan:
/// at once, a week later, and at view only a week after that. Each once, and each with one button that puts it right.
/// </summary>
public sealed class TrialReminders(TenantScopedDb tenants, PaddocksideIdentityDbContext identity, UsageReader reader, Upgrades upgrades, StripeNotices notices, IStripeGateway stripe, TimeProvider clock,
    ILogger<TrialReminders> logger)
{
    /// <summary>The reminder due now; None while nothing is wrong, or they're on a quoted price and can't add a card themselves.</summary>
    public static TrialReminder Due(Tenant tenant, DateTimeOffset now) =>
        tenant.ViewOnlyFrom is not { } viewOnly || (tenant.CustomMonthlyPrice is not null && !tenant.HasLiveSubscription) ? TrialReminder.None
        : now >= viewOnly ? TrialReminder.ViewOnly
        : tenant.PaymentStoppedAt is not null ? viewOnly <= now.AddDays(BillingEndpoints.RemindDays) ? TrialReminder.PaymentStoppedWeekLeft : TrialReminder.PaymentStopped
        : tenant.TrialEndsAt <= now ? TrialReminder.Ended
        : tenant.TrialEndsAt <= now.AddDays(BillingEndpoints.RemindDays) ? TrialReminder.WeekLeft
        : TrialReminder.None;

    /// <summary>Sends every reminder that's due; returns how many businesses were reminded.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!stripe.IsConfigured) return 0; // the button would lead nowhere
        var now = clock.GetUtcNow();
        // Never chase, or shut out, a business that has paid because a notice from Stripe went missing.
        foreach (var late in (await tenants.AllTenantsAsync(cancellationToken)).Where(t => !t.IsClosed && t.Subscription == SubscriptionStatus.PastDue))
            await notices.RefreshAsync(late, cancellationToken);
        var reminded = 0;
        foreach (var due in (await tenants.AllTenantsAsync(cancellationToken)).Where(t => !t.IsClosed && Due(t, now) > t.TrialReminder))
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
            var late = tenant.Subscription == SubscriptionStatus.PastDue;
            var fits = Plans.For(await Upgrades.HorsesAsync(reader, tenant.Id, now, cancellationToken));
            if (!late && fits > tenant.Plan) tenant.SetPlan(fits, tenant.Billing, tenant.CustomEmailAllowance, tenant.CustomMonthlyPrice, tenant.PlanNote);
            var link = upgrades.LinkFor(tenant, null);
            await db.SaveChangesAsync(cancellationToken); // the link has to work before anyone has it

            var viewOnly = BillingEndpoints.Day(tenant.ViewOnlyFrom!.Value);
            const string After = "After that your team can look at everything, but not send or change anything.";
            var (subject, opening) = (tenant.Subscription, reminder) switch
            {
                (SubscriptionStatus.PastDue, TrialReminder.ViewOnly) => ("Paddockside is now view only for your business",
                    $"{tenant.Name}'s payment for Paddockside is two weeks overdue, so your team can look at everything but can't send or change anything. Nothing has been deleted. Update your card and it all works again as soon as the payment goes through."),
                (SubscriptionStatus.PastDue, TrialReminder.PaymentStoppedWeekLeft) => ($"Your Paddockside payment is overdue: please update your card by {viewOnly}",
                    $"{tenant.Name}'s payment for Paddockside still hasn't gone through. Everything works until {viewOnly}. {After}"),
                (SubscriptionStatus.PastDue, _) => ("Your payment to Paddockside didn't go through",
                    $"{tenant.Name}'s latest payment for Paddockside didn't go through. It's often just an expired or replaced card. Everything still works until {viewOnly}, so there's time to fix it."),
                (SubscriptionStatus.Cancelled, TrialReminder.ViewOnly) => ("Paddockside is now view only for your business",
                    $"{tenant.Name}'s Paddockside plan has ended, so your team can look at everything but can't send or change anything. Nothing has been deleted. To start again, add a card and it all works within a minute or two."),
                (SubscriptionStatus.Cancelled, TrialReminder.PaymentStoppedWeekLeft) => ($"Paddockside becomes view only for your business on {viewOnly}",
                    $"{tenant.Name}'s Paddockside plan has ended. Everything works until {viewOnly}. {After} To carry on, add a card. If you meant to leave, there's nothing you need to do."),
                (SubscriptionStatus.Cancelled, _) => ("Your Paddockside plan has ended",
                    $"{tenant.Name}'s Paddockside plan has ended, and you won't be charged again. Everything still works until {viewOnly}. {After} If you'd like to carry on, add a card. If you meant to leave, there's nothing you need to do."),
                _ => Trial(),
            };
            (string, string) Trial() => reminder switch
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
                sent |= (late
                    ? await upgrades.SendAsync(address!, subject, $"Hello,\n\n{opening}", link, Upgrades.HowToUpdate, "payment-failed", cancellationToken, "Update your card")
                    : await upgrades.SendAsync(address!, subject, $"Hello,\n\n{opening}\n\n{upgrades.Terms(tenant)}", link, Upgrades.HowTo(tenant), tenant.TrialWithoutCard ? "trial-ending" : "plan-ended", cancellationToken)) is null;
            if (!sent) continue; // tried again next hour
            tenant.Reminded(reminder);
            await db.SaveChangesAsync(cancellationToken);
            reminded++;
            logger.LogInformation("Reminded {Business}, {Status}: {Reminder}.", tenant.Name, tenant.Subscription, reminder);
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
/// A business whose trial ended over a week ago with no card, or that stopped paying over two weeks ago (David, 30 Dec 2026): its
/// staff can look at everything, but not send or change anything, except to add a card, sign in and out, accept the terms, ask for help or answer a support request.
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
                await http.Response.WriteAsJsonAsync(new { title = tenant.TrialWithoutCard
                        ? "Your free trial has ended, so you can look but not send or change anything. An admin can add a card under Plan and usage."
                        : "Your Paddockside plan has stopped, so you can look but not send or change anything. An admin can start it again under Plan and usage.", status = 403 },
                    options: null, contentType: "application/problem+json");
                return;
            }
        }

        await next(http);
    }
}
