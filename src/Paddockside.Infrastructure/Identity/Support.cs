namespace Paddockside.Infrastructure.Identity;

/// <summary>Where a support conversation stands (support inbox, David, 8 Dec 2026).</summary>
public enum SupportStatus
{
    /// <summary>Simple: the AI wrote a draft that waits for an operator's Send.</summary>
    DraftReady,

    /// <summary>Needs an operator: not simple, not sorted, or reopened.</summary>
    NeedsYou,

    /// <summary>Answered; waiting on the customer.</summary>
    Waiting,

    Closed,

    Spam,

    /// <summary>Paddockside's own mail (operator warnings): read and close, never sorted or answered.</summary>
    Notice,
}

public enum SupportSource
{
    Email,
    Website,
    App,
    Notice,
}

public enum SupportKind
{
    Sales,
    HowTo,
    Account,
    Billing,
    Problem,
    Feedback,
    Spam,
    Other,
}

/// <summary>
/// One support conversation in Paddockside's own inbox: email to support@, a website enquiry, a staff member's help request,
/// or one of Paddockside's own warnings. Platform data: never any business's, never counted against a plan.
/// </summary>
public sealed class SupportConversation
{
    public const int SubjectLength = 300, NameLength = 200, EmailLength = 320, SummaryLength = 400, ReasonLength = 600, DetailsLength = 2000;

    /// <summary>For EF Core materialisation.</summary>
    private SupportConversation() => (Subject, FromName, FromEmail) = (null!, null!, null!);

    public SupportConversation(SupportSource source, string subject, string fromName, string fromEmail, DateTimeOffset at)
    {
        Source = source;
        Subject = Cap(string.IsNullOrWhiteSpace(subject) ? "(no subject)" : subject.Trim(), SubjectLength);
        FromName = Cap(fromName.Trim(), NameLength);
        FromEmail = Cap(fromEmail.Trim(), EmailLength);
        Created = LastMessageAt = StatusSince = at;
        Status = source == SupportSource.Notice ? SupportStatus.Notice : SupportStatus.NeedsYou;
    }

    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>The number in subjects, "[Paddockside #1042]": from a database sequence starting at 1001.</summary>
    public int Number { get; private set; }

    public string Subject { get; private set; }

    public string FromName { get; private set; }

    public string FromEmail { get; private set; }

    public SupportSource Source { get; private set; }

    /// <summary>The business, when the sender is known staff (or the help came from inside the app).</summary>
    public Guid? TenantId { get; private set; }

    public string? TenantName { get; private set; }

    public Guid? PersonId { get; private set; }

    public SupportStatus Status { get; private set; }

    public SupportKind? Kind { get; private set; }

    public bool Urgent { get; private set; }

    /// <summary>The AI's one line.</summary>
    public string? Summary { get; private set; }

    /// <summary>Why the AI judged it simple or not (or why it isn't sorted).</summary>
    public string? Reason { get; private set; }

    public string? Draft { get; private set; }

    /// <summary>A website enquiry's form details (business, phone, horses), shown at the top.</summary>
    public string? Details { get; private set; }

    /// <summary>The sales lead this enquiry belongs to (30 Dec 2026); a lead can have several conversations.</summary>
    public Guid? LeadId { get; private set; }

    public void ForLead(Guid leadId) => LeadId = leadId;

    public DateTimeOffset Created { get; private set; }

    public DateTimeOffset LastMessageAt { get; private set; }

    /// <summary>When the status last changed: how long it has waited on an operator; spam's age.</summary>
    public DateTimeOffset StatusSince { get; private set; }

    public List<SupportMessage> Messages { get; private set; } = [];

    public void From(Guid? tenantId, string? tenantName, Guid? personId) =>
        (TenantId, TenantName, PersonId) = (tenantId, tenantName is null ? null : Cap(tenantName, NameLength), personId);

    public void SetDetails(string? details) => Details = details is null ? null : Cap(details, DetailsLength);

    public void Add(SupportMessage message)
    {
        Messages.Add(message);
        if (message.At > LastMessageAt) LastMessageAt = message.At;
    }

    /// <summary>The AI's sort: a draft only when it judged the message simple; spam goes to Spam.</summary>
    public void Sorted(SupportKind kind, bool urgent, string summary, string reason, string? draft, DateTimeOffset at)
    {
        (Kind, Urgent, Summary, Reason) = (kind, urgent, Cap(summary.Trim(), SummaryLength), Cap(reason.Trim(), ReasonLength));
        Draft = kind == SupportKind.Spam || string.IsNullOrWhiteSpace(draft) ? null : draft.Trim();
        Move(kind == SupportKind.Spam ? SupportStatus.Spam : Draft is null ? SupportStatus.NeedsYou : SupportStatus.DraftReady, at);
    }

    public const string NotSortedReason = "Not sorted: the AI didn't answer";

    public void NotSorted(DateTimeOffset at)
    {
        Reason = NotSortedReason;
        Move(SupportStatus.NeedsYou, at);
    }

    /// <summary>A reply went out: the draft is used up and it waits on them.</summary>
    public void Sent(DateTimeOffset at)
    {
        Draft = null;
        Move(SupportStatus.Waiting, at);
    }

    public void SetDraft(string text) => Draft = string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    public void DiscardDraft(DateTimeOffset at)
    {
        Draft = null;
        if (Status == SupportStatus.DraftReady) Move(SupportStatus.NeedsYou, at);
    }

    public void Close(DateTimeOffset at) => Move(SupportStatus.Closed, at);

    public void Reopen(DateTimeOffset at) => Move(Draft is null ? SupportStatus.NeedsYou : SupportStatus.DraftReady, at);

    public void MarkSpam(DateTimeOffset at)
    {
        Draft = null;
        Move(SupportStatus.Spam, at);
    }

    private void Move(SupportStatus status, DateTimeOffset at)
    {
        if (Status != status) StatusSince = at;
        Status = status;
    }

    internal static string Cap(string value, int length) => value.Length > length ? value[..length] : value;
}

/// <summary>One message in a support conversation, in or out. Attachments are names only: the files stay in the mailbox.</summary>
public sealed class SupportMessage
{
    public const int TextLength = 20_000, MessageIdLength = 300, ReferencesLength = 2000, AttachmentsLength = 1000;

    /// <summary>For EF Core materialisation.</summary>
    private SupportMessage() => (FromName, FromEmail, Text, AttachmentNames) = (null!, null!, null!, null!);

    public SupportMessage(bool outgoing, string fromName, string fromEmail, string text, DateTimeOffset at, string? messageId = null, string? inReplyTo = null,
        string? references = null, IEnumerable<string>? attachments = null, string? sentBy = null)
    {
        Outgoing = outgoing;
        FromName = SupportConversation.Cap(fromName.Trim(), SupportConversation.NameLength);
        FromEmail = SupportConversation.Cap(fromEmail.Trim(), SupportConversation.EmailLength);
        Text = SupportConversation.Cap(text, TextLength);
        At = at;
        MessageId = string.IsNullOrWhiteSpace(messageId) ? null : SupportConversation.Cap(messageId.Trim(), MessageIdLength);
        InReplyTo = string.IsNullOrWhiteSpace(inReplyTo) ? null : SupportConversation.Cap(inReplyTo.Trim(), MessageIdLength);
        References = string.IsNullOrWhiteSpace(references) ? null : SupportConversation.Cap(references.Trim(), ReferencesLength);
        AttachmentNames = SupportConversation.Cap(string.Join(", ", attachments ?? []), AttachmentsLength);
        SentBy = sentBy;
    }

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid ConversationId { get; private set; }

    public bool Outgoing { get; private set; }

    public string FromName { get; private set; }

    public string FromEmail { get; private set; }

    public string Text { get; private set; }

    /// <summary>An operator's reply with its formatting, already cleaned; null for plain text and for incoming mail.</summary>
    public string? TextHtml { get; private set; }

    public const int HtmlLength = 80_000;

    /// <summary>Keeps the cleaned formatted copy beside the plain text; blank removes it, too long is cut (as Text is).</summary>
    public void SetFormatted(string? html) => TextHtml = string.IsNullOrWhiteSpace(html) || html.Length > HtmlLength ? null : html.Trim();

    /// <summary>The email's Message-ID: how the same email is never filed twice, and how a reply finds its conversation.</summary>
    public string? MessageId { get; private set; }

    public string? InReplyTo { get; private set; }

    public string? References { get; private set; }

    /// <summary>Comma-joined attachment names.</summary>
    public string AttachmentNames { get; private set; }

    public DateTimeOffset At { get; private set; }

    /// <summary>The operator who sent an outgoing reply.</summary>
    public string? SentBy { get; private set; }
}

/// <summary>The facts the AI answers from, edited on the Support page. One row; none means the built-in starting text.</summary>
public sealed class SupportFactSheet
{
    /// <summary>For EF Core materialisation.</summary>
    private SupportFactSheet() => Text = null!;

    public SupportFactSheet(string text, string by, DateTimeOffset at) => (Text, UpdatedBy, UpdatedAt) = (text, by, at);

    public int Id { get; init; } = 1;

    public string Text { get; private set; }

    public string? UpdatedBy { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public void Set(string text, string by, DateTimeOffset at) => (Text, UpdatedBy, UpdatedAt) = (text, by, at);
}
