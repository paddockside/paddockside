namespace Paddockside.Infrastructure.Identity;

/// <summary>
/// A number an operator sets on the Health page (Health and status, 7 Dec 2026): a service's plan (Postmark's emails and price),
/// a budget, a warning threshold. Key and value; the code knows each key's default, so a missing row means the default.
/// Never a secret: those stay in Key Vault.
/// </summary>
public sealed class PlatformSetting
{
    public const int KeyLength = 80, ValueLength = 200;

    /// <summary>For EF Core materialisation.</summary>
    private PlatformSetting() => (Key, Value) = (null!, null!);

    public PlatformSetting(string key, string value, string by, DateTimeOffset at)
    {
        Key = key;
        Value = value;
        UpdatedBy = by;
        UpdatedAt = at;
    }

    public string Key { get; private set; }

    public string Value { get; private set; }

    public string? UpdatedBy { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void Set(string value, string by, DateTimeOffset at) => (Value, UpdatedBy, UpdatedAt) = (value, by, at);
}

/// <summary>
/// One service's key numbers for one day (Health and status), so the Health page can show a trend and this month against last:
/// Postmark's emails and spend, Twilio's texts, spend and balance, Stripe's subscriptions and monthly revenue. Rewritten through
/// the day; the last reading of a day stands.
/// </summary>
public sealed class ServiceSnapshot
{
    public const int ServiceLength = 20, CurrencyLength = 3;

    /// <summary>For EF Core materialisation.</summary>
    private ServiceSnapshot() => (Service, Currency) = (null!, null!);

    public ServiceSnapshot(string service, DateOnly day) => (Service, Day, Currency) = (service, day, "");

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Service { get; private set; }

    /// <summary>The Sydney day.</summary>
    public DateOnly Day { get; private set; }

    /// <summary>The service's measure so far this month: emails sent, texts sent, live subscriptions.</summary>
    public decimal Usage { get; private set; }

    /// <summary>Spend so far this month (or, for Stripe, monthly recurring revenue).</summary>
    public decimal Spend { get; private set; }

    /// <summary>Money left with the service (Twilio's balance), if it has one.</summary>
    public decimal? Balance { get; private set; }

    public string Currency { get; private set; }

    public DateTimeOffset At { get; private set; }

    public void Record(decimal usage, decimal spend, decimal? balance, string currency, DateTimeOffset at) =>
        (Usage, Spend, Balance, Currency, At) = (usage, spend, balance, currency.Length > CurrencyLength ? currency[..CurrencyLength] : currency, at);
}
