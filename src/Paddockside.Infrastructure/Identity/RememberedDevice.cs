namespace Paddockside.Infrastructure.Identity;

/// <summary>
/// A computer or phone a member of staff has typed their authenticator code on (David, 1 Dec 2026): for 12 months it signs
/// them in with their password alone. Never for an operator, who always types the code. The browser holds a random token
/// in a cookie; only its hash is kept here. Forgotten when they reset their password, or when they or an admin forget it.
/// </summary>
public sealed class RememberedDevice
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(365);

    public const int LabelLength = 60;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid PersonId { get; init; }

    /// <summary>SHA-256 of the cookie's token, hex.</summary>
    public string TokenHash { get; init; } = "";

    /// <summary>"Windows computer", "iPhone": from the browser, to tell one from another.</summary>
    public string Label { get; init; } = "";

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset LastUsedAt { get; set; }

    public DateTimeOffset? ForgottenAt { get; set; }

    /// <summary>They said it was their own phone when they typed the code: a password-only sign-in keeps it signed in for a week too.</summary>
    public bool KeepSignedIn { get; set; }

    public DateTimeOffset Until => CreatedAt + Lifetime;

    public bool IsLive(DateTimeOffset now) => ForgottenAt is null && now < Until;

    /// <summary>What kind of device, from its User-Agent; never the whole of it.</summary>
    public static string LabelFor(string? userAgent) => userAgent switch
    {
        null or "" => "Device",
        var ua when ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase) || ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("Android", StringComparison.OrdinalIgnoreCase) => StaffDevice.LabelFor(ua),
        var ua when ua.Contains("Windows", StringComparison.OrdinalIgnoreCase) => "Windows computer",
        var ua when ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase) => "Mac",
        var ua when ua.Contains("CrOS", StringComparison.OrdinalIgnoreCase) => "Chromebook",
        var ua when ua.Contains("Linux", StringComparison.OrdinalIgnoreCase) => "Linux computer",
        _ => "Device",
    };
}
