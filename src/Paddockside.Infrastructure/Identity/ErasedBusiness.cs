namespace Paddockside.Infrastructure.Identity;

/// <summary>
/// All that's kept of a business that has left (David, 31 Dec 2026): its name, the dates, and who closed it. Written when
/// erasing starts, so an erase that is interrupted carries on.
/// </summary>
public sealed class ErasedBusiness
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid TenantId { get; init; }

    public required string Name { get; init; }

    /// <summary>Its short name in reply addresses, never given to another business.</summary>
    public required string Slug { get; init; }

    public DateTimeOffset ClosedAt { get; init; }

    public required string ClosedBy { get; init; }

    /// <summary>When everything was gone; null while erasing.</summary>
    public DateTimeOffset? ErasedAt { get; set; }
}
