using System.Text.Json;

namespace Paddockside.Domain;

/// <summary>
/// Who was on a list just before it changed (David, 1 Dec 2026): ticked on or off, merged into, imported into, deleted.
/// Undo puts the list back to the newest copy; the last 10 per list are kept, and a deleted list's for 30 days.
/// </summary>
public sealed class ClientListVersion
{
    public const int ChangeLength = 300, Kept = 10;

    public static readonly TimeSpan DeletedKeptFor = TimeSpan.FromDays(30);

    /// <summary>For EF Core materialisation.</summary>
    private ClientListVersion() => (ListName, Change, MembersJson) = (null!, null!, null!);

    public ClientListVersion(ClientList list, IReadOnlyList<ListPlace> before, string change, DateTimeOffset at, bool deleted = false)
    {
        (TenantId, ListId, ListName, At, Deleted) = (list.TenantId, list.Id, list.Name, at, deleted);
        Change = change.Length > ChangeLength ? change[..ChangeLength] : change;
        MembersJson = JsonSerializer.Serialize(before.Select(p => new[] { p.PartyId.ToString(), p.AddedAt.ToString("O") }));
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public Guid TenantId { get; }

    public Guid ListId { get; }

    /// <summary>The list's name at the time, for bringing a deleted list back.</summary>
    public string ListName { get; }

    /// <summary>What was about to happen, as staff would say it: "Added 23 from Prospects".</summary>
    public string Change { get; }

    public DateTimeOffset At { get; }

    /// <summary>The copy kept as the list was deleted.</summary>
    public bool Deleted { get; }

    public string MembersJson { get; }

    public IReadOnlyList<ListPlace> Places() =>
        JsonSerializer.Deserialize<string[][]>(MembersJson)!.Select(p => new ListPlace(Guid.Parse(p[0]), DateTimeOffset.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture))).ToList();
}

/// <summary>Someone on a list, and since when.</summary>
public sealed record ListPlace(Guid PartyId, DateTimeOffset AddedAt);
