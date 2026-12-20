namespace Paddockside.Web.Services;

/// <summary>
/// People ticked on the Clients page and sent on to a new mailout ("Email these"), or the people who didn't open a mailout
/// with its words to start from ("Email the ones who didn't open", 3 Dec 2026): carried between the two pages, then taken,
/// so they're only used once.
/// </summary>
public sealed class MailoutSelection
{
    private List<(Guid Id, string Name)> _people = [];
    private (string Subject, string Body, string? BodyHtml)? _draft;

    public void Set(IEnumerable<(Guid Id, string Name)> people, (string Subject, string Body, string? BodyHtml)? draft = null) => (_people, _draft) = (people.ToList(), draft);

    public List<(Guid Id, string Name)> Take()
    {
        var people = _people;
        _people = [];
        return people;
    }

    /// <summary>The words to start from, if they came with the people; taken once.</summary>
    public (string Subject, string Body, string? BodyHtml)? TakeDraft()
    {
        var draft = _draft;
        _draft = null;
        return draft;
    }
}
