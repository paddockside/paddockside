using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Billing;
using Paddockside.Api.Operators;
using Paddockside.Application.Messaging;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Health;

/// <summary>The latest reading of each service, kept in memory so the Health page never waits on Postmark, Twilio or Stripe.</summary>
public sealed class ServiceMeters
{
    public Reading<PostmarkReading>? Postmark { get; set; }

    public Reading<TwilioReading>? Twilio { get; set; }

    public Reading<StripeOverview>? Stripe { get; set; }

    public Reading<AzureCost>? AzureCost { get; set; }

    public Reading<AzureHealth>? AzureHealth { get; set; }

    public DateTimeOffset? CollectedAt { get; set; }
}

/// <summary>
/// Reads Postmark, Twilio and Stripe (Health and status, part 2), keeps the result in <see cref="ServiceMeters"/>, writes the
/// day's snapshot, and raises or clears the services' warnings. A service that can't be reached keeps its last good reading
/// and says why. Runs every 15 minutes and from the page's Refresh.
/// </summary>
public sealed class ServiceCollector(IPostmarkAccount postmark, ITwilioAccount twilio, IStripeGateway stripe, IAzureAccount azure, SoftwareReport software, ServiceMeters meters,
    PaddocksideIdentityDbContext identity, PlatformAlertWriter alerts, OperatorMail mail, TimeProvider clock, ILogger<ServiceCollector> logger)
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public static readonly TimeSpan AzureCostsEvery = TimeSpan.FromHours(6);

    public async Task CollectAsync(CancellationToken cancellationToken)
    {
        await OneAtATime.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            var month = ServicePanels.MonthOf(now);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Sydney).DateTime);
            var monthStart = new DateOnly(today.Year, today.Month, 1);

            if (postmark.IsConfigured) meters.Postmark = await TryAsync("Postmark", meters.Postmark, () => postmark.ReadAsync(monthStart, today.AddDays(-29), today, cancellationToken), now);
            if (twilio.IsConfigured) meters.Twilio = await TryAsync("Twilio", meters.Twilio, () => twilio.ReadAsync(cancellationToken), now);
            if (stripe.IsConfigured) meters.Stripe = await TryAsync("Stripe", meters.Stripe, () => stripe.OverviewAsync(month.Start, cancellationToken), now);
            if (azure.IsConfigured)
            {
                // Azure allows only a few cost queries an hour: costs every 6 hours (sooner after a failure), measurements every time.
                if (meters.AzureCost is not { } last || now - last.At >= AzureCostsEvery || (last.Error is not null && now - last.At >= TimeSpan.FromMinutes(30)))
                    meters.AzureCost = await TryAsync("Azure", meters.AzureCost, () => azure.CostsAsync(monthStart, today, cancellationToken), now);
                meters.AzureHealth = await TryAsync("Azure", meters.AzureHealth, () => azure.HealthAsync(cancellationToken), now);
            }
            meters.CollectedAt = now;

            var plan = await HealthSettings.ReadAsync(identity, cancellationToken);
            await SnapshotAsync(today, plan, now, cancellationToken);

            var found = ServicePanels.Postmark(meters.Postmark, postmark.IsConfigured, plan, mail.Address, month).Found;
            found.AddRange(ServicePanels.Twilio(meters.Twilio, twilio.IsConfigured, twilio.HasNumber, plan, [], month).Found);
            found.AddRange(ServicePanels.Azure(meters.AzureCost, meters.AzureHealth, azure.IsConfigured, plan, month).Found);
            found.AddRange(ServicePanels.Software(software.Runtime, software.Report, month).Found);
            await alerts.ApplyAsync(found, ServicePanels.Kinds, cancellationToken);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    private async Task<Reading<T>?> TryAsync<T>(string name, Reading<T>? last, Func<Task<T>> read, DateTimeOffset now) where T : class
    {
        try
        {
            return new Reading<T>(await read(), null, now);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or Stripe.StripeException
                                       or KeyNotFoundException or InvalidOperationException or FormatException or global::Azure.RequestFailedException
                                       or global::Azure.Identity.AuthenticationFailedException)
        {
            logger.LogWarning(ex, "Couldn't read {Service} for the Health page.", name);
            var why = ex is TaskCanceledException ? $"{name} didn't answer in time." : ex.Message.Length > 160 ? ex.Message[..160] : ex.Message;
            return new Reading<T>(last?.Value, why, last?.Value is null ? now : last.At);
        }
    }

    /// <summary>Today's row per service, rewritten each run: the last reading of the day stands.</summary>
    private async Task SnapshotAsync(DateOnly today, HealthSettings plan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = await identity.ServiceSnapshots.Where(s => s.Day == today).ToDictionaryAsync(s => s.Service, cancellationToken);
        ServiceSnapshot Row(string service)
        {
            if (rows.TryGetValue(service, out var row)) return row;
            row = new ServiceSnapshot(service, today);
            identity.ServiceSnapshots.Add(row);
            return rows[service] = row;
        }

        if (meters.Postmark is { Error: null, Value: { } p })
        {
            var spend = plan.PostmarkPlanUsd + Math.Max(0, p.Sent - plan.PostmarkPlanEmails) / 1000m * plan.PostmarkOverPer1000Usd;
            Row("Postmark").Record(p.Sent, spend, null, "USD", now);
        }

        if (meters.Twilio is { Error: null, Value: { } t })
            Row("Twilio").Record(t.ThisMonth.FirstOrDefault(u => u.Category == "sms-outbound")?.Count ?? 0, t.SpentThisMonth, t.Balance, t.Currency, now);

        if (meters.Stripe is { Error: null, Value: { } s })
            Row("Stripe").Record(s.Subscriptions.Count(x => x.Status is "active" or "past_due"), ServicePanels.Mrr(s), null, s.Currency, now);

        if (meters.AzureCost is { Error: null, Value: { } a } && a.Daily.Count > 0)
            Row("Azure").Record(a.Daily.Count, a.MonthToDate, null, a.Currency, now);

        await identity.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Reads the services every 15 minutes (a minute after start-up), unless dispatching is off (the tests).</summary>
public sealed class ServiceCollectorService(IServiceScopeFactory scopes, IOptions<EmailOptions> options, TimeProvider clock, ILogger<ServiceCollectorService> logger)
    : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        await Task.Delay(TimeSpan.FromMinutes(1), clock, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ServiceCollector>().CollectAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Reading the services for the Health page failed; it tries again in 15 minutes.");
            }

            await Task.Delay(Every, clock, stoppingToken);
        }
    }
}
