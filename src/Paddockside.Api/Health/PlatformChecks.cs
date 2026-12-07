using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Operators;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Health;

/// <summary>
/// The Paddockside-wide warnings (Health and status, 7 Dec 2026), run with the hourly operator warnings: someone locked out,
/// one internet address failing across many accounts (password spraying), an operator signing in from an address they've
/// never used. Each is raised once, emailed once, and stands under Needs attention until dismissed. Also clears sign-in
/// attempts older than 90 days.
/// </summary>
public sealed class PlatformChecks(PaddocksideIdentityDbContext identity, OperatorMail mail, TimeProvider clock, ILogger<PlatformChecks> logger)
{
    /// <summary>One address failing for this many different accounts within the hour looks like spraying.</summary>
    public const int SprayAccounts = 5;

    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    private sealed record Found(string Kind, string Key, string Title, string Detail);

    public async Task<int> CheckAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var since = now - Window;
        var day = TimeZoneInfo.ConvertTime(now, Sydney).ToString("yyyy-MM-dd");
        var recent = await identity.SignInAttempts.AsNoTracking().Where(a => a.At >= since).ToListAsync(cancellationToken);
        var found = new List<Found>();

        foreach (var locked in recent.Where(a => a.Outcome == SignInOutcome.LockedOut).GroupBy(a => a.PersonId ?? Guid.Empty))
        {
            var who = locked.First().Email ?? "Someone";
            var tries = recent.Count(a => a.PersonId == locked.Key && !a.Succeeded);
            var addresses = recent.Where(a => a.PersonId == locked.Key && !a.Succeeded).Select(a => a.IpAddress).Distinct().Count();
            found.Add(new("LockedOut", $"LockedOut:{locked.Key}:{day}", "Someone was locked out of signing in",
                $"{who} ({Label(locked.First().Kind)}) was locked out for 15 minutes after {tries} wrong tries in the last hour, " +
                $"from {addresses} internet address{(addresses == 1 ? "" : "es")}. If it wasn't them, check their account in Health."));
        }

        foreach (var spray in recent.Where(a => !a.Succeeded && a.IpAddress != null).GroupBy(a => a.IpAddress!))
        {
            var accounts = spray.Select(a => a.Email ?? a.PersonId?.ToString() ?? "").Where(e => e != "").Distinct().Count();
            if (accounts < SprayAccounts) continue;
            found.Add(new("PasswordSpray", $"Spray:{spray.Key}:{day}", "Sign-in guessing from one address",
                $"{spray.Key} tried {accounts} different accounts and failed {spray.Count()} times in the last hour. " +
                "Each try is already limited, and accounts lock after 5 wrong tries; this is a warning that someone is trying."));
        }

        var operatorSignIns = recent.Where(a => a.Kind == SignInKind.Operator && a.Succeeded && a.PersonId != null && a.IpAddress != null).ToList();
        foreach (var signIn in operatorSignIns.GroupBy(a => (a.PersonId!.Value, a.IpAddress!)))
        {
            var (personId, ip) = signIn.Key;
            var first = signIn.Min(a => a.At);
            var history = await identity.SignInAttempts.AsNoTracking()
                .Where(a => a.PersonId == personId && a.Outcome == SignInOutcome.SignedIn && a.At < first)
                .Select(a => a.IpAddress).Distinct().ToListAsync(cancellationToken);
            if (history.Count == 0 || history.Contains(ip)) continue; // their first ever sign-in, or a known address
            found.Add(new("OperatorNewPlace", $"OperatorNewPlace:{personId}:{ip}", "An operator signed in from a new address",
                $"{signIn.First().Email} signed in to the operator console from {ip}, an address not used in the last 90 days. If that wasn't you, " +
                "change the password and authenticator now."));
        }

        var existing = await identity.PlatformAlerts.ToDictionaryAsync(a => a.Key, cancellationToken);
        var raised = new List<PlatformAlert>();
        foreach (var f in found)
        {
            if (existing.TryGetValue(f.Key, out var alert)) alert.Seen(f.Title, f.Detail, now);
            else
            {
                alert = new PlatformAlert(f.Kind, f.Key, f.Title, f.Detail, isCondition: false, now);
                identity.PlatformAlerts.Add(alert);
                raised.Add(alert);
            }
        }

        await identity.SaveChangesAsync(cancellationToken);
        await identity.SignInAttempts.Where(a => a.At < now - SignInAttempt.KeptFor).ExecuteDeleteAsync(cancellationToken);

        if (raised.Count > 0)
        {
            var subject = raised.Count == 1 ? $"Paddockside warning: {raised[0].Title.ToLowerInvariant()}" : $"Paddockside: {raised.Count} new security warnings";
            var body = string.Join("\n\n", raised.Select(r => $"{r.Title}\n{r.Detail}")) + "\n\nSee them in the operator console, under Health.";
            if (await mail.SendAsync(subject, body, "operator-alert", null, null, cancellationToken))
            {
                foreach (var r in raised) r.Emailed(now);
                await identity.SaveChangesAsync(cancellationToken);
            }

            logger.LogWarning("Raised {Count} Paddockside-wide warnings: {Titles}", raised.Count, string.Join("; ", raised.Select(r => r.Title)));
        }

        return raised.Count;
    }

    public static string Label(SignInKind kind) => kind switch
    {
        SignInKind.Staff => "staff",
        SignInKind.Owner => "owner",
        SignInKind.Operator => "operator",
        _ => "no account",
    };
}
