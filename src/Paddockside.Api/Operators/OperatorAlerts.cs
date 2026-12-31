using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Billing;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Operators;

/// <summary>
/// The operator warnings (David, 4 Dec 2026): each hour, every business is checked for what Paddockside should know about —
/// heading past its allowance or past it, more horses than its plan, a sudden spike, a mailout bouncing or marked as spam,
/// a big mailout to people never emailed before, its sender address refused, email stuck. A new warning is emailed to
/// Paddockside once and stands in the operator console. Conditions (over, horses, sender, stuck) clear themselves when
/// they stop; events (a spike, a bad mailout, complaints) stand until an operator dismisses them.
/// </summary>
public sealed class OperatorAlerts(TenantScopedDb tenants, UsageReader reader, OperatorMail mail, TimeProvider clock, IConfiguration configuration, ILogger<OperatorAlerts> logger,
    Health.PlatformChecks platform)
{
    /// <summary>The thresholds, in one place.</summary>
    public const int HeadingOverAfterDays = 7, SpikeAtLeast = 500, SpikeTimesUsual = 3, BouncesFrom = 20, ColdListFrom = 200;

    public const double BounceShare = 0.05, ColdListShare = 0.6;

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    private static readonly HashSet<OperatorAlertKind> Conditions =
        [OperatorAlertKind.HeadingOver, OperatorAlertKind.Over, OperatorAlertKind.HorsesOverPlan, OperatorAlertKind.SenderRefused, OperatorAlertKind.Stuck,
         OperatorAlertKind.TermsNotAccepted, OperatorAlertKind.TrialEnding];

    private sealed record Found(OperatorAlertKind Kind, string Key, string Title, string Detail);

    /// <summary>Checks every business, then Paddockside itself; returns how many new warnings were raised.</summary>
    public async Task<int> CheckAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var businesses = await tenants.AllTenantsAsync(cancellationToken);
        var (from, to, localStart) = UsageEndpoints.MonthOf(now);
        var month = await reader.ReadAsync(null, from, to, cancellationToken);
        var today = TimeZoneInfo.ConvertTime(now, Sydney).Date;
        var startOfToday = new DateTimeOffset(today, Sydney.GetUtcOffset(today));
        var recent = await reader.ReadAsync(null, startOfToday.AddDays(-28), now, cancellationToken);
        var mailouts = await reader.MailoutHealthAsync(now.AddDays(-7), ColdListFrom, cancellationToken);
        var stuck = await reader.StuckAsync(now.AddHours(-1), cancellationToken);
        var askTerms = Legal.LegalEndpoints.Ask(configuration);

        var raised = new List<(Tenant Business, OperatorAlert Alert)>();
        foreach (var business in businesses)
        {
            var found = business.IsClosed ? [] : Find(business, month[business.Id], recent[business.Id], mailouts.Where(m => m.TenantId == business.Id), stuck.GetValueOrDefault(business.Id),
                now, from, to, localStart, startOfToday, askTerms);
            await using var db = tenants.For(business.Id);
            var existing = await db.OperatorAlerts.ToDictionaryAsync(a => a.Key, cancellationToken);
            foreach (var f in found)
            {
                if (existing.TryGetValue(f.Key, out var alert)) alert.Seen(f.Title, f.Detail, now);
                else
                {
                    alert = new OperatorAlert(business.Id, f.Kind, f.Key, f.Title, f.Detail, now);
                    db.OperatorAlerts.Add(alert);
                    raised.Add((business, alert));
                }
            }

            var keys = found.Select(f => f.Key).ToHashSet();
            foreach (var standing in existing.Values.Where(a => a.ClearedAt is null && Conditions.Contains(a.Kind) && !keys.Contains(a.Key)))
                standing.Clear(now);
            await db.SaveChangesAsync(cancellationToken);
        }

        if (raised.Count > 0) await EmailAsync(raised, now, cancellationToken);

        // Then Paddockside itself: sign-in guessing and the like (Health and status).
        return raised.Count + await platform.CheckAsync(cancellationToken);
    }

    private static List<Found> Find(Tenant business, TenantUsage usage, TenantUsage recent, IEnumerable<MailoutHealth> mailouts, int stuck,
        DateTimeOffset now, DateTimeOffset from, DateTimeOffset to, DateTime localStart, DateTimeOffset startOfToday, bool askTerms)
    {
        var found = new List<Found>();
        var monthKey = localStart.ToString("yyyy-MM");
        var monthName = localStart.ToString("MMMM");

        // The allowance: past it, or heading past it once a week of the month gives a fair rate.
        var allowance = business.EmailAllowance(usage.CountedHorses);
        var used = usage.EmailCount;
        var elapsed = Math.Max((now - from).TotalDays, 1);
        var projected = (int)Math.Round(used * ((to - from).TotalDays / elapsed));
        if (used > allowance)
            found.Add(new(OperatorAlertKind.Over, $"Over:{monthKey}", "Past this month's email allowance",
                $"{used:N0} emails in {monthName} against an allowance of {allowance:N0}; on track for about {Math.Max(used, projected):N0} " +
                $"(about ${Plans.ExtraCost(Math.Max(used, projected), allowance):N0} extra)."));
        else if (projected > allowance && elapsed >= HeadingOverAfterDays)
            found.Add(new(OperatorAlertKind.HeadingOver, $"HeadingOver:{monthKey}", "Heading past this month's email allowance",
                $"{used:N0} emails so far in {monthName}, on track for about {projected:N0} against an allowance of {allowance:N0}."));

        // More horses than the plan includes (a quoted price is its own deal).
        if (business.CustomMonthlyPrice is null && Plans.Of(business.Plan).HorseLimit is { } limit && usage.CountedHorses > limit)
            found.Add(new(OperatorAlertKind.HorsesOverPlan, $"HorsesOverPlan:{business.Plan}", "More horses than their plan",
                $"{usage.CountedHorses} horses under management on {Plans.Of(business.Plan).Name}; {Plans.Of(Plans.For(usage.CountedHorses)).Name} fits."));

        // A spike: today far above the usual day over the last four weeks.
        var todays = recent.Emails.Count(e => e.At >= startOfToday);
        var usual = recent.Emails.Count(e => e.At < startOfToday) / 28.0;
        if (todays >= SpikeAtLeast && todays > usual * SpikeTimesUsual)
            found.Add(new(OperatorAlertKind.Spike, $"Spike:{startOfToday:yyyy-MM-dd}", "A sudden spike in email",
                $"{todays:N0} emails today; their usual day over the last four weeks is about {usual:N0}."));

        foreach (var m in mailouts)
        {
            var when = TimeZoneInfo.ConvertTime(m.CreatedAt, Sydney).ToString("d MMM");
            if (m.Sent >= BouncesFrom && m.Bounced >= m.Sent * BounceShare)
                found.Add(new(OperatorAlertKind.Bounces, $"Bounces:{m.MailoutId}", "A mailout with many bounces",
                    $"A mailout on {when}: {m.Bounced:N0} of {m.Sent:N0} bounced ({m.Bounced * 100.0 / m.Sent:0.#}%). " +
                    "The email provider suspends accounts near 10%, which would stop every business's email."));
            if (m.Complaints > 0)
                found.Add(new(OperatorAlertKind.Complaints, $"Complaints:{m.MailoutId}", "Marked as spam",
                    $"A mailout on {when}: {m.Complaints:N0} of {m.Sent:N0} people marked it as spam."));
            if (m.Sent >= ColdListFrom && m.FirstTime >= m.Sent * ColdListShare)
                found.Add(new(OperatorAlertKind.ColdList, $"ColdList:{m.MailoutId}", "A big mailout to people never emailed before",
                    $"A mailout on {when} went to {m.Sent:N0} people, {m.FirstTime:N0} of them never emailed by the business before. " +
                    "Check the list is people who agreed to hear from them (the Spam Act)."));
        }

        // Spam complaints on owner updates (mailouts' are above).
        var updateComplaints = usage.UpdateComplaints;
        if (updateComplaints > 0)
            found.Add(new(OperatorAlertKind.Complaints, $"Complaints:{monthKey}", "Owner emails marked as spam",
                $"{updateComplaints:N0} owner emails in {monthName} were marked as spam."));

        if (business.SenderProblem is { } problem && business.SenderAddress is { } address)
            found.Add(new(OperatorAlertKind.SenderRefused, $"SenderRefused:{address}", "Their sender address was refused",
                $"{address}: {problem} Their emails come from Paddockside's address until it's fixed."));

        // Asking for the terms is on, and their admin hasn't accepted this version for the business yet.
        if (askTerms && business.TermsVersion != Legal.LegalEndpoints.Version)
            found.Add(new(OperatorAlertKind.TermsNotAccepted, $"Terms:{Legal.LegalEndpoints.Version}", "Hasn't accepted the terms",
                $"Their admin hasn't accepted the terms ({Legal.LegalEndpoints.VersionLabel}) for the business yet; they're asked when they next sign in."));

        // The trial's last week, its end, and view only: each a new warning, cleared when a card is added or the trial is moved.
        if (business.TrialWithoutCard && business.TrialEndsAt is { } trialEnds && trialEnds <= now.AddDays(BillingEndpoints.RemindDays))
        {
            var (stage, title, detail) = business.IsViewOnly(now)
                ? ("ViewOnly", "Now view only: no card added", $"The trial ended {BillingEndpoints.Day(trialEnds)}. Their staff can look but not send or change anything until a card is added or you extend the trial.")
                : trialEnds <= now
                ? ("Ended", "Free trial over, no card added", $"The trial ended {BillingEndpoints.Day(trialEnds)}. They have full use until {BillingEndpoints.Day(business.ViewOnlyFrom!.Value)}, then view only.")
                : ("Ending", "Free trial ending, no card added", $"The trial ends {BillingEndpoints.Day(trialEnds)}. Send them the card email, or extend the trial.");
            found.Add(new(OperatorAlertKind.TrialEnding, $"Trial{stage}:{trialEnds:yyyy-MM-dd}", title, detail));
        }

        if (business.PaymentStoppedAt is { } stopped && business.IsViewOnly(now))
            found.Add(new(OperatorAlertKind.TrialEnding, $"StoppedViewOnly:{stopped:yyyy-MM-dd}", business.Subscription == SubscriptionStatus.PastDue ? "Now view only: payment overdue" : "Now view only: plan ended",
                business.Subscription == SubscriptionStatus.PastDue
                    ? $"Their payment has been overdue since {BillingEndpoints.Day(stopped)}. Their staff can look but not send or change anything until it's paid."
                    : $"Their plan stopped being paid on {BillingEndpoints.Day(stopped)}. Their staff can look but not send or change anything until a card is added."));

        if (stuck > 0)
            found.Add(new(OperatorAlertKind.Stuck, $"Stuck:{startOfToday:yyyy-MM-dd}", "Emails stuck waiting to go",
                $"{stuck:N0} emails have been waiting to go for over an hour."));

        return found;
    }

    private async Task EmailAsync(List<(Tenant Business, OperatorAlert Alert)> raised, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var subject = raised.Count == 1 ? $"Paddockside warning: {raised[0].Business.Name}, {raised[0].Alert.Title.ToLowerInvariant()}" : $"Paddockside: {raised.Count} new warnings";
        var body = string.Join("\n\n", raised.Select(r => $"{r.Business.Name}: {r.Alert.Title}\n{r.Alert.Detail}")) +
                   "\n\nSee them, and dismiss them, in the operator console.";
        if (!await mail.SendAsync(subject, body, "operator-alert", null, null, cancellationToken)) return;

        foreach (var group in raised.GroupBy(r => r.Business.Id))
        {
            await using var db = tenants.For(group.Key);
            var ids = group.Select(r => r.Alert.Id).ToList();
            foreach (var alert in await db.OperatorAlerts.Where(a => ids.Contains(a.Id)).ToListAsync(cancellationToken)) alert.Emailed(now);
            await db.SaveChangesAsync(cancellationToken);
        }

        logger.LogInformation("Emailed {Count} new operator warnings.", raised.Count);
    }
}

/// <summary>Runs the operator warnings each hour, at a quarter past, and once at start-up.</summary>
public sealed class OperatorAlertService(IServiceScopeFactory scopes, IOptions<EmailOptions> options, TimeProvider clock, ILogger<OperatorAlertService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        await Task.Delay(TimeSpan.FromMinutes(2), clock, stoppingToken); // let the app settle after a restart
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<OperatorAlerts>().CheckAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The operator warnings check failed; it runs again next hour.");
            }

            var now = clock.GetUtcNow();
            var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 15, 0, TimeSpan.Zero);
            if (next <= now) next = next.AddHours(1);
            await Task.Delay(next - now, clock, stoppingToken);
        }
    }
}
