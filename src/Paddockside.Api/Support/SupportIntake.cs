using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Support;

/// <summary>Something arriving in the support inbox: an email from the mailbox, a website enquiry, a staff help request.</summary>
public sealed record IncomingSupport(SupportSource Source, string FromName, string FromEmail, string? ReplyTo, string Subject, string Text,
    string? MessageId, string? InReplyTo, string? References, IReadOnlyList<string> Attachments, DateTimeOffset At,
    string? Details = null, Guid? TenantId = null, string? TenantName = null, Guid? PersonId = null);

/// <param name="NeedsSorting">True when the AI should sort it (new, or a customer's reply); false for notices, spam and duplicates.</param>
/// <param name="Duplicate">The same email (by Message-ID) was filed before; nothing changed.</param>
public sealed record SupportFiled(SupportConversation Conversation, bool IsNew, bool NeedsSorting, bool Duplicate);

/// <summary>
/// Files whatever arrives into a conversation (support inbox, David, 8 Dec 2026). In order: the same email is never filed twice;
/// Paddockside's own mail is a Notice; a reply joins the conversation whose number is in its subject, else the one its
/// In-Reply-To or References names, else the same sender's open conversation with the same subject from the last 30 days;
/// otherwise a new conversation starts. A reply reopens what it joins.
/// </summary>
public sealed partial class SupportIntake(PaddocksideIdentityDbContext identity, TenantScopedDb tenants, IOptions<SupportOptions> options)
{
    public static string Tag(int number) => $"[Paddockside #{number}]";

    public static readonly TimeSpan SameSubjectWithin = TimeSpan.FromDays(30);

    [GeneratedRegex(@"\[Paddockside #(\d{4,9})\]", RegexOptions.IgnoreCase)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^\s*((re|fwd?|aw)\s*(\[\d+\])?\s*:\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex Prefixes();

    [GeneratedRegex(@"<[^<>\s]+>")]
    private static partial Regex MessageIds();

    /// <summary>The subject without Re:/Fwd: and our tag, as written: what a reply's "Re: ..." is built on.</summary>
    public static string Plain(string subject) =>
        Regex.Replace(Prefixes().Replace(TagPattern().Replace(subject, ""), ""), @"\s+", " ").Trim();

    /// <summary>The subject without Re:/Fwd: and our tag, for matching.</summary>
    public static string Bare(string subject) =>
        Regex.Replace(Prefixes().Replace(TagPattern().Replace(subject, ""), ""), @"\s+", " ").Trim().ToLowerInvariant();

    public async Task<SupportFiled> ReceiveAsync(IncomingSupport mail, CancellationToken cancellationToken)
    {
        if (mail.MessageId is { Length: > 0 } id)
        {
            var seen = await identity.SupportMessages.Where(m => m.MessageId == id).Select(m => m.ConversationId).FirstOrDefaultAsync(cancellationToken);
            if (seen != Guid.Empty)
                return new SupportFiled(await identity.SupportConversations.SingleAsync(c => c.Id == seen, cancellationToken), false, false, true);
        }

        var (fromName, fromEmail) = Sender(mail);
        var notice = IsOurs(mail.FromEmail);
        var message = new SupportMessage(false, fromName, fromEmail, mail.Text, mail.At, mail.MessageId, mail.InReplyTo, mail.References, mail.Attachments);

        var existing = notice || mail.Source != SupportSource.Email ? null : await ThreadAsync(mail, fromEmail, cancellationToken);
        if (existing is not null)
        {
            existing.Add(message);
            identity.SupportMessages.Add(message); // its id is set already: say it's new, not changed
            var sort = existing.Status is not (SupportStatus.Spam or SupportStatus.Notice);
            if (sort)
            {
                existing.DiscardDraft(mail.At);
                existing.Reopen(mail.At);
            }

            await identity.SaveChangesAsync(cancellationToken);
            return new SupportFiled(existing, false, sort, false);
        }

        var conversation = new SupportConversation(notice ? SupportSource.Notice : mail.Source, mail.Subject, fromName, fromEmail, mail.At);
        conversation.SetDetails(mail.Details);
        if (mail.TenantId is not null) conversation.From(mail.TenantId, mail.TenantName, mail.PersonId);
        else if (!notice) await RecogniseAsync(conversation, fromEmail, cancellationToken);
        conversation.Add(message);
        identity.SupportConversations.Add(conversation);
        await identity.SaveChangesAsync(cancellationToken);
        return new SupportFiled(conversation, true, !notice, false);
    }

    private bool IsOurs(string email)
    {
        var at = email.LastIndexOf('@');
        var domain = at < 0 ? "" : email[(at + 1)..].Trim().ToLowerInvariant();
        return options.Value.OwnDomains.Any(d => string.Equals(d, domain, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Who to answer: the Reply-To when it's someone else's, else the From.</summary>
    private (string Name, string Email) Sender(IncomingSupport mail) =>
        mail.ReplyTo is { Length: > 0 } replyTo && !IsOurs(replyTo) && !string.Equals(replyTo, options.Value.Mailbox, StringComparison.OrdinalIgnoreCase)
            ? (string.IsNullOrWhiteSpace(mail.FromName) ? replyTo : mail.FromName, replyTo)
            : (string.IsNullOrWhiteSpace(mail.FromName) ? mail.FromEmail : mail.FromName, mail.FromEmail);

    private async Task<SupportConversation?> ThreadAsync(IncomingSupport mail, string fromEmail, CancellationToken cancellationToken)
    {
        if (TagPattern().Match(mail.Subject) is { Success: true } tag && int.TryParse(tag.Groups[1].Value, out var number)
            && await identity.SupportConversations.Include(c => c.Messages).SingleOrDefaultAsync(c => c.Number == number, cancellationToken) is { } tagged)
            return tagged;

        var named = MessageIds().Matches($"{mail.InReplyTo} {mail.References}").Select(m => m.Value).Distinct().Take(20).ToList();
        if (named.Count > 0)
        {
            var id = await identity.SupportMessages.Where(m => m.MessageId != null && named.Contains(m.MessageId)).Select(m => m.ConversationId).FirstOrDefaultAsync(cancellationToken);
            if (id != Guid.Empty) return await identity.SupportConversations.Include(c => c.Messages).SingleAsync(c => c.Id == id, cancellationToken);
        }

        var bare = Bare(mail.Subject);
        if (bare.Length == 0) return null;
        var since = mail.At - SameSubjectWithin;
        var email = fromEmail.Trim().ToLowerInvariant();
        var open = await identity.SupportConversations
            .Where(c => c.FromEmail.ToLower() == email && c.LastMessageAt >= since
                        && c.Status != SupportStatus.Closed && c.Status != SupportStatus.Spam && c.Status != SupportStatus.Notice)
            .OrderByDescending(c => c.LastMessageAt).Take(20).ToListAsync(cancellationToken);
        var match = open.FirstOrDefault(c => Bare(c.Subject) == bare);
        if (match is not null) await identity.Entry(match).Collection(c => c.Messages).LoadAsync(cancellationToken);
        return match;
    }

    /// <summary>Known staff: their business and person, from their (first active, staff) membership.</summary>
    private async Task RecogniseAsync(SupportConversation conversation, string email, CancellationToken cancellationToken)
    {
        var normalised = email.Trim().ToUpperInvariant();
        var memberships = await identity.Users.AsNoTracking().Where(p => p.NormalizedEmail == normalised)
            .Join(identity.Memberships.Where(m => m.Status == MembershipStatus.Active), p => p.Id, m => m.PersonId, (p, m) => new { PersonId = p.Id, m.TenantId, m.Role, m.CreatedAt })
            .ToListAsync(cancellationToken);
        var staff = memberships.Where(m => MemberRoles.ClassOf(m.Role) == AudienceClass.Staff).OrderBy(m => m.CreatedAt).FirstOrDefault();
        if (staff is null) return;
        await using var db = tenants.For(staff.TenantId);
        var name = await db.Tenants.Where(t => t.Id == staff.TenantId).Select(t => t.Name).FirstOrDefaultAsync(cancellationToken);
        conversation.From(staff.TenantId, name, staff.PersonId);
    }
}
