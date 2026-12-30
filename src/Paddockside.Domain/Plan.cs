namespace Paddockside.Domain;

/// <summary>
/// The plans (David, 4 Dec 2026, from the shopfront's pricing): priced by the horses a business manages, every feature in
/// every plan. Paid monthly, or yearly for ten months' price.
/// </summary>
public enum PlanSize
{
    /// <summary>Up to 15 horses.</summary>
    Small,

    /// <summary>16 to 50 horses.</summary>
    Medium,

    /// <summary>51 or more.</summary>
    Large,
}

public enum BillingCycle
{
    Monthly,
    Yearly,
}

/// <summary>One plan's name, horse limit (null: no limit) and prices, in Australian dollars plus GST.</summary>
public sealed record PlanTerms(PlanSize Size, string Name, int? HorseLimit, decimal Monthly, decimal Yearly);

public static class Plans
{
    /// <summary>Emails a month included for every <see cref="HorsesPerBlock"/> horses counted, rounded up.</summary>
    public const int EmailsPerBlock = 5_000, HorsesPerBlock = 15;

    /// <summary>What each 1,000 emails over the allowance cost, AUD plus GST.</summary>
    public const decimal ExtraPerThousand = 5m;

    /// <summary>What each text costs, AUD plus GST (David, 4 Dec 2026).</summary>
    public const decimal TextPrice = 0.15m;

    /// <summary>The free trial every new business starts on, with no card (David, 30 Dec 2026). Nothing is charged during it.</summary>
    public const int TrialDays = 30;

    /// <summary>After a trial ends without a card: days of full use before staff can only look (David, 30 Dec 2026).</summary>
    public const int GraceDays = 7;

    /// <summary>After a payment fails or a plan is cancelled: days of full use before staff can only look (David, 30 Dec 2026).</summary>
    public const int UnpaidGraceDays = 14;

    public static readonly IReadOnlyList<PlanTerms> All =
    [
        new(PlanSize.Small, "Up to 15 horses", 15, 59m, 590m),
        new(PlanSize.Medium, "16 to 50 horses", 50, 89m, 890m),
        new(PlanSize.Large, "51 or more horses", null, 129m, 1_290m),
    ];

    public static PlanTerms Of(PlanSize size) => All.Single(p => p.Size == size);

    /// <summary>The plan that fits this many horses.</summary>
    public static PlanSize For(int horses) => All.First(p => p.HorseLimit is null || horses <= p.HorseLimit).Size;

    /// <summary>The emails a month included for this many counted horses: 5,000 for each 15, rounded up, and never less than 5,000.</summary>
    public static int Allowance(int horses) => Math.Max(1, (horses + HorsesPerBlock - 1) / HorsesPerBlock) * EmailsPerBlock;

    /// <summary>The 1,000s over the allowance, each part of one counting as one.</summary>
    public static int ExtraThousands(int emails, int allowance) => emails <= allowance ? 0 : (emails - allowance + 999) / 1_000;

    /// <summary>What the emails over the allowance cost: $5 for each 1,000 or part of one.</summary>
    public static decimal ExtraCost(int emails, int allowance) =>
        emails <= allowance ? 0m : (emails - allowance + 999) / 1_000 * ExtraPerThousand;
}
