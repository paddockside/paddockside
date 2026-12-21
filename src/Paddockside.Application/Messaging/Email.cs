namespace Paddockside.Application.Messaging;

/// <summary>One email to one recipient (at one address, or their main and backup addresses together), fully rendered.</summary>
/// <param name="Metadata">Echoed back by the provider's webhooks, so events find their delivery directly.</param>
public sealed record OutboundEmail(
    string FromAddress,
    string FromName,
    string ToAddress,
    string ToName,
    string ReplyTo,
    string Subject,
    string HtmlBody,
    string TextBody,
    IReadOnlyDictionary<string, string> Metadata,
    bool TrackOpens = true,
    bool Broadcast = false,
    IReadOnlyDictionary<string, string>? Headers = null,
    IReadOnlyList<EmailAttachment>? Attachments = null,
    string? ReplyToName = null,
    IReadOnlyList<string>? AlsoTo = null)
{
    /// <summary>Every address it goes to: the main one, then any backup (a client's second address).</summary>
    public IReadOnlyList<string> AllTo => [ToAddress, .. AlsoTo ?? []];
}

/// <summary>A file sent with an email (a mailout's share offer PDF).</summary>
public sealed record EmailAttachment(string Name, string ContentType, byte[] Content);

/// <summary>
/// Who an email says it is from while the tenant sends through Paddockside's domain (not yet its own: TenantMailer), so the name says both:
/// "Laurel Oak Bloodstock via Paddockside". A tenant's name alone on another organisation's domain is the pattern
/// phishing filters look for (Microsoft scored our invitations "high confidence phish" for it).
/// </summary>
public static class Senders
{
    public const string Product = "Paddockside";

    public static string For(string? tenantName) =>
        string.IsNullOrWhiteSpace(tenantName) || tenantName == Product ? Product : $"{tenantName} via {Product}";
}

/// <summary>What the provider said. A permanent failure will never succeed on retry (e.g. an inactive address).</summary>
/// <param name="SenderRefused">It was the From address that was refused (its domain isn't verified), not the recipient's.</param>
public sealed record EmailSendResult(bool Accepted, string? ProviderMessageId, bool PermanentFailure, string? Error, bool SenderRefused = false)
{
    public static EmailSendResult Sent(string providerMessageId) => new(true, providerMessageId, false, null);

    public static EmailSendResult Failed(string error, bool permanent) => new(false, null, permanent, error);
}

/// <summary>Sends email through the provider (Postmark). Never throws for provider errors; reports them.</summary>
public interface IEmailSender
{
    /// <summary>False when no provider credentials are configured: nothing can be sent.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Whether promotional email (a mailout) can be sent: it needs the provider's broadcast stream, kept apart from
    /// owner updates so a complaint about a newsletter never puts the updates at risk.
    /// </summary>
    bool CanBroadcast { get; }

    Task<EmailSendResult> SendAsync(OutboundEmail email, CancellationToken cancellationToken);
}

/// <summary>Sending identity and reply routing (messaging-channels.md §2.1–§2.2). Section "Email".</summary>
public sealed class EmailOptions
{
    public const string Section = "Email";

    /// <summary>The From address; the tenant's name is the display name.</summary>
    public string FromAddress { get; set; } = "updates@mail.paddockside.com.au";

    /// <summary>Replies go to <c>r-{token}@{tenant slug}.{InboundDomain}</c>.</summary>
    public string InboundDomain { get; set; } = "in.paddockside.com.au";

    /// <summary>
    /// Where the owner portal lives, for links in emails ("{PortalBaseUrl}/my/link#token"). No links are added when
    /// unset.
    /// </summary>
    public string? PortalBaseUrl { get; set; }

    /// <summary>The background sender drains queued email when true (switched off in tests).</summary>
    public bool DispatchEnabled { get; set; } = true;

    /// <summary>How soon the background sender tries again while email it could not send is still queued.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Wakes the background sender when email is queued. The sender never polls: the database is serverless and
/// pauses when idle, and a query every few seconds would keep it running (and billing) around the clock.
/// </summary>
public sealed class EmailDispatchSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled; the next pass picks this up too.
        }
    }

    /// <summary>True when signalled, false when the timeout passed first.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _signal.WaitAsync(timeout, cancellationToken);
}

/// <summary>Facts about email addresses that matter to whether mail is trusted.</summary>
public static class EmailAddresses
{
    private static readonly string[] ReservedTopLevel = ["test", "example", "invalid", "localhost"];
    private static readonly string[] ReservedDomains = ["example.com", "example.net", "example.org"];

    /// <summary>
    /// False for the reserved domains (RFC 2606/6761) that can never receive mail, such as the demo data's
    /// "@laurel-oak.test". A Reply-To on one of those makes careful spam filters treat the whole email as forged.
    /// </summary>
    public static bool CanReceive(string? address)
    {
        var trimmed = address?.Trim() ?? "";
        var at = trimmed.LastIndexOf('@');
        if (at <= 0 || at == trimmed.Length - 1) return false;

        var domain = trimmed[(at + 1)..].TrimEnd('.').ToLowerInvariant();
        var topLevel = domain[(domain.LastIndexOf('.') + 1)..];
        return !ReservedTopLevel.Contains(topLevel) && !ReservedDomains.Any(d => domain == d || domain.EndsWith("." + d, StringComparison.Ordinal));
    }
}

/// <summary>
/// A mailout recipient's unsubscribe link: <c>{app}/u/{tenant slug}/{token}</c>. It opens a page on the app, not the
/// portal: most people on a mailing list have no portal account. The one-click header points at the same address.
/// </summary>
public static class Unsubscribe
{
    public static string Link(string baseUrl, string tenantSlug, string token) => $"{baseUrl.TrimEnd('/')}/u/{tenantSlug}/{token}";
}

/// <summary>
/// The reply buttons on a social event invitation (David, 22 Nov 2026): each recipient's own, by their mailout token.
/// They open a page that asks them to confirm (and how many places), so a mail scanner opening links changes nothing.
/// </summary>
public static class Rsvp
{
    public static string Link(string baseUrl, string tenantSlug, string token, string answer) =>
        $"{baseUrl.TrimEnd('/')}/s/{tenantSlug}/{token}?answer={Uri.EscapeDataString(answer)}";
}

/// <summary>
/// The answer buttons on a question sent to owners (David, 25 Nov 2026): each owner's own, by their reply token. Like an
/// invitation's, they open a page that asks them to confirm, so a mail scanner opening links answers nothing.
/// </summary>
public static class AnswerByEmail
{
    public static string Link(string baseUrl, string tenantSlug, string token) => $"{baseUrl.TrimEnd('/')}/a/{tenantSlug}/{token}";
}

/// <summary>
/// The event an invitation is for, as the email shows it, with this recipient's three reply links. Without <paramref name="Buttons"/>,
/// only the event shows: a message to a guest who has already answered.
/// </summary>
public sealed record RsvpBlock(string What, string When, string? Where, string ComingLink, string MaybeLink, string NotComingLink, bool Buttons = true);
