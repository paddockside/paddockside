namespace Paddockside.Domain;

/// <summary>What an operator warning is about (David, 4 Dec 2026).</summary>
public enum OperatorAlertKind
{
    /// <summary>On track to send more than the plan's allowance this month.</summary>
    HeadingOver,

    /// <summary>Already past the allowance this month.</summary>
    Over,

    /// <summary>More horses counted than the plan includes.</summary>
    HorsesOverPlan,

    /// <summary>A day's emails far above the business's usual.</summary>
    Spike,

    /// <summary>A mailout with many bounces: the email provider suspends senders near 10%, which would stop every business's email.</summary>
    Bounces,

    /// <summary>Recipients marking emails as spam.</summary>
    Complaints,

    /// <summary>A large mailout mostly to people never emailed before: a bought or stale list (the Spam Act needs their consent).</summary>
    ColdList,

    /// <summary>The business's own sender address was refused by the email provider.</summary>
    SenderRefused,

    /// <summary>A card payment to Paddockside failed (Stripe retries it).</summary>
    PaymentFailed,

    /// <summary>The business cancelled its subscription.</summary>
    Cancelled,

    /// <summary>A free trial in its last week, or over, with no card added; or view only because payment stopped.</summary>
    TrialEnding,

    /// <summary>A business added its card and is paying, or will be when its trial ends.</summary>
    CardAdded,

    /// <summary>A new business signed up online.</summary>
    SignedUp,

    /// <summary>Accepting the terms is switched on and the business's admin hasn't accepted the current version.</summary>
    TermsNotAccepted,

    /// <summary>Emails waiting to go for over an hour.</summary>
    Stuck,
}

/// <summary>
/// A warning for Paddockside's operators about one business (David, 4 Dec 2026): raised by the hourly check, emailed to
/// Paddockside once, shown in the operator console until the check no longer finds it or an operator dismisses it. The
/// <see cref="Key"/> says which occurrence it is ("Over:2026-12"), so the same problem is never raised twice. Counts and
/// figures only: nothing a business has written.
/// </summary>
public sealed class OperatorAlert
{
    public const int KeyLength = 100, TitleLength = 200, DetailLength = 1000;

    /// <summary>For EF Core materialisation.</summary>
    private OperatorAlert() => (Key, Title, Detail) = (null!, null!, null!);

    public OperatorAlert(Guid tenantId, OperatorAlertKind kind, string key, string title, string detail, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > KeyLength) throw new DomainException("An alert needs a short key.");
        TenantId = tenantId;
        Kind = kind;
        Key = key;
        Title = Clip(title, TitleLength);
        Detail = Clip(detail, DetailLength);
        RaisedAt = SeenAt = at;
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public Guid TenantId { get; }

    public OperatorAlertKind Kind { get; }

    public string Key { get; }

    public string Title { get; private set; }

    /// <summary>The figures behind it, in a sentence or two.</summary>
    public string Detail { get; private set; }

    public DateTimeOffset RaisedAt { get; }

    /// <summary>When the check last found it.</summary>
    public DateTimeOffset SeenAt { get; private set; }

    /// <summary>When the check stopped finding it; null while it stands.</summary>
    public DateTimeOffset? ClearedAt { get; private set; }

    public DateTimeOffset? EmailedAt { get; private set; }

    public DateTimeOffset? DismissedAt { get; private set; }

    public string? DismissedBy { get; private set; }

    /// <summary>Still standing, and nobody has dismissed it.</summary>
    public bool NeedsAttention => ClearedAt is null && DismissedAt is null;

    /// <summary>Found again: the latest figures. A cleared alert found again stands again.</summary>
    public void Seen(string title, string detail, DateTimeOffset at) =>
        (Title, Detail, SeenAt, ClearedAt) = (Clip(title, TitleLength), Clip(detail, DetailLength), at, null);

    public void Clear(DateTimeOffset at) => ClearedAt ??= at;

    public void Emailed(DateTimeOffset at) => EmailedAt ??= at;

    public void Dismiss(string by, DateTimeOffset at)
    {
        if (DismissedAt is not null) return;
        (DismissedAt, DismissedBy) = (at, by.Length > 200 ? by[..200] : by);
    }

    private static string Clip(string text, int max) => text.Length > max ? text[..max] : text;
}
