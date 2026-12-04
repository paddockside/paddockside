namespace Paddockside.Domain;

/// <summary>Where a business's Stripe subscription stands (David, 4 Dec 2026).</summary>
public enum SubscriptionStatus
{
    /// <summary>Not billed through Stripe: set up by Paddockside, on a quote or invoiced by hand.</summary>
    None,

    /// <summary>In its 30-day free trial; the card is charged when it ends.</summary>
    Trialing,

    Active,

    /// <summary>A payment failed; Stripe is retrying.</summary>
    PastDue,

    Cancelled,
}
