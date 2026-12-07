namespace Paddockside.Infrastructure.Identity;

/// <summary>
/// A warning about Paddockside itself rather than one business (Health and status, 7 Dec 2026): sign-in guessing, password
/// spraying, an operator signing in from somewhere new, and later the services (Postmark, Azure, Twilio, Stripe). Works like
/// the businesses' operator warnings: raised once by a check, emailed once, shown under Needs attention until the check stops
/// finding it (a condition) or an operator dismisses it (an event). <see cref="Key"/> names the occurrence so it is never
/// raised twice.
/// </summary>
public sealed class PlatformAlert
{
    public const int KindLength = 40, KeyLength = 150, TitleLength = 200, DetailLength = 1000;

    /// <summary>For EF Core materialisation.</summary>
    private PlatformAlert() => (Kind, Key, Title, Detail) = (null!, null!, null!, null!);

    public PlatformAlert(string kind, string key, string title, string detail, bool isCondition, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("An alert needs a key.", nameof(key));
        Kind = Clip(kind, KindLength);
        Key = Clip(key, KeyLength);
        Title = Clip(title, TitleLength);
        Detail = Clip(detail, DetailLength);
        IsCondition = isCondition;
        RaisedAt = SeenAt = at;
    }

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public string Kind { get; private set; }

    public string Key { get; private set; }

    public string Title { get; private set; }

    public string Detail { get; private set; }

    /// <summary>Clears itself when the check stops finding it; otherwise it stands until dismissed.</summary>
    public bool IsCondition { get; private set; }

    public DateTimeOffset RaisedAt { get; private set; }

    public DateTimeOffset SeenAt { get; private set; }

    public DateTimeOffset? ClearedAt { get; private set; }

    public DateTimeOffset? EmailedAt { get; private set; }

    public DateTimeOffset? DismissedAt { get; private set; }

    public string? DismissedBy { get; private set; }

    public bool NeedsAttention => ClearedAt is null && DismissedAt is null;

    public void Seen(string title, string detail, DateTimeOffset at) =>
        (Title, Detail, SeenAt, ClearedAt) = (Clip(title, TitleLength), Clip(detail, DetailLength), at, null);

    public void Clear(DateTimeOffset at) => ClearedAt ??= at;

    public void Emailed(DateTimeOffset at) => EmailedAt ??= at;

    public void Dismiss(string by, DateTimeOffset at)
    {
        if (DismissedAt is not null) return;
        (DismissedAt, DismissedBy) = (at, Clip(by, 200));
    }

    private static string Clip(string text, int max) => text.Length > max ? text[..max] : text;
}
