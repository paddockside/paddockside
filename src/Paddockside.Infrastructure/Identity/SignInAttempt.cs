namespace Paddockside.Infrastructure.Identity;

/// <summary>Who was signing in.</summary>
public enum SignInKind
{
    Staff,
    Owner,
    Operator,

    /// <summary>An address nobody has, or a code that matched nobody.</summary>
    Unknown,
}

/// <summary>How they tried.</summary>
public enum SignInMethod
{
    Password,
    Authenticator,
    RecoveryCode,
    Enrolment,
    OwnerCode,
    OwnerLink,
}

public enum SignInOutcome
{
    SignedIn,
    WrongPassword,
    WrongCode,
    UnknownEmail,
    LockedOut,

    /// <summary>The password was right but they're no longer staff anywhere (suspended or removed).</summary>
    NotStaff,

    /// <summary>A link or code that was used up, expired or never existed.</summary>
    Refused,
}

/// <summary>
/// One sign-in attempt, anywhere in Paddockside (Health and status, 7 Dec 2026): staff, owners and operators, signed in or
/// not, so the operator can see guessing, password spraying and an operator signing in from somewhere new. Product-level,
/// like the person. Kept 90 days. Never the password or code typed.
/// </summary>
public sealed class SignInAttempt
{
    public const int EmailLength = 320, IpLength = 64, UserAgentLength = 300;

    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(90);

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public DateTimeOffset At { get; init; }

    public Guid? PersonId { get; init; }

    /// <summary>The address they typed, or the person's address; null when there was none (an owner code).</summary>
    public string? Email { get; init; }

    public SignInKind Kind { get; init; }

    public SignInMethod Method { get; init; }

    public SignInOutcome Outcome { get; init; }

    public string? IpAddress { get; init; }

    public string? UserAgent { get; init; }

    public bool Succeeded => Outcome == SignInOutcome.SignedIn;
}
