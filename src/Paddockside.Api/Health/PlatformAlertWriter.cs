using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Operators;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Health;

/// <summary>A Paddockside-wide warning a check found. A condition clears itself when the check stops finding it.</summary>
public sealed record AlertFound(string Kind, string Key, string Title, string Detail, bool IsCondition = false);

/// <summary>
/// Writes what the Paddockside-wide checks found (sign-ins, and the services): each warning raised once and emailed once to the
/// operator, conditions cleared when they stop, and the rest left standing under Needs attention until dismissed.
/// </summary>
public sealed class PlatformAlertWriter(PaddocksideIdentityDbContext identity, OperatorMail mail, TimeProvider clock, ILogger<PlatformAlertWriter> logger)
{
    /// <summary>
    /// Records <paramref name="found"/>; clears any standing condition of the <paramref name="ownKinds"/> this check no longer finds.
    /// Returns how many warnings are new.
    /// </summary>
    public async Task<int> ApplyAsync(IReadOnlyList<AlertFound> found, IReadOnlyCollection<string> ownKinds, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var existing = await identity.PlatformAlerts.ToDictionaryAsync(a => a.Key, cancellationToken);
        var raised = new List<PlatformAlert>();
        foreach (var f in found)
        {
            if (existing.TryGetValue(f.Key, out var alert)) alert.Seen(f.Title, f.Detail, now);
            else
            {
                alert = new PlatformAlert(f.Kind, f.Key, f.Title, f.Detail, f.IsCondition, now);
                identity.PlatformAlerts.Add(alert);
                existing[f.Key] = alert;
                raised.Add(alert);
            }
        }

        var keys = found.Select(f => f.Key).ToHashSet();
        foreach (var gone in existing.Values.Where(a => a.IsCondition && a.ClearedAt is null && ownKinds.Contains(a.Kind) && !keys.Contains(a.Key)))
            gone.Clear(now);

        await identity.SaveChangesAsync(cancellationToken);
        if (raised.Count == 0) return 0;

        var subject = raised.Count == 1 ? $"Paddockside warning: {raised[0].Title.ToLowerInvariant()}" : $"Paddockside: {raised.Count} new warnings";
        var body = string.Join("\n\n", raised.Select(r => $"{r.Title}\n{r.Detail}")) + "\n\nSee them in the operator console, under Health.";
        if (await mail.SendAsync(subject, body, "operator-alert", null, null, cancellationToken))
        {
            foreach (var r in raised) r.Emailed(now);
            await identity.SaveChangesAsync(cancellationToken);
        }

        logger.LogWarning("Raised {Count} Paddockside-wide warnings: {Titles}", raised.Count, string.Join("; ", raised.Select(r => r.Title)));
        return raised.Count;
    }
}
