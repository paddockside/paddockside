using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Infrastructure.Persistence;

/// <summary>The kinds of email counted against a plan's allowance (David, 4 Dec 2026): everything a business sends its clients.</summary>
public enum UsageKind
{
    /// <summary>Owner updates: news, race days, photos, status changes, tickets.</summary>
    Updates,

    /// <summary>Staff's answers to an owner's reply, from the horse.</summary>
    Answers,

    /// <summary>Mailouts to lists, and the answers to replies to them.</summary>
    Mailouts,

    /// <summary>Social event invitations and messages to guests.</summary>
    Social,

    /// <summary>Invitations to the owners' portal.</summary>
    Invitations,
}

/// <summary>
/// How one mailout fared, for the operator warnings: how many it went to, bounced, marked it as spam, and were being
/// emailed by the business for the first time.
/// </summary>
public sealed record MailoutHealth(Guid TenantId, Guid MailoutId, DateTimeOffset CreatedAt, int Sent, int Bounced, int Complaints, int FirstTime);

/// <summary>One email or text counted: whose, when it went, and what kind.</summary>
public readonly record struct UsageEvent(Guid TenantId, DateTimeOffset At, UsageKind Kind);

/// <summary>A business's counted horses, its emails and texts in a period, and how its email is faring.</summary>
public sealed record TenantUsage(Guid TenantId, int CountedHorses, IReadOnlyList<UsageEvent> Emails, IReadOnlyList<DateTimeOffset> Texts, int Bounced, int Complaints, int UpdateComplaints)
{
    public int EmailCount => Emails.Count;

    public int Count(UsageKind kind) => Emails.Count(e => e.Kind == kind);
}

/// <summary>
/// Counts what each business sends against its plan (David, 4 Dec 2026). Counted: every email to clients — owner updates,
/// answers, mailouts, social invitations and messages, portal invitations. Not counted: what Paddockside itself sends
/// (sign-in links and codes, password resets, staff invitations, staff summary emails). Texts are counted on their own.
/// Counts only; nothing about who or what leaves here, so the operator console can use it too.
/// </summary>
public sealed class UsageReader(DbContextOptions<PaddocksideDbContext> options)
{
    private static readonly MailoutRecipientStatus[] Gone =
        [MailoutRecipientStatus.Sent, MailoutRecipientStatus.Delivered, MailoutRecipientStatus.Opened, MailoutRecipientStatus.Bounced];

    /// <summary>Usage from <paramref name="from"/> up to <paramref name="to"/>, for one business or (null) every business.</summary>
    public async Task<IReadOnlyDictionary<Guid, TenantUsage>> ReadAsync(Guid? tenantId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        await using var db = new PaddocksideDbContext(options, new FixedTenantContext(null));
        var tenants = await db.Tenants.IgnoreQueryFilters().Where(t => tenantId == null || t.Id == tenantId).Select(t => t.Id).ToListAsync(cancellationToken);

        var deliveries = await db.Deliveries.IgnoreQueryFilters()
            .Where(d => (tenantId == null || d.TenantId == tenantId) && d.Channel != DeliveryChannel.Portal && d.SentAt >= from && d.SentAt < to)
            .Select(d => new { d.TenantId, At = d.SentAt!.Value, d.Channel, d.Direct, d.Status, d.Note })
            .ToListAsync(cancellationToken);

        // A mailout goes out within minutes of being written, so it counts in the month it was written.
        var mailouts = await (from r in db.MailoutRecipients.IgnoreQueryFilters()
                join m in db.Mailouts.IgnoreQueryFilters() on r.MailoutId equals m.Id
                where (tenantId == null || r.TenantId == tenantId) && Gone.Contains(r.Status) && m.CreatedAt >= @from && m.CreatedAt < to
                select new { r.TenantId, m.CreatedAt, Social = m.SocialEventId != null, r.Status, r.Note })
            .ToListAsync(cancellationToken);

        var answers = await db.MailoutAnswers.IgnoreQueryFilters()
            .Where(a => (tenantId == null || a.TenantId == tenantId) && a.ProviderMessageId != null && a.CreatedAt >= from && a.CreatedAt < to)
            .Select(a => new { a.TenantId, a.CreatedAt })
            .ToListAsync(cancellationToken);

        var invitations = await db.OwnerInvitations.IgnoreQueryFilters()
            .Where(i => (tenantId == null || i.TenantId == tenantId) && i.SentAt >= from && i.SentAt < to)
            .Select(i => new { i.TenantId, At = i.SentAt!.Value })
            .ToListAsync(cancellationToken);

        var horses = await CountedHorsesAsync(db, tenantId, cancellationToken);

        var emails = deliveries.Where(d => d.Channel == DeliveryChannel.Email)
            .Select(d => new UsageEvent(d.TenantId, d.At, d.Direct ? UsageKind.Answers : UsageKind.Updates))
            .Concat(mailouts.Select(m => new UsageEvent(m.TenantId, m.CreatedAt, m.Social ? UsageKind.Social : UsageKind.Mailouts)))
            .Concat(answers.Select(a => new UsageEvent(a.TenantId, a.CreatedAt, UsageKind.Mailouts)))
            .Concat(invitations.Select(i => new UsageEvent(i.TenantId, i.At, UsageKind.Invitations)))
            .ToLookup(e => e.TenantId);
        var texts = deliveries.Where(d => d.Channel == DeliveryChannel.Sms).ToLookup(d => d.TenantId, d => d.At);
        var bounced = deliveries.Where(d => d.Channel == DeliveryChannel.Email && d.Status == DeliveryStatus.Bounced).Select(d => d.TenantId)
            .Concat(mailouts.Where(m => m.Status == MailoutRecipientStatus.Bounced && !IsComplaint(m.Note)).Select(m => m.TenantId))
            .ToLookup(t => t);
        var complaints = deliveries.Where(d => d.Status == DeliveryStatus.Suppressed && IsComplaint(d.Note)).Select(d => d.TenantId)
            .Concat(mailouts.Where(m => IsComplaint(m.Note)).Select(m => m.TenantId))
            .ToLookup(t => t);

        return tenants.ToDictionary(t => t, t => new TenantUsage(t, horses.GetValueOrDefault(t),
            emails[t].OrderBy(e => e.At).ToList(), texts[t].Order().ToList(), bounced[t].Count(), complaints[t].Count(),
            deliveries.Count(d => d.TenantId == t && d.Status == DeliveryStatus.Suppressed && IsComplaint(d.Note))));
    }

    /// <summary>
    /// Every mailout written since <paramref name="since"/>, with its bounces and complaints; for those sent to at least
    /// <paramref name="firstTimeFrom"/> people, how many had never been emailed by the business before it.
    /// </summary>
    public async Task<IReadOnlyList<MailoutHealth>> MailoutHealthAsync(DateTimeOffset since, int firstTimeFrom, CancellationToken cancellationToken)
    {
        await using var db = new PaddocksideDbContext(options, new FixedTenantContext(null));
        var rows = await (from r in db.MailoutRecipients.IgnoreQueryFilters()
                join m in db.Mailouts.IgnoreQueryFilters() on r.MailoutId equals m.Id
                where m.CreatedAt >= since && Gone.Contains(r.Status)
                select new { r.TenantId, r.MailoutId, m.CreatedAt, r.PartyId, r.Status, r.Note })
            .ToListAsync(cancellationToken);

        var result = new List<MailoutHealth>();
        foreach (var mailout in rows.GroupBy(r => (r.TenantId, r.MailoutId, r.CreatedAt)))
        {
            var (tenantId, mailoutId, createdAt) = mailout.Key;
            var sent = mailout.Count();
            var firstTime = 0;
            if (sent >= firstTimeFrom)
            {
                // Who the business had emailed before this mailout: an earlier mailout, or an owner update.
                var parties = mailout.Select(r => r.PartyId).ToHashSet();
                var before = await (from r in db.MailoutRecipients.IgnoreQueryFilters()
                        join m in db.Mailouts.IgnoreQueryFilters() on r.MailoutId equals m.Id
                        where r.TenantId == tenantId && m.CreatedAt < createdAt && Gone.Contains(r.Status)
                        select r.PartyId)
                    .Union(db.Deliveries.IgnoreQueryFilters()
                        .Where(d => d.TenantId == tenantId && d.Channel == DeliveryChannel.Email && d.SentAt < createdAt)
                        .Select(d => d.PartyId))
                    .ToListAsync(cancellationToken);
                parties.ExceptWith(before);
                firstTime = parties.Count;
            }

            result.Add(new MailoutHealth(tenantId, mailoutId, createdAt, sent,
                mailout.Count(r => r.Status == MailoutRecipientStatus.Bounced && !IsComplaint(r.Note)), mailout.Count(r => IsComplaint(r.Note)), firstTime));
        }

        return result;
    }

    /// <summary>Per business, the emails (not texts: those wait on the phone number) still waiting to go that were queued before <paramref name="before"/>.</summary>
    public async Task<IReadOnlyDictionary<Guid, int>> StuckAsync(DateTimeOffset before, CancellationToken cancellationToken)
    {
        await using var db = new PaddocksideDbContext(options, new FixedTenantContext(null));
        var deliveries = await db.Deliveries.IgnoreQueryFilters()
            .Where(d => d.Channel == DeliveryChannel.Email && d.Status == DeliveryStatus.Queued && d.StatusAt < before)
            .GroupBy(d => d.TenantId).Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        var recipients = await db.MailoutRecipients.IgnoreQueryFilters()
            .Where(r => r.Status == MailoutRecipientStatus.Queued && r.StatusAt < before)
            .GroupBy(r => r.TenantId).Select(g => new { g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return deliveries.Concat(recipients).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
    }

    /// <summary>A spam complaint, as the email provider's webhook notes it (PostmarkWebhooks: "Marked as spam…").</summary>
    private static bool IsComplaint(string? note) => note?.StartsWith("Marked as spam", StringComparison.Ordinal) == true;

    /// <summary>
    /// The horses a plan counts: under management now (an open management period) and not retired. A horse sold, or
    /// retired, stops counting.
    /// </summary>
    private static async Task<Dictionary<Guid, int>> CountedHorsesAsync(PaddocksideDbContext db, Guid? tenantId, CancellationToken cancellationToken)
    {
        var managed = await db.ManagementPeriods.IgnoreQueryFilters()
            .Where(p => (tenantId == null || p.TenantId == tenantId) && p.To == null)
            .Select(p => new { p.TenantId, p.HorseId })
            .Distinct()
            .ToListAsync(cancellationToken);
        var latest = await db.HorseStatuses.IgnoreQueryFilters()
            .Where(s => tenantId == null || s.TenantId == tenantId)
            .GroupBy(s => s.HorseId)
            .Select(g => g.OrderByDescending(s => s.SetAt).Select(s => new { s.HorseId, s.Status }).First())
            .ToListAsync(cancellationToken);
        var retired = latest.Where(s => s.Status == HorseStatus.Retired).Select(s => s.HorseId).ToHashSet();
        return managed.Where(m => !retired.Contains(m.HorseId)).GroupBy(m => m.TenantId).ToDictionary(g => g.Key, g => g.Count());
    }
}
