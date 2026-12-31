using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Formatting;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Digests;

/// <summary>
/// Sends the summary emails that are due (David, 2 Dec 2026): at each of a business's hours, one to its own address with
/// everything new, and one to each member of staff who wants it with what's waiting for them. Each turn is recorded first,
/// so a restart never sends one twice; a turn with nothing new sends nothing.
/// </summary>
public sealed class DigestRunner(
    TenantScopedDb tenants,
    PaddocksideIdentityDbContext identity,
    TenantMailer mailer,
    IEmailSender sender,
    OwnerEmailRenderer renderer,
    IDigestWriter writer,
    IOptions<EmailOptions> options,
    ILogger<DigestRunner> logger)
{
    /// <summary>A turn missed while the app was down still goes, this long after its time; then it's skipped.</summary>
    public static readonly TimeSpan Late = TimeSpan.FromHours(2);

    /// <summary>However long since the last, an email covers this much at most.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromDays(3);

    private static readonly MemberRole[] Staff = [MemberRole.TenantAdmin, MemberRole.Manager, MemberRole.Coordinator, MemberRole.Viewer];

    /// <summary>Every business's due emails; returns how many went.</summary>
    public async Task<int> RunDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!sender.IsConfigured) return 0;
        var sentCount = 0;
        foreach (var tenantId in await tenants.OpenTenantIdsAsync(cancellationToken))
        {
            try
            {
                sentCount += await RunTenantAsync(tenantId, now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Summary emails failed for tenant {TenantId}.", tenantId);
            }
        }

        return sentCount;
    }

    /// <summary>The slot due now for these hours, if any: the latest hour that has passed, not more than <see cref="Late"/> ago.</summary>
    public static (DateTimeOffset At, int Hour)? SlotFor(IReadOnlyList<int> hours, DateTimeOffset now)
    {
        var local = Words.Local(now);
        for (var day = 0; day <= 1; day++)
        {
            var date = local.Date.AddDays(-day);
            foreach (var hour in hours.OrderDescending())
            {
                var at = Words.FromLocal(date.AddHours(hour));
                if (at > now) continue;
                return now - at <= Late ? (at, hour) : null;
            }
        }

        return null;
    }

    public async Task<int> RunTenantAsync(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var hours = tenant.DigestTimes;
        if (SlotFor(hours, now) is not { } slot) return 0;

        var members = await StaffAsync(tenantId, cancellationToken);
        var byEmail = members.GroupBy(m => m.Email).ToDictionary(g => g.Key, g => g.First().PersonId);
        var preferences = await db.DigestPreferences.AsNoTracking().ToDictionaryAsync(p => p.PersonId, p => p.Frequency, cancellationToken);
        var sentCount = 0;

        // The team's, to the business's own address (or its admins, until it has one).
        List<string> to = tenant.SendsAsSender && tenant.SenderAddress is { } own
            ? [own]
            : members.Where(m => m.Role == MemberRole.TenantAdmin).Select(m => m.Email).ToList();
        if (to.Count > 0 && await ClaimAsync(db, tenant.Id, DigestRun.Team, slot.At, now, TimeSpan.FromHours(2), cancellationToken) is { } team)
            sentCount += await SendAsync(db, tenant, team, null, to, byEmail, now, cancellationToken);

        foreach (var member in members)
        {
            var frequency = preferences.GetValueOrDefault(member.PersonId, DigestFrequency.EveryTime);
            if (!DigestSchedule.IsTheirs(frequency, slot.Hour, hours)) continue;
            var first = frequency switch { DigestFrequency.Daily => TimeSpan.FromDays(1), DigestFrequency.TwiceDaily => TimeSpan.FromHours(12), _ => TimeSpan.FromHours(2) };
            if (await ClaimAsync(db, tenant.Id, member.PersonId, slot.At, now, first, cancellationToken) is { } mine)
                sentCount += await SendAsync(db, tenant, mine, member, [member.Email], byEmail, now, cancellationToken);
        }

        return sentCount;
    }

    public sealed record Member(Guid PersonId, string Email, MemberRole Role, string? Name);

    private async Task<List<Member>> StaffAsync(Guid tenantId, CancellationToken cancellationToken) =>
        (await (from m in identity.Memberships.AsNoTracking()
                join p in identity.Users.AsNoTracking() on m.PersonId equals p.Id
                where m.TenantId == tenantId && m.Status == MembershipStatus.Active && Staff.Contains(m.Role) && p.Email != null
                select new { m.PersonId, p.Email, m.Role, m.Name }).ToListAsync(cancellationToken))
        .Select(x => new Member(x.PersonId, x.Email!.Trim().ToLowerInvariant(), x.Role, x.Name)).ToList();

    /// <summary>
    /// Records this turn, from where the last one ended (or <paramref name="first"/> ago); null if it's already been taken,
    /// by this server or another.
    /// </summary>
    private static async Task<DigestRun?> ClaimAsync(PaddocksideDbContext db, Guid tenantId, Guid personId, DateTimeOffset slot, DateTimeOffset now, TimeSpan first,
        CancellationToken cancellationToken)
    {
        if (await db.DigestRuns.AnyAsync(r => r.PersonId == personId && r.SlotAt == slot, cancellationToken)) return null;
        var last = await db.DigestRuns.Where(r => r.PersonId == personId).MaxAsync(r => (DateTimeOffset?)r.To, cancellationToken);
        var from = last is { } end && now - end < Longest ? end : now - (last is null ? first : Longest);
        var run = new DigestRun(tenantId, personId, slot, from, now);
        db.DigestRuns.Add(run);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return run;
        }
        catch (DbUpdateException)
        {
            db.Entry(run).State = EntityState.Detached; // taken meanwhile
            return null;
        }
    }

    private async Task<int> SendAsync(PaddocksideDbContext db, Tenant tenant, DigestRun run, Member? person, IReadOnlyList<string> to,
        IReadOnlyDictionary<string, Guid> byEmail, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var found = await DigestBuilder.FindAsync(db, run.From, run.To, byEmail, cancellationToken);
        if (Compose(tenant, found, run.From, run.To, person?.PersonId, options.Value.PortalBaseUrl) is null)
        {
            run.Sent(0, now);
            await db.SaveChangesAsync(cancellationToken);
            return 0;
        }

        // Only now, with something to send, are the AI's words asked for.
        var (worded, intro, ai) = await DigestWording.ApplyAsync(db, writer, tenant, found, Shows(person?.PersonId), person is null, now, cancellationToken);
        var email = Compose(tenant, worded, run.From, run.To, person?.PersonId, options.Value.PortalBaseUrl, intro, ai)!;

        var rendered = renderer.RenderDigest(EmailBrand.Of(tenant), email);
        var sent = 0;
        foreach (var address in to)
        {
            var result = await mailer.SendAsync(tenant, new OutboundEmail(options.Value.FromAddress, tenant.Name, address, person?.Name ?? tenant.Name, options.Value.FromAddress,
                rendered.Subject, rendered.Html, rendered.Text, new Dictionary<string, string> { ["purpose"] = "digest" }, TrackOpens: false,
                Headers: new Dictionary<string, string> { [Header] = person is null ? "team" : "personal" }), cancellationToken);
            if (result.Accepted) sent++;
            else logger.LogWarning("A summary email to {Address} for tenant {TenantId} was not accepted: {Error}", address, tenant.Id, result.Error);
        }

        if (sent == 0)
        {
            // Not sent: let the next hour try this turn again.
            db.DigestRuns.Remove(run);
            await db.SaveChangesAsync(cancellationToken);
            return 0;
        }

        run.Sent(email.Sections.Sum(s => s.Lines.Count), now);
        await db.SaveChangesAsync(cancellationToken);
        return sent;
    }

    /// <summary>Marks our summary emails, so one that comes back in to the business's address is never taken for a client's.</summary>
    public const string Header = "X-Paddockside-Digest";

    /// <summary>
    /// The email for what was found: the team's has everything; a person's has only what's waiting for them. Null when
    /// there's nothing to say.
    /// </summary>
    public static DigestEmail? Compose(Tenant tenant, DigestBuilder.Found found, DateTimeOffset from, DateTimeOffset to, Guid? personId, string? baseUrl,
        string? intro = null, bool ai = false)
    {
        var root = baseUrl is { Length: > 0 } b ? b.TrimEnd('/') + "/" : null;
        string? Link(string path) => root is null ? null : root + path;
        DigestLine Line(DigestBuilder.Item i) => new(i.Title, i.Detail, Link(i.Path));
        List<DigestLine> Of(DigestBuilder.Kind kind) => found.Items.Where(i => i.Kind == kind && (personId is null || i.For == personId)).Select(Line).ToList();

        var since = $"Since {Words.Time(from)}{(Words.Local(from).Date == Words.Local(to).Date ? "" : $" {Words.Local(from):ddd}")}";
        var settings = Link("account#summary-emails");
        if (personId is not null)
        {
            var mine = Of(DigestBuilder.Kind.Waiting);
            if (mine.Count == 0) return null;
            var count = mine.Count == 1 ? "1 reply" : $"{mine.Count} replies";
            return new DigestEmail($"{count} waiting for you", since, null,
                $"{(mine.Count == 1 ? "A client has" : "Clients have")} replied to something you sent, and nobody has answered yet. " +
                "Each is only listed here once; it stays on its event until it's answered.",
                [new DigestSection("Waiting for you", mine)], null, null, null,
                $"You're getting this because you're on the staff of {tenant.Name}.{(ai ? AiNote : "")}", settings);
        }

        var waiting = Of(DigestBuilder.Kind.Waiting);
        var contacts = Of(DigestBuilder.Kind.Contact);
        var sorting = Of(DigestBuilder.Kind.Sorting);
        var sent = Of(DigestBuilder.Kind.Sent);
        if (waiting.Count + contacts.Count + sorting.Count + sent.Count == 0) return null;

        var parts = new List<string>();
        if (waiting.Count > 0) parts.Add($"{waiting.Count} waiting for a reply");
        if (contacts.Count > 0) parts.Add($"{contacts.Count} from trainers and others");
        if (sorting.Count > 0) parts.Add($"{sorting.Count} to sort");
        if (sent.Count > 0) parts.Add($"{sent.Count} sent");
        var summary = string.Join(", ", parts);
        var lead = intro is { Length: > 0 } ? intro
            : waiting.Count + contacts.Count + sorting.Count == 0
            ? "Nothing new came in. Here's what the team sent."
            : $"New {since.ToLowerInvariant()}: {summary}. Each line opens the place to deal with it.";
        var footer = found.Waiting > 0 || found.Sorting > 0
            ? $"In all, {Count(found.Waiting, "message is", "messages are")} waiting for a reply{(found.Sorting > 0 ? $" and {Count(found.Sorting, "email needs", "emails need")} sorting" : "")}, including older ones."
            : "Nothing else is waiting.";
        return new DigestEmail($"{tenant.Name}: {summary}", since, Words.Local(to).ToString("dddd d MMMM", System.Globalization.CultureInfo.GetCultureInfo("en-AU")), lead,
            [
                new DigestSection("Waiting for a reply", waiting),
                new DigestSection("From trainers, vets and clubs", contacts),
                new DigestSection("Emails to sort", sorting),
                new DigestSection("Sent by the team", sent),
            ],
            footer, Link("today"), "Open Today", $"This goes to {tenant.Name}'s own address at set times. An admin can change the times.{(ai ? AiNote : "")}", settings);
    }

    /// <summary>Said whenever the AI wrote any of it.</summary>
    public const string AiNote = " The summaries are written by AI from the messages: open one to read it in full.";

    /// <summary>What an email shows: the team's everything; a person's only replies waiting for them.</summary>
    public static Func<DigestBuilder.Item, bool> Shows(Guid? personId) =>
        personId is null ? _ => true : i => i.Kind == DigestBuilder.Kind.Waiting && i.For == personId;

    private static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";
}
