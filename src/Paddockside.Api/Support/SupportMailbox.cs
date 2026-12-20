using System.Net;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Support;

/// <summary>Where the collector got to in the mailbox: the mailbox's UIDVALIDITY and the last message number taken.</summary>
public sealed record MailboxPosition(uint UidValidity, uint LastUid);

public sealed record MailboxBatch(MailboxPosition Position, IReadOnlyList<IncomingSupport> Mail);

/// <summary>The support@ mailbox, read only.</summary>
public interface ISupportMailbox
{
    bool IsConfigured { get; }

    /// <summary>
    /// The mail after <paramref name="from"/> (at most <see cref="SupportCollector.BatchSize"/>), or, on first connection or when the
    /// mailbox was renumbered, the mail since <paramref name="firstSince"/>; and the position to ask from next time.
    /// </summary>
    Task<MailboxBatch> ReadAsync(MailboxPosition? from, DateTimeOffset firstSince, CancellationToken cancellationToken);
}

/// <summary>
/// The Titan mailbox for support@, over IMAP (David, 8 Dec 2026). Opened read-only and fetched with PEEK, so nothing in it is
/// deleted, moved, flagged or marked read: Titan keeps every message, attachments included, for David to read there too.
/// </summary>
public sealed class TitanMailbox(IOptions<SupportOptions> options) : ISupportMailbox
{
    public bool IsConfigured => options.Value.CanCollect;

    public async Task<MailboxBatch> ReadAsync(MailboxPosition? from, DateTimeOffset firstSince, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var imap = new ImapClient { Timeout = 60_000 };
        await imap.ConnectAsync(settings.ImapHost, settings.ImapPort, SecureSocketOptions.SslOnConnect, cancellationToken);
        await imap.AuthenticateAsync(settings.Mailbox, settings.ImapPassword!, cancellationToken);
        var inbox = imap.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        var validity = inbox.UidValidity;
        var fresh = from is null || from.UidValidity != validity;

        IList<UniqueId> found = fresh
            ? await inbox.SearchAsync(SearchQuery.DeliveredAfter(firstSince.UtcDateTime.Date.AddDays(-1)), cancellationToken)
            : await inbox.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(validity, from!.LastUid + 1), UniqueId.MaxValue)), cancellationToken);
        var after = fresh ? 0 : from!.LastUid;
        var uids = found.Where(u => u.Id > after).OrderBy(u => u.Id).Take(SupportCollector.BatchSize).ToList();

        var mail = new List<IncomingSupport>();
        foreach (var uid in uids)
        {
            var message = await inbox.GetMessageAsync(uid, cancellationToken);
            if (fresh && message.Date < firstSince) continue; // the search is by day; this is to the minute
            mail.Add(SupportText.Incoming(message, DateTimeOffset.UtcNow));
        }

        var last = uids.Count > 0 ? uids[^1].Id
            : fresh ? (inbox.UidNext is { } next ? next.Id - 1 : 0)
            : from!.LastUid;
        await imap.DisconnectAsync(true, cancellationToken);
        return new MailboxBatch(new MailboxPosition(validity, last), mail);
    }
}

/// <summary>Turns an email into what the inbox stores: readable text (from the HTML when there's no plain part) and the headers threading needs.</summary>
public static partial class SupportText
{
    [GeneratedRegex(@"<(head|style|script)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"</p\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphEnd();

    [GeneratedRegex(@"</(div|tr|li|h[1-6]|blockquote|table)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockEnd();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex Gaps();

    public static string From(MimeMessage message)
    {
        var text = message.TextBody is { Length: > 0 } plain ? plain : message.HtmlBody is { Length: > 0 } html ? FromHtml(html) : "";
        text = Gaps().Replace(string.Join('\n', text.Replace("\r", "").Split('\n').Select(l => l.TrimEnd())), "\n\n").Trim();
        return text.Length > SupportMessage.TextLength ? text[..SupportMessage.TextLength] : text;
    }

    public static string FromHtml(string html)
    {
        // The source's own line breaks are just spaces in HTML; <br>, paragraphs and blocks make the lines.
        var s = Regex.Replace(Hidden().Replace(html, ""), @"\s+", " ");
        s = LineBreak().Replace(s, "\n");
        s = ParagraphEnd().Replace(s, "\n\n");
        s = BlockEnd().Replace(s, "\n");
        s = WebUtility.HtmlDecode(Tag().Replace(s, "")).Replace("\u00a0", " ");
        return string.Join('\n', s.Split('\n').Select(l => l.Trim()));
    }

    private static string? Bracketed(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.StartsWith('<') ? id : $"<{id}>";

    public static IncomingSupport Incoming(MimeMessage message, DateTimeOffset now)
    {
        var from = message.From.Mailboxes.FirstOrDefault() ?? message.Sender;
        var replyTo = message.ReplyTo.Mailboxes.FirstOrDefault()?.Address;
        var attachments = message.Attachments.Select(a => a.ContentDisposition?.FileName ?? a.ContentType.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!).ToList();
        return new IncomingSupport(SupportSource.Email, from?.Name ?? "", from?.Address ?? "unknown@unknown", replyTo, message.Subject ?? "", From(message),
            Bracketed(message.MessageId), Bracketed(message.InReplyTo), message.References.Count == 0 ? null : string.Join(' ', message.References.Select(r => Bracketed(r))),
            attachments, message.Date == DateTimeOffset.MinValue || message.Date > now ? now : message.Date);
    }
}
