using System.Globalization;
using Microsoft.Extensions.Options;
using Paddockside.Domain;
using Paddockside.Application.Messaging;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Billing;

/// <summary>
/// Extra emails and texts (David, 4 Dec 2026): once a month is over, each business billed through Stripe gets one invoice for
/// that month's emails past its allowance ($5 per 1,000 or part) and its texts (15c each), plus GST, charged to its card.
/// Nothing sent during the free trial is charged. Each month is billed once, whatever happens.
/// </summary>
public sealed class ExtrasBilling(TenantScopedDb tenants, UsageReader reader, IStripeGateway stripe, TimeProvider clock, ILogger<ExtrasBilling> logger)
{
    /// <summary>Bills last month for every business not yet billed for it; returns how many invoices were made.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!stripe.IsConfigured) return 0;
        var (thisMonth, _, localStart) = UsageEndpoints.MonthOf(clock.GetUtcNow());
        var (from, to, lastLocal) = UsageEndpoints.MonthOf(thisMonth.AddDays(-1));
        var month = lastLocal.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var monthName = lastLocal.ToString("MMMM yyyy", CultureInfo.InvariantCulture);

        var invoices = 0;
        foreach (var business in await tenants.AllTenantsAsync(cancellationToken))
        {
            if (business.StripeCustomerId is not { } customer || string.CompareOrdinal(business.ExtrasBilledThrough, month) >= 0) continue;
            var usage = (await reader.ReadAsync(business.Id, from, to, cancellationToken))[business.Id];
            var (thousands, texts) = Chargeable(business, usage, to);

            if (thousands > 0 || texts > 0)
            {
                try
                {
                    var invoice = await stripe.ExtrasInvoiceAsync(customer, month, monthName, thousands, texts, cancellationToken);
                    logger.LogInformation("Billed {Business} for {Month}: {Thousands} thousand extra emails, {Texts} texts ({Invoice}).", business.Name, month, thousands, texts, invoice);
                    invoices++;
                }
                catch (Exception ex) when (ex is Stripe.StripeException or InvalidOperationException)
                {
                    logger.LogError(ex, "Billing {Business}'s extras for {Month} failed; it's tried again next hour.", business.Name, month);
                    continue;
                }
            }

            await using var db = tenants.For(business.Id);
            var tenant = db.Tenants.Single();
            tenant.ExtrasBilled(month);
            await db.SaveChangesAsync(cancellationToken);
        }

        return invoices;
    }

    /// <summary>The 1,000s of emails past the allowance and the texts to charge for: only those sent after the free trial ended.</summary>
    public static (int Thousands, int Texts) Chargeable(Tenant business, TenantUsage usage, DateTimeOffset monthEnd)
    {
        var paidFrom = business.TrialEndsAt ?? DateTimeOffset.MinValue;
        if (paidFrom >= monthEnd) return (0, 0);
        var emails = usage.Emails.Count(e => e.At >= paidFrom);
        var texts = usage.Texts.Count(t => t >= paidFrom);
        return (Plans.ExtraThousands(emails, business.EmailAllowance(usage.CountedHorses)), texts);
    }
}

/// <summary>Runs <see cref="ExtrasBilling"/> each hour at :40, so a new month is billed early on its first day.</summary>
public sealed class ExtrasBillingService(IServiceScopeFactory scopes, IOptions<EmailOptions> options, TimeProvider clock, ILogger<ExtrasBillingService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        await Task.Delay(TimeSpan.FromMinutes(3), clock, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ExtrasBilling>().RunAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Billing extras failed; it runs again next hour.");
            }

            var now = clock.GetUtcNow();
            var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 40, 0, TimeSpan.Zero);
            if (next <= now) next = next.AddHours(1);
            await Task.Delay(next - now, clock, stoppingToken);
        }
    }
}
