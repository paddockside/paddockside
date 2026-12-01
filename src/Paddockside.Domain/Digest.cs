namespace Paddockside.Domain;

/// <summary>How often a member of staff gets their own summary email (David, 2 Dec 2026).</summary>
public enum DigestFrequency
{
    /// <summary>At every one of the business's times (every 2 hours by default).</summary>
    EveryTime,

    /// <summary>The first time of the day, and the first from 1 pm.</summary>
    TwiceDaily,

    /// <summary>The first time of the day.</summary>
    Daily,

    Off,
}

/// <summary>
/// The summary emails (David, 2 Dec 2026): one to the business's own address with everything new since the last, and one
/// to each member of staff with what's new for them. Sent at set hours, Sydney time; nothing new, no email.
/// </summary>
public static class DigestSchedule
{
    /// <summary>7 am to 7 pm, every 2 hours, every day.</summary>
    public static readonly IReadOnlyList<int> DefaultHours = [7, 9, 11, 13, 15, 17, 19];

    /// <summary>The hour from which the second of a twice-daily email goes.</summary>
    public const int Afternoon = 13;

    /// <summary>"7,9,11": stored on the tenant. Null means the default; empty means the team email is off.</summary>
    public static IReadOnlyList<int> Parse(string? stored) =>
        stored is null ? DefaultHours
        : stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var h) ? h : -1).Where(h => h is >= 0 and <= 23).Distinct().Order().ToList();

    public static string Format(IEnumerable<int> hours)
    {
        var list = hours.Distinct().Order().ToList();
        if (list.Any(h => h is < 0 or > 23)) throw new DomainException("Choose hours of the day, from midnight to 11 pm.");
        return string.Join(',', list);
    }

    /// <summary>Whether someone on <paramref name="frequency"/> gets an email at <paramref name="hour"/>, given the business's hours.</summary>
    public static bool IsTheirs(DigestFrequency frequency, int hour, IReadOnlyList<int> hours) => frequency switch
    {
        DigestFrequency.EveryTime => hours.Contains(hour),
        DigestFrequency.TwiceDaily => hours.Count > 0 && (hour == hours[0] || hour == hours.FirstOrDefault(h => h >= Afternoon, -1)),
        DigestFrequency.Daily => hours.Count > 0 && hour == hours[0],
        _ => false,
    };

    public static string Label(DigestFrequency frequency) => frequency switch
    {
        DigestFrequency.EveryTime => "Every time (every 2 hours)",
        DigestFrequency.TwiceDaily => "Morning and afternoon",
        DigestFrequency.Daily => "Once a day, in the morning",
        _ => "Off",
    };
}

/// <summary>
/// One summary email's turn: the team's (<see cref="Team"/>) or one person's. Each covers from the last one's end to its
/// own, so nothing is listed twice; a turn with nothing new is still kept, and sends nothing.
/// </summary>
public sealed class DigestRun
{
    /// <summary>Stands for the team email, where a person would be.</summary>
    public static readonly Guid Team = Guid.Empty;

    /// <summary>For EF Core materialisation.</summary>
    private DigestRun() { }

    public DigestRun(Guid tenantId, Guid personId, DateTimeOffset slotAt, DateTimeOffset from, DateTimeOffset to)
    {
        (TenantId, PersonId, SlotAt, From, To) = (tenantId, personId, slotAt, from, to);
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public Guid TenantId { get; }

    /// <summary><see cref="Team"/> for the team email.</summary>
    public Guid PersonId { get; }

    /// <summary>The scheduled time it was for (one run per slot).</summary>
    public DateTimeOffset SlotAt { get; }

    public DateTimeOffset From { get; }

    public DateTimeOffset To { get; }

    /// <summary>How many things it listed; 0 when nothing was new and no email went.</summary>
    public int Items { get; private set; }

    public DateTimeOffset? SentAt { get; private set; }

    public void Sent(int items, DateTimeOffset at) => (Items, SentAt) = (items, at);
}

/// <summary>A member of staff's choice of how often they get their own summary email, in one business.</summary>
public sealed class DigestPreference
{
    /// <summary>For EF Core materialisation.</summary>
    private DigestPreference() { }

    public DigestPreference(Guid tenantId, Guid personId, DigestFrequency frequency)
    {
        (TenantId, PersonId, Frequency) = (tenantId, personId, frequency);
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public Guid TenantId { get; }

    public Guid PersonId { get; }

    public DigestFrequency Frequency { get; set; }
}

/// <summary>
/// A message's one-line summary for the summary emails, written once (by AI) and kept, so a message in both the team's
/// email and someone's own is only paid for once. <see cref="Key"/> names the message ("stream:…", "reply:…").
/// </summary>
public sealed class MessageSummary
{
    public const int KeyLength = 80, SummaryLength = 300;

    /// <summary>For EF Core materialisation.</summary>
    private MessageSummary() { }

    public MessageSummary(Guid tenantId, string key, string summary, DateTimeOffset at)
    {
        (TenantId, Key, CreatedAt) = (tenantId, key, at);
        Summary = summary.Length <= SummaryLength ? summary : summary[..SummaryLength];
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public Guid TenantId { get; }

    public string Key { get; } = "";

    public string Summary { get; } = "";

    public DateTimeOffset CreatedAt { get; }
}
