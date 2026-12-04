namespace Paddockside.Infrastructure.Identity;

/// <summary>
/// A person accepting Paddockside's terms (4 Dec 2026): staff accept the Terms of Service and Fair Use Policy and
/// acknowledge the Privacy Policy; owners accept the owners' portal terms. Once per version, kept as the record of it.
/// </summary>
public sealed class LegalAcceptance
{
    /// <summary>What was accepted: staff terms (with fair use and privacy) or the owners' portal terms.</summary>
    public const string Staff = "Staff", Owner = "Owner";

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid PersonId { get; init; }

    public string Document { get; init; } = Staff;

    public string Version { get; init; } = "";

    /// <summary>The business they were signed in to when they accepted.</summary>
    public Guid TenantId { get; init; }

    public DateTimeOffset AcceptedAt { get; init; }

    public string? IpAddress { get; init; }

    public string? UserAgent { get; init; }
}
