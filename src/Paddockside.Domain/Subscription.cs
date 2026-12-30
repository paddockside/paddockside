namespace Paddockside.Domain;

/// <summary>Where a business's Stripe subscription stands (David, 4 Dec 2026).</summary>
public enum SubscriptionStatus
{
    /// <summary>Not billed through Stripe: set up by Paddockside, on a quote or invoiced by hand.</summary>
    None,

    /// <summary>In its free trial. With a card added it's charged when the trial ends; without one, see <see cref="Tenant.ViewOnlyFrom"/>.</summary>
    Trialing,

    Active,

    /// <summary>A payment failed; Stripe is retrying.</summary>
    PastDue,

    Cancelled,
}

/// <summary>How far the reminders about a trial ending without a card have got (David, 30 Dec 2026), in order.</summary>
public enum TrialReminder
{
    None,

    /// <summary>A week to go.</summary>
    WeekLeft,

    /// <summary>The trial has ended; a week's grace.</summary>
    Ended,

    /// <summary>Now view only.</summary>
    ViewOnly,
}
