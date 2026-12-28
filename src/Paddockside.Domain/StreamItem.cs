namespace Paddockside.Domain;

public enum StreamItemKind
{
    /// <summary>Data from a source system; can be superseded.</summary>
    Fact,

    /// <summary>Human correspondence; immutable once sent.</summary>
    Message,

    Media,

    /// <summary>Internal note; always <see cref="StreamItemScope.Internal"/>.</summary>
    Note,
}

/// <summary>
/// Who an item is for. Because access follows the current interest rather than dates, scope carries all the
/// confidentiality (ownership-model.md §3).
/// </summary>
public enum StreamItemScope
{
    /// <summary>Staff only.</summary>
    Internal,

    /// <summary>Anyone with a live interest, now and in future.</summary>
    Owners,

    /// <summary>Only parties who held an interest on the item's date — never later owners (D9).</summary>
    OwnersAtTheTime,

    /// <summary>An explicit list of parties.</summary>
    NamedParties,

    /// <summary>Trainer plus staff. Owners never see it (D12).</summary>
    Trainer,
}

public enum StreamItemDirection
{
    Inbound,
    Outbound,
    Internal,
}

/// <summary>
/// One line in a horse's stream (data-model.md §2). Always anchored to a horse; the event is optional, so an
/// item that cannot be placed confidently is parked on the horse's timeline instead.
/// </summary>
public sealed class StreamItem
{
    /// <summary>For EF Core materialisation.</summary>
    private StreamItem() => (Body, NamedPartyIds) = (null!, null!);

    public StreamItem(
        Horse horse,
        Event? @event,
        StreamItemKind kind,
        StreamItemScope scope,
        StreamItemDirection direction,
        DateTimeOffset occurredAt,
        string body,
        Guid? authorPartyId = null,
        IEnumerable<Guid>? namedPartyIds = null,
        string? stepCode = null,
        DateTimeOffset? recordedAt = null)
    {
        if (@event is not null && @event.HorseId != horse.Id)
            throw new DomainException("A stream item's event must belong to the same horse.");
        if (kind == StreamItemKind.Note && scope != StreamItemScope.Internal)
            throw new DomainException("A note is internal.");

        var named = namedPartyIds?.ToHashSet() ?? [];
        if (scope == StreamItemScope.NamedParties && named.Count == 0)
            throw new DomainException("A named-parties item must name at least one party.");
        if (scope != StreamItemScope.NamedParties && named.Count > 0)
            throw new DomainException("Only a named-parties item can name parties.");

        TenantId = horse.TenantId;
        HorseId = horse.Id;
        EventId = @event?.Id;
        Kind = kind;
        Scope = scope;
        Direction = direction;
        OccurredAt = occurredAt;
        RecordedAt = recordedAt ?? DateTimeOffset.UtcNow;
        Body = body;
        AuthorPartyId = authorPartyId;
        NamedPartyIds = named;
        StepCode = stepCode;
    }

    public Guid Id { get; } = Guid.CreateVersion7();

    public Guid TenantId { get; }

    public Guid HorseId { get; }

    public Guid? EventId { get; private set; }

    /// <summary>
    /// Mail parked on the horse (no event was open, or more than one) is put on the event it belongs to (David, 16 Nov 2026:
    /// "sort them on the horse page"). Its replies come with it. Nothing is sent.
    /// </summary>
    public void PlaceOn(Event @event)
    {
        if (@event.HorseId != HorseId) throw new DomainException("That event is on another horse.");
        if (EventId is not null) throw new DomainException("This is already on an event.");
        EventId = @event.Id;
    }

    public StreamItemKind Kind { get; }

    public StreamItemScope Scope { get; }

    public StreamItemDirection Direction { get; }

    /// <summary>When it happened; the date "owners at the time" is judged against.</summary>
    public DateTimeOffset OccurredAt { get; }

    public DateTimeOffset RecordedAt { get; }

    public string Body { get; }

    /// <summary>The body with its formatting (bold, lists, hidden links), already cleaned by the app; null for plain text (David, 20 Dec 2026).</summary>
    public string? BodyHtml { get; private set; }

    /// <summary>Keeps the cleaned formatted copy beside the plain body; blank removes it.</summary>
    public void SetFormatted(string? html) => BodyHtml = string.IsNullOrWhiteSpace(html) ? null : html.Trim();

    public Guid? AuthorPartyId { get; private set; }

    /// <summary>An email from someone not known when it came in, now known (staff tagged them as the horse's trainer, say).</summary>
    public void AttributeTo(Party party)
    {
        if (party.TenantId != TenantId) throw new DomainException("That person belongs to another business.");
        if (Direction != StreamItemDirection.Inbound) throw new DomainException("Only something that came in has a sender to fill in.");
        if (AuthorPartyId is { } known && known != party.Id) throw new DomainException("This already came from someone else.");
        AuthorPartyId = party.Id;
    }

    public IReadOnlySet<Guid> NamedPartyIds { get; }

    /// <summary>The expected step this item satisfies, if any.</summary>
    public string? StepCode { get; private set; }

    /// <summary>
    /// Files the item under a step of its event afterwards, or under none (David, 9 Nov 2026: "find the correct one from
    /// the trainer and allocate it to the step, without sending again"). It changes where the item counts; nothing is sent.
    /// </summary>
    public void SetStep(Event @event, string? stepCode)
    {
        if (EventId != @event.Id) throw new DomainException("That item isn't on this event.");
        if (stepCode is not null && EventTypes.Find(@event.EventType).Steps.All(s => s.Code != stepCode))
            throw new DomainException("That step is not part of this event.");
        StepCode = stepCode;
    }

    /// <summary>A short heading: a fact's label ("Acceptance") or a message's subject.</summary>
    public string? Title { get; private set; }

    /// <summary>Who wrote it, as shown at the time; staff are people, not parties, so the name is kept here.</summary>
    public string? AuthorName { get; private set; }

    /// <summary>Facts: the source system ("Racing NSW").</summary>
    public string? Source { get; private set; }

    /// <summary>Facts: the structured values.</summary>
    public IReadOnlyList<FactField> Fields { get; private set; } = [];

    /// <summary>Facts: the earlier version this one corrects. Corrections supersede, never overwrite (data-model.md §3).</summary>
    public Guid? SupersedesId { get; private set; }

    /// <summary>Facts: why the source corrected it, when it says.</summary>
    public string? CorrectionNote { get; private set; }

    /// <summary>Replies: the message this answers.</summary>
    public Guid? InReplyToId { get; private set; }

    /// <summary>
    /// Staff said a client's message needs no reply ("thanks!"), so it stops waiting for one (David, 1 Dec 2026). A message is
    /// otherwise answered by anything staff send on its event that reaches the client afterwards.
    /// </summary>
    public DateTimeOffset? NoReplyNeededAt { get; private set; }

    /// <summary>Who said so, as shown at the time (from 29 Dec 2026; earlier ones have none).</summary>
    public string? NoReplyNeededBy { get; private set; }

    public void NoReplyNeeded(DateTimeOffset at, string? by = null)
    {
        if (Kind != StreamItemKind.Message || Direction != StreamItemDirection.Inbound) throw new DomainException("Only a message that came in can be set aside.");
        if (NoReplyNeededAt is not null) return;
        (NoReplyNeededAt, NoReplyNeededBy) = (at, by);
    }

    /// <summary>Set aside by mistake: it waits for a reply again (David, 29 Dec 2026).</summary>
    public void WaitAgain() => (NoReplyNeededAt, NoReplyNeededBy) = (null, null);

    /// <summary>How it arrived or went: email, text message, portal.</summary>
    public string? Channel { get; private set; }

    /// <summary>
    /// The member of staff who sent it (from 2 Dec 2026; earlier ones have none), so a client's reply to it is in their
    /// own summary email.
    /// </summary>
    public Guid? SentByPersonId { get; private set; }

    public StreamItem SentBy(Guid? personId)
    {
        if (Direction == StreamItemDirection.Outbound || Kind == StreamItemKind.Fact) SentByPersonId ??= personId;
        return this;
    }

    /// <summary>
    /// What can be sent to owners, each with their own reply address: our messages and media, and facts staff tell
    /// them about. A reply to any of these threads under it, so it reaches staff in place.
    /// </summary>
    public bool IsSentToOwners => Kind == StreamItemKind.Fact || (Kind is StreamItemKind.Message or StreamItemKind.Media && Direction == StreamItemDirection.Outbound);

    /// <summary>A question owners answer with buttons (a count, yes or no, a choice); outbound messages only.</summary>
    public MessagePrompt? Prompt { get; private set; }

    /// <summary>Data from a source system, shown as a structured card.</summary>
    public static StreamItem Fact(
        Horse horse,
        Event? @event,
        string label,
        string source,
        IEnumerable<FactField> fields,
        DateTimeOffset receivedAt,
        StreamItemScope scope = StreamItemScope.Owners,
        string? stepCode = null)
    {
        var fieldList = fields.ToList();
        if (fieldList.Count == 0) throw new DomainException("A fact needs at least one field.");
        return NewFact(horse, @event, label, source, fieldList, receivedAt, scope, stepCode, FieldLines(fieldList));
    }

    /// <summary>The fact in words, so an email or text about it reads properly: "Barrier: 9", one per line.</summary>
    private static string FieldLines(IEnumerable<FactField> fields) => string.Join('\n', fields.Select(f => $"{f.Label}: {f.Value}"));

    private static StreamItem NewFact(Horse horse, Event? @event, string label, string source, List<FactField> fields, DateTimeOffset receivedAt,
        StreamItemScope scope, string? stepCode, string body) =>
        new(horse, @event, StreamItemKind.Fact, scope, StreamItemDirection.Inbound, receivedAt, body, stepCode: stepCode)
        {
            Title = label,
            Source = source,
            Fields = fields,
        };

    /// <summary>
    /// A corrected version of this fact from its source. Returns a new item that supersedes this one; this item is
    /// kept unchanged so the history stays answerable.
    /// </summary>
    public StreamItem Correct(Horse horse, Event? @event, IEnumerable<FactField> fields, DateTimeOffset receivedAt, string? note = null)
    {
        if (Kind != StreamItemKind.Fact) throw new DomainException("Only a fact can be corrected.");
        if (horse.Id != HorseId || @event?.Id != EventId) throw new DomainException("A correction stays on the fact's own horse and event.");

        var list = fields.ToList();
        var changes = list
            .Select(f => (f.Label, Was: Fields.FirstOrDefault(old => old.Label == f.Label)?.Value, Now: f.Value))
            .Where(c => c.Was != c.Now)
            .Select(c => c.Was is null ? $"{c.Label.ToLowerInvariant()} {c.Now}" : $"{c.Label.ToLowerInvariant()} {c.Was} → {c.Now}")
            .ToList();
        if (changes.Count == 0) throw new DomainException("Nothing has changed: change a value to correct it.");

        if (list.Count == 0) throw new DomainException("A fact needs at least one field.");
        var why = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        // Said first, so an email or text about the correction leads with what changed.
        var body = $"Corrected: {string.Join(", ", changes)}{(why is null ? "" : $" ({why})")}.\n{FieldLines(list)}";
        var corrected = NewFact(horse, @event, Title!, Source!, list, receivedAt, Scope, StepCode, body);
        corrected.SupersedesId = Id;
        corrected.CorrectionNote = why;
        return corrected;
    }

    /// <summary>An outbound message from staff to one audience class.</summary>
    public static StreamItem Message(
        Horse horse,
        Event? @event,
        string? subject,
        string body,
        StreamItemScope scope,
        DateTimeOffset sentAt,
        string authorName,
        IEnumerable<Guid>? namedPartyIds = null,
        string? stepCode = null,
        MessagePrompt? prompt = null)
    {
        if (string.IsNullOrWhiteSpace(body) && prompt is null) throw new DomainException("A message needs a body."); // a question alone is enough
        if (scope == StreamItemScope.Internal) throw new DomainException("An internal item is a note, not a message.");
        return new StreamItem(horse, @event, StreamItemKind.Message, scope, StreamItemDirection.Outbound, sentAt, body, namedPartyIds: namedPartyIds, stepCode: stepCode)
        {
            Title = subject,
            AuthorName = authorName,
            Prompt = prompt,
        };
    }

    /// <summary>
    /// A reply to this message. A reply from a party is visible to that party and staff only — owners never see
    /// one another's replies (identity-access.md §5.1); a reply from nobody known stays internal.
    /// </summary>
    public StreamItem Reply(Horse horse, Event? @event, string authorName, Guid? authorPartyId, string channel, string body, DateTimeOffset receivedAt)
    {
        if (!(Kind == StreamItemKind.Message || IsSentToOwners) || InReplyToId is not null)
            throw new DomainException("Replies thread onto a message, or something owners were sent, not onto another reply.");
        if (horse.Id != HorseId || @event?.Id != EventId) throw new DomainException("A reply stays on the message's own horse and event.");

        var scope = authorPartyId is null ? StreamItemScope.Internal : StreamItemScope.NamedParties;
        return new StreamItem(horse, @event, StreamItemKind.Message, scope, StreamItemDirection.Inbound, receivedAt, body,
            authorPartyId: authorPartyId, namedPartyIds: authorPartyId is { } id ? [id] : null)
        {
            AuthorName = authorName,
            InReplyToId = Id,
            Channel = channel,
        };
    }

    /// <summary>
    /// Correspondence that arrived on its own rather than as a reply, e.g. a trainer writing to the horse's inbox.
    /// Staff only until staff choose to share it: an inbound email has not been checked for what owners may see.
    /// </summary>
    public static StreamItem Inbound(Horse horse, Event? @event, string? subject, string body, string authorName, Guid? authorPartyId, string channel, DateTimeOffset receivedAt)
    {
        if (string.IsNullOrWhiteSpace(body) && string.IsNullOrWhiteSpace(subject)) throw new DomainException("An inbound message needs a subject or a body.");
        return new StreamItem(horse, @event, StreamItemKind.Message, StreamItemScope.Internal, StreamItemDirection.Inbound, receivedAt, body, authorPartyId)
        {
            Title = subject,
            AuthorName = authorName,
            Channel = channel,
        };
    }

    /// <summary>
    /// An owner writing to staff from the portal ("Contact {tenant}", design-system.md §2.0 "help is a person"): it
    /// lands in the horse's stream like any other message, seen by staff and that owner only.
    /// </summary>
    public static StreamItem FromOwner(Horse horse, Event? @event, Party party, string body, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(body)) throw new DomainException("Write your message first.");
        if (party.TenantId != horse.TenantId) throw new DomainException("The owner and horse must belong to the same tenant.");
        return new StreamItem(horse, @event, StreamItemKind.Message, StreamItemScope.NamedParties, StreamItemDirection.Inbound, at, body.Trim(),
            authorPartyId: party.Id, namedPartyIds: [party.Id], recordedAt: at)
        {
            AuthorName = party.DisplayName,
            Channel = "Portal",
        };
    }

    /// <summary>A staff-only note.</summary>
    /// <summary>
    /// Photos, a video or a voice note staff add (data-model.md MEDIA_ASSET), with an optional caption. Shared with
    /// owners or kept for staff; its assets are added alongside it and seen by exactly who may see it.
    /// </summary>
    public static StreamItem Media(Horse horse, Event? @event, string? title, string? caption, StreamItemScope scope, DateTimeOffset at, string authorName,
        IEnumerable<Guid>? namedPartyIds = null, string? stepCode = null)
    {
        if (scope == StreamItemScope.Trainer) throw new DomainException("Media is for owners or the team, not the trainer.");
        var direction = scope == StreamItemScope.Internal ? StreamItemDirection.Internal : StreamItemDirection.Outbound;
        return new StreamItem(horse, @event, StreamItemKind.Media, scope, direction, at, caption?.Trim() ?? "", namedPartyIds: namedPartyIds, stepCode: stepCode)
        {
            Title = title,
            AuthorName = authorName,
        };
    }

    public static StreamItem Note(Horse horse, Event? @event, string body, DateTimeOffset at, string authorName, string? stepCode = null)
    {
        if (string.IsNullOrWhiteSpace(body)) throw new DomainException("A note needs a body.");
        return new StreamItem(horse, @event, StreamItemKind.Note, StreamItemScope.Internal, StreamItemDirection.Internal, at, body, stepCode: stepCode)
        {
            AuthorName = authorName,
        };
    }
}

/// <summary>One labelled value on a fact ("Barrier", "9").</summary>
public sealed record FactField(string Label, string Value);
