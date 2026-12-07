using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Health;

/// <summary>
/// The numbers an operator sets on the Health page (David, 7 Dec 2026): Postmark's plan (Basic: 10,000 emails a month for US$15,
/// then US$1.80 per 1,000; Postmark has no billing API, so spend is worked out from these), how many days of Twilio balance
/// should be left before warning, and the monthly Azure budget (used once the app can read Azure's costs).
/// </summary>
public sealed record HealthSettings(int PostmarkPlanEmails, decimal PostmarkPlanUsd, decimal PostmarkOverPer1000Usd, int TwilioWarnDays, decimal AzureBudgetAud)
{
    public static readonly HealthSettings Defaults = new(10_000, 15m, 1.80m, 14, 80m);

    private const string PlanEmails = "Postmark.PlanEmails", PlanUsd = "Postmark.PlanUsd", OverUsd = "Postmark.OverPer1000Usd",
        WarnDays = "Twilio.WarnDays", Budget = "Azure.BudgetAud";

    /// <summary>What's wrong with these numbers, or null when they're usable.</summary>
    public string? Problem() =>
        PostmarkPlanEmails is < 1 or > 10_000_000 ? "Postmark's plan needs a number of emails between 1 and 10,000,000."
        : PostmarkPlanUsd is < 0 or > 100_000 ? "Postmark's monthly price looks wrong."
        : PostmarkOverPer1000Usd is < 0 or > 1_000 ? "Postmark's price per 1,000 extra emails looks wrong."
        : TwilioWarnDays is < 1 or > 365 ? "Warn about Twilio's balance between 1 and 365 days ahead."
        : AzureBudgetAud is < 0 or > 1_000_000 ? "The Azure budget looks wrong."
        : null;

    public static async Task<HealthSettings> ReadAsync(PaddocksideIdentityDbContext identity, CancellationToken cancellationToken)
    {
        var rows = await identity.PlatformSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken);
        var d = Defaults;
        return new HealthSettings(
            Number(rows, PlanEmails, d.PostmarkPlanEmails), Number(rows, PlanUsd, d.PostmarkPlanUsd), Number(rows, OverUsd, d.PostmarkOverPer1000Usd),
            Number(rows, WarnDays, d.TwilioWarnDays), Number(rows, Budget, d.AzureBudgetAud));
    }

    public async Task SaveAsync(PaddocksideIdentityDbContext identity, string by, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>
        {
            [PlanEmails] = Text(PostmarkPlanEmails), [PlanUsd] = Text(PostmarkPlanUsd), [OverUsd] = Text(PostmarkOverPer1000Usd),
            [WarnDays] = Text(TwilioWarnDays), [Budget] = Text(AzureBudgetAud),
        };
        var rows = await identity.PlatformSettings.ToDictionaryAsync(s => s.Key, cancellationToken);
        foreach (var (key, value) in values)
        {
            if (rows.TryGetValue(key, out var row)) { if (row.Value != value) row.Set(value, by, at); }
            else identity.PlatformSettings.Add(new PlatformSetting(key, value, by, at));
        }

        await identity.SaveChangesAsync(cancellationToken);
    }

    private static string Text(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static T Number<T>(Dictionary<string, string> rows, string key, T fallback) where T : IParsable<T> =>
        rows.TryGetValue(key, out var text) && T.TryParse(text, CultureInfo.InvariantCulture, out var value) ? value : fallback;
}
