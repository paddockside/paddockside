using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Health;
using Paddockside.Application.Messaging;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Support;

/// <summary>
/// Reads the support@ mailbox (David, 8 Dec 2026), files what's new and has the AI sort it. Remembers where it got to (in the
/// platform settings); on first connection takes only the last 14 days. If the mailbox can't be read for 30 minutes, a
/// warning goes on the Health page and clears itself when reading works again. Also deletes spam older than 90 days.
/// </summary>
public sealed class SupportCollector(ISupportMailbox mailbox, SupportIntake intake, SupportTriage triage, PaddocksideIdentityDbContext identity,
    PlatformAlertWriter alerts, Sales.SalesAlertSignal sales, TimeProvider clock, ILogger<SupportCollector> logger)
{
    public const int BatchSize = 50;

    public const string UidValidityKey = "Support.UidValidity", LastUidKey = "Support.LastUid", LastReadKey = "Support.LastRead",
        FailingSinceKey = "Support.FailingSince", ProblemKey = "Support.Problem";

    public const string MailboxAlertKind = "SupportMailbox";

    public static readonly TimeSpan FirstLookBack = TimeSpan.FromDays(14), WarnAfter = TimeSpan.FromMinutes(30), KeepSpam = TimeSpan.FromDays(90);

    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public async Task CollectAsync(CancellationToken cancellationToken)
    {
        await OneAtATime.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            await PurgeSpamAsync(now, cancellationToken);
            if (!mailbox.IsConfigured) return;

            var settings = await identity.PlatformSettings.Where(s => s.Key.StartsWith("Support.")).ToDictionaryAsync(s => s.Key, s => s, cancellationToken);
            var position = uint.TryParse(Value(settings, UidValidityKey), out var validity) && uint.TryParse(Value(settings, LastUidKey), out var last)
                ? new MailboxPosition(validity, last) : null;

            MailboxBatch batch;
            try
            {
                batch = await mailbox.ReadAsync(position, now - FirstLookBack, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await FailedAsync(settings, ex, now, cancellationToken);
                return;
            }

            foreach (var mail in batch.Mail)
            {
                try
                {
                    var filed = await intake.ReceiveAsync(mail, cancellationToken);
                    if (filed.NeedsSorting) await triage.SortAsync(filed.Conversation.Id, null, cancellationToken);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
                {
                    // One bad message must not stop the rest; it stays in the mailbox for David.
                    logger.LogError(ex, "Couldn't file support mail '{Subject}' from {From}.", mail.Subject, mail.FromEmail);
                    // Forget the failed message's unsaved rows, but keep the position settings tracked so the save below still lands.
                    foreach (var entry in identity.ChangeTracker.Entries().Where(e => e.Entity is not PlatformSetting).ToList())
                        entry.State = EntityState.Detached;
                }
            }

            Set(settings, UidValidityKey, batch.Position.UidValidity.ToString(CultureInfo.InvariantCulture), now);
            Set(settings, LastUidKey, batch.Position.LastUid.ToString(CultureInfo.InvariantCulture), now);
            Set(settings, LastReadKey, now.ToString("O"), now);
            Set(settings, FailingSinceKey, "", now);
            Set(settings, ProblemKey, "", now);
            await identity.SaveChangesAsync(cancellationToken);
            await alerts.ApplyAsync([], [MailboxAlertKind], cancellationToken);
            if (batch.Mail.Count > 0) sales.Notify(); // any sorted as sales become leads now
            if (batch.Mail.Count > 0) logger.LogInformation("Support mailbox: {Count} new.", batch.Mail.Count);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private async Task FailedAsync(Dictionary<string, PlatformSetting> settings, Exception ex, DateTimeOffset now, CancellationToken cancellationToken)
    {
        logger.LogWarning(ex, "Couldn't read the support mailbox.");
        var why = ex is TaskCanceledException or TimeoutException ? "Titan didn't answer in time." : ex.Message;
        if (why.Length > PlatformSetting.ValueLength) why = why[..PlatformSetting.ValueLength];
        var since = DateTimeOffset.TryParse(Value(settings, FailingSinceKey), CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) ? s : now;
        Set(settings, FailingSinceKey, since.ToString("O"), now);
        Set(settings, ProblemKey, why, now);
        await identity.SaveChangesAsync(cancellationToken);
        if (now - since >= WarnAfter)
            await alerts.ApplyAsync([new AlertFound(MailboxAlertKind, "support-mailbox", "Support mailbox can't be read",
                $"The app hasn't been able to read support@ since {since.ToOffset(TimeSpan.FromHours(10)):d MMM, h:mm tt} (AEST). {why}", IsCondition: true)],
                [MailboxAlertKind], cancellationToken);
    }

    private async Task PurgeSpamAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var before = now - KeepSpam;
        var gone = await identity.SupportConversations.Where(c => c.Status == SupportStatus.Spam && c.StatusSince < before).ExecuteDeleteAsync(cancellationToken);
        if (gone > 0) logger.LogInformation("Deleted {Count} spam conversations older than 90 days.", gone);
    }

    private static string? Value(Dictionary<string, PlatformSetting> settings, string key) =>
        settings.TryGetValue(key, out var s) && s.Value.Length > 0 ? s.Value : null;

    private void Set(Dictionary<string, PlatformSetting> settings, string key, string value, DateTimeOffset now)
    {
        if (settings.TryGetValue(key, out var s)) s.Set(value, "support mailbox", now);
        else identity.PlatformSettings.Add(settings[key] = new PlatformSetting(key, value, "support mailbox", now));
    }
}

/// <summary>Reads the mailbox every 2 minutes (a minute after start-up), unless dispatching is off (the tests).</summary>
public sealed class SupportCollectorService(IServiceScopeFactory scopes, IOptions<EmailOptions> options, TimeProvider clock, ILogger<SupportCollectorService> logger)
    : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        await Task.Delay(TimeSpan.FromMinutes(1), clock, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SupportCollector>().CollectAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Reading the support mailbox failed; it tries again in 2 minutes.");
            }

            await Task.Delay(Every, clock, stoppingToken);
        }
    }
}
