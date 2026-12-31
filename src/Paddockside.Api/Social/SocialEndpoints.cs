using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Audit;
using Paddockside.Api.Clients;
using Paddockside.Api.Formatting;
using Paddockside.Api.Mailouts;
using Paddockside.Api.Security;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;
using static Paddockside.Api.Mailouts.MailoutEndpoints;

namespace Paddockside.Api.Social;

/// <summary>
/// Social events (David, 22 Nov 2026): a Christmas lunch, a Sydney golf day, a stable visit, a Melbourne Cup Carnival
/// tour, with a list of who's coming counted like owners tickets. Staff put people on the list, one by one or a client
/// list at a time, which sends nothing; then send the invitation to everyone on it who hasn't had one (David, 25 Nov
/// 2026). Adding more later, or the same list again, never invites anyone twice. Each invitation's buttons open a page of the recipient's own where they confirm, with how many
/// places; a yes once the places are gone goes on the waiting list. Staff can add people and set answers by hand.
/// </summary>
public static class SocialEndpoints
{
    /// <param name="Date">yyyy-MM-dd (Sydney).</param>
    /// <param name="Time">HH:mm, optional.</param>
    /// <param name="EndDate">yyyy-MM-dd, for a tour or anything over more than a day.</param>
    public sealed record SocialRequest(string Title, string Kind, string Date, string? Time, string? EndDate, string? Venue, int? Places, string? Notes);

    /// <param name="Coming">Places taken by people coming.</param>
    public sealed record SocialSummary(Guid Id, string Title, string Kind, string KindLabel, string When, string Date, string? Venue, int? Places, int Coming,
        int Invited, int Waiting, string Status, bool Past, int Unsent = 0, Horses.WaitingReplies.Summary? Replies = null, bool Archived = false, string? ArchivedNote = null);

    /// <param name="Unsent">On the list and not invited yet: nothing has been sent to them.</param>
    /// <param name="CantEmail">Not invited yet, and why an invitation can't be emailed to them.</param>
    /// <param name="Delivery">Where their invitation got to: "Sending", "Sent", "Delivered", "Opened", "Bounced".</param>
    public sealed record AttendeeLine(Guid PartyId, string Name, string? Email, string Status, string StatusLabel, int Places, string? Note, string? AnsweredBy,
        string Updated, bool Unsent = false, string? CantEmail = null, string? Delivery = null);

    /// <param name="ToGuests">A message to people already invited, not an invitation.</param>
    public sealed record InvitationLine(Guid MailoutId, string Subject, string Sent, int Recipients, bool ToGuests = false, string? Who = null);

    public sealed record SocialDetail(SocialSummary Event, string? Time, string? EndDate, string? Notes, IReadOnlyList<AttendeeLine> Attendees,
        IReadOnlyList<InvitationLine> Invitations, int Maybe, int NotComing, IReadOnlyList<MailoutConversations.Conversation>? Conversations = null,
        int InvitationsSent = 0, int InvitationsOpened = 0);

    public sealed record AddRequest(IReadOnlyList<Guid>? ClientIds, IReadOnlyList<Guid>? ListIds = null);

    /// <param name="Already">Chosen, but on the event's list before.</param>
    /// <param name="TakenOff">On the list chosen, but taken off this event earlier: left off.</param>
    public sealed record Added(int Count, int Already, int TakenOff = 0);

    public sealed record Guest(Guid PartyId, string Name, string Email);

    public sealed record LeftOut(string Name, string Why);

    /// <summary>The invitation, ready to check and send: its words, who it goes to and who it can't reach.</summary>
    /// <param name="Problem">Why nothing can be sent at the moment, if so.</param>
    /// <param name="BodyHtml">The last invitation's formatting, cleaned, so the next round starts from it (formatted text).</param>
    public sealed record InvitationDraft(string Subject, string Body, string Signature, IReadOnlyList<Guest> Going, IReadOnlyList<LeftOut> LeftOut, string? Problem,
        string? BodyHtml = null);

    public sealed record WordingRequest(string? Subject, string? Body, string? Signature, string? BodyHtml = null);

    /// <param name="Statuses">Whose answer it goes to: Coming, Maybe, Waiting, Invited (no answer yet), NotComing.</param>
    public sealed record GuestMessageRequest(string? Subject, string? Body, string? Signature, IReadOnlyList<string>? Statuses, IReadOnlyList<Guid>? AttachmentIds = null,
        string? BodyHtml = null);

    /// <summary>The answers a message can go to, in the order they're offered, with how they read.</summary>
    internal static readonly (AttendeeStatus Status, string Label)[] GuestGroups =
        [(AttendeeStatus.Coming, "Coming"), (AttendeeStatus.Maybe, "Maybe"), (AttendeeStatus.Waiting, "Waiting list"), (AttendeeStatus.Invited, "No answer yet"), (AttendeeStatus.NotComing, "Not coming")];

    public sealed record InvitationSample(string Html);

    /// <param name="Status">Invited, Coming, Maybe, NotComing or Waiting.</param>
    public sealed record AttendeeRequest(string Status, int Places, string? Note);

    public sealed record StatusRequest(string Status);

    /// <param name="Confirm">"DELETE", typed by them.</param>
    public sealed record DeleteRequest(string? Confirm);

    public sealed record Created(Guid Id);

    public sealed record KindOption(string Code, string Label);

    /// <summary>The most places offered on a reply, unless someone already has more.</summary>
    internal const int UsualPlaces = 8;

    private static readonly string[] CanEdit = [nameof(MemberRole.Coordinator), nameof(MemberRole.Manager), nameof(MemberRole.TenantAdmin)];

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-AU");

    public static void MapSocialEndpoints(this IEndpointRouteBuilder app)
    {
        var social = app.MapGroup("/api/social").RequireAuthorization(StaffPolicy.Name);
        social.MapGet("/kinds", () => Results.Ok(Enum.GetValues<SocialKind>().Select(k => new KindOption(k.ToString(), SocialEvent.Label(k))).ToList()));
        social.MapGet("/", List);
        social.MapPost("/", Create);
        social.MapGet("/{id:guid}", Get);
        social.MapPut("/{id:guid}", Update);
        social.MapPost("/{id:guid}/status", SetStatus);
        social.MapPost("/{id:guid}/archive", Archive);
        social.MapPost("/{id:guid}/bring-back", BringBack);
        social.MapPost("/{id:guid}/delete", DeleteForGood);
        social.MapPost("/{id:guid}/attendees", Add);
        social.MapPut("/{id:guid}/attendees/{partyId:guid}", SetAttendee);
        social.MapPost("/{id:guid}/attendees/{partyId:guid}/remove", Remove);
        social.MapGet("/{id:guid}/invitation", Draft);
        social.MapPost("/{id:guid}/invitation/sample", Sample);
        social.MapPost("/{id:guid}/invite", Invite);
        social.MapGet("/{id:guid}/message", MessageDraft);
        social.MapPost("/{id:guid}/message/sample", MessageSample);
        social.MapPost("/{id:guid}/message", Message);

        // The invitation's buttons: no sign-in (the recipient's token is the key); a page that asks, then a POST that records.
        app.MapGet("/s/{slug}/{token}", ReplyPage);
        app.MapPost("/s/{slug}/{token}", ReplyNow).DisableAntiforgery();
    }

    private static async Task<IResult> List(PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var events = await db.SocialEvents.AsNoTracking().ToListAsync(cancellationToken);
        var attendees = (await db.SocialAttendees.AsNoTracking().ToListAsync(cancellationToken)).ToLookup(a => a.SocialEventId);
        var now = clock.GetUtcNow();
        // Replies to its invitations and messages nobody has answered or set aside (David, 1 Dec 2026).
        var replies = (await db.MailoutReplies.AsNoTracking().Where(r => r.HandledAt == null)
                .Join(db.Mailouts.Where(m => m.SocialEventId != null), r => r.MailoutId, m => m.Id, (r, m) => new { m.SocialEventId, r.Id, r.PartyId, r.FromAddress, r.ReceivedAt })
                .ToListAsync(cancellationToken)).ToLookup(r => r.SocialEventId!.Value);
        var replyIds = replies.SelectMany(g => g).Select(r => r.PartyId).Distinct().ToList();
        var names = await db.Parties.AsNoTracking().Where(p => replyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.DisplayName, cancellationToken);
        Horses.WaitingReplies.Summary? Replies(Guid id) => Horses.WaitingReplies.Summarise(
            replies[id].Select(r => new Horses.WaitingReplies.Waiting(r.Id, Guid.Empty, null, r.PartyId, names.GetValueOrDefault(r.PartyId) ?? r.FromAddress, r.ReceivedAt)).ToList(),
            _ => null, now);
        return Results.Ok(events.Select(e => Summary(e, attendees[e.Id].ToList(), now) with { Replies = Replies(e.Id) })
            .OrderBy(s => s.Past).ThenBy(s => s.Past ? "" : s.Date).ThenByDescending(s => s.Past ? s.Date : "")
            .ToList());
    }

    private static async Task<IResult> Get(Guid id, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var e = await db.SocialEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        var attendees = await db.SocialAttendees.AsNoTracking().Where(a => a.SocialEventId == id).ToListAsync(cancellationToken);
        var ids = attendees.Select(a => a.PartyId).ToList();
        var parties = await db.Parties.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var mailouts = await db.Mailouts.AsNoTracking().Where(m => m.SocialEventId == id).OrderBy(m => m.CreatedAt).ToListAsync(cancellationToken);
        var mailoutIds = mailouts.Select(m => m.Id).ToList();
        var counts = (await db.MailoutRecipients.AsNoTracking().Where(r => mailoutIds.Contains(r.MailoutId) && r.Status != MailoutRecipientStatus.Skipped)
            .GroupBy(r => r.MailoutId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken)).ToDictionary(x => x.Key, x => x.Count);
        var deliveries = (await db.MailoutRecipients.AsNoTracking().Where(r => mailoutIds.Contains(r.MailoutId)).ToListAsync(cancellationToken))
            .ToDictionary(r => (r.MailoutId, r.PartyId), r => r.Status);
        string? Delivery(SocialAttendee a) =>
            a.MailoutId is { } sent && deliveries.TryGetValue((sent, a.PartyId), out var status) ? status == MailoutRecipientStatus.Queued ? "Sending" : status.ToString() : null;
        var now = clock.GetUtcNow();
        var local = Words.Local(e.StartsAt);

        return Results.Ok(new SocialDetail(Summary(e, attendees, now),
            local.TimeOfDay == TimeSpan.Zero ? null : local.ToString("HH:mm", CultureInfo.InvariantCulture),
            e.EndsAt is { } end ? Words.Local(end).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            e.Notes,
            attendees.OrderBy(a => Rank(a.Status)).ThenBy(a => parties.GetValueOrDefault(a.PartyId)?.DisplayName)
                .Select(a => new AttendeeLine(a.PartyId, parties.GetValueOrDefault(a.PartyId)?.DisplayName ?? "Unknown", parties.GetValueOrDefault(a.PartyId)?.PrimaryEmail?.Value,
                    a.Status.ToString(), a.NotInvitedYet ? "Not invited yet" : SocialAttendee.Label(a.Status), a.Places, a.Note, a.AnsweredBy, Words.Recently(a.UpdatedAt, now),
                    a.NotInvitedYet, a.NotInvitedYet && parties.TryGetValue(a.PartyId, out var p) ? Excluded(p) : null, Delivery(a)))
                .ToList(),
            mailouts.Select(m => new InvitationLine(m.Id, m.Subject, Words.DayAndTime(m.CreatedAt, now), counts.GetValueOrDefault(m.Id), m.IsToGuests,
                m.IsToGuests ? m.Audience[Mailout.GuestsPrefix.Length..] : null)).ToList(),
            attendees.Count(a => a.Status == AttendeeStatus.Maybe), attendees.Count(a => a.Status == AttendeeStatus.NotComing),
            await MailoutConversations.ForAsync(db, mailoutIds, now, cancellationToken),
            // How many of the invitations (not later messages to the guests) went, and were opened (3 Dec 2026, the event's report).
            deliveries.Count(d => !mailouts.Single(m => m.Id == d.Key.MailoutId).IsToGuests && d.Value is not (MailoutRecipientStatus.Skipped or MailoutRecipientStatus.Queued)),
            deliveries.Count(d => !mailouts.Single(m => m.Id == d.Key.MailoutId).IsToGuests && d.Value == MailoutRecipientStatus.Opened)));
    }

    private static async Task<IResult> Create(SocialRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        SocialEvent e;
        try
        {
            var (kind, starts, ends) = Parse(request);
            e = new SocialEvent(tenant.Id, request.Title ?? "", kind, starts, ends, request.Venue, request.Places, request.Notes, clock.GetUtcNow());
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        db.SocialEvents.Add(e);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(tenant.Id, "social.created", $"Created {SocialEvent.Label(e.Kind).ToLowerInvariant()} \"{e.Title}\"", "SocialEvent", e.Id,
            cancellationToken: cancellationToken);
        return Results.Created($"/api/social/{e.Id}", new Created(e.Id));
    }

    private static async Task<IResult> Update(Guid id, SocialRequest request, ClaimsPrincipal user, PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        try
        {
            var (kind, starts, ends) = Parse(request);
            e.Change(request.Title ?? "", kind, starts, ends, request.Venue, request.Places, request.Notes);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> SetStatus(Guid id, StatusRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        switch (request.Status)
        {
            case "Open": e.Reopen(); break;
            case "Closed": e.Close(); break;
            case "Cancelled": e.Cancel(); break;
            default: return Problem("Choose open, closed or cancelled.");
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(e.TenantId, "social.status", $"\"{e.Title}\" is now {e.Status.ToString().ToLowerInvariant()}", "SocialEvent", e.Id,
            cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Out of Coming up and Past, into the archive (David, 2 Dec 2026). Owners stop seeing it.</summary>
    private static async Task<IResult> Archive(Guid id, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        e.Archive(clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(e.TenantId, "social.archived", $"Archived \"{e.Title}\"", "SocialEvent", e.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Back on the list; it stays there, even past its 30 days, until archived again.</summary>
    private static async Task<IResult> BringBack(Guid id, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        e.BringBack(clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(e.TenantId, "social.brought-back", $"Brought \"{e.Title}\" back from the archive", "SocialEvent", e.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// TEMPORARY (David, 2 Dec 2026): a one-off clear-out of test events. An admin deletes one for good, with its guest list,
    /// invitations, messages and replies, after typing DELETE. To be removed in the next build; archiving is the way after that.
    /// </summary>
    private static async Task<IResult> DeleteForGood(Guid id, DeleteRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (user.FindFirstValue(SessionClaims.Role) != nameof(MemberRole.TenantAdmin))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only an admin can delete a social event for good.");
        if (request.Confirm?.Trim() != "DELETE") return Problem("Type DELETE to confirm.");
        var e = await db.SocialEvents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();

        var mailoutIds = await db.Mailouts.Where(m => m.SocialEventId == id).Select(m => m.Id).ToListAsync(cancellationToken);
        // All or nothing; the database's retry strategy runs the whole transaction again if the connection drops.
        var guests = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.MailoutAnswers.Where(a => mailoutIds.Contains(a.MailoutId)).ExecuteDeleteAsync(cancellationToken);
            await db.MailoutReplies.Where(r => mailoutIds.Contains(r.MailoutId)).ExecuteDeleteAsync(cancellationToken);
            await db.InboundMessages.Where(m => m.MailoutId != null && mailoutIds.Contains(m.MailoutId.Value)).ExecuteDeleteAsync(cancellationToken);
            await db.SocialTakenOffs.Where(t => t.SocialEventId == id).ExecuteDeleteAsync(cancellationToken);
            var count = await db.SocialAttendees.Where(a => a.SocialEventId == id).ExecuteDeleteAsync(cancellationToken);
            await db.MailoutRecipients.Where(r => mailoutIds.Contains(r.MailoutId)).ExecuteDeleteAsync(cancellationToken);
            await db.MailoutAttachments.Where(a => a.MailoutId != null && mailoutIds.Contains(a.MailoutId.Value)).ExecuteDeleteAsync(cancellationToken);
            await db.Mailouts.Where(m => m.SocialEventId == id).ExecuteDeleteAsync(cancellationToken);
            await db.SocialEvents.Where(x => x.Id == id).ExecuteDeleteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return count;
        });

        await audit.RecordAsync(e.TenantId, "social.deleted",
            $"Deleted \"{e.Title}\" ({Words.Day(e.StartsAt, e.StartsAt)}) for good, with {guests} on its guest list and {mailoutIds.Count} invitations and messages",
            "SocialEvent", e.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// Staff put people on the list, one by one or everyone on a client list. Nothing is sent: they show as not invited yet,
    /// until the invitation goes or staff record an answer. Anyone already on it stays as they are.
    /// </summary>
    private static async Task<IResult> Add(Guid id, AddRequest request, ClaimsPrincipal user, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        var ids = (request.ClientIds ?? []).Distinct().ToList();
        if (ids.Count > 0 && await db.Parties.CountAsync(p => ids.Contains(p.Id), cancellationToken) != ids.Count) return Problem("Choose from your clients.");
        var chosen = await ChooseAsync(db, new AudienceRequest(request.ListIds, null, ids), cancellationToken);
        if (chosen.Count == 0) return Problem((request.ListIds ?? []).Count > 0 ? "There's nobody on that list." : "Choose people or a list to add.");
        var already = (await db.SocialAttendees.Where(a => a.SocialEventId == id).Select(a => a.PartyId).ToListAsync(cancellationToken)).ToHashSet();
        // Someone taken off comes back only when added by name; a list they're on passes them by.
        var takenOff = await db.SocialTakenOffs.Where(t => t.SocialEventId == id).ToListAsync(cancellationToken);
        db.SocialTakenOffs.RemoveRange(takenOff.Where(t => ids.Contains(t.PartyId)));
        var stayOff = takenOff.Where(t => !ids.Contains(t.PartyId)).Select(t => t.PartyId).ToHashSet();
        var adding = chosen.Where(p => !already.Contains(p.Id) && !stayOff.Contains(p.Id)).ToList();
        var now = clock.GetUtcNow();
        db.SocialAttendees.AddRange(adding.Select(p => new SocialAttendee(e, p, now)));
        await db.SaveChangesAsync(cancellationToken);
        var leftOff = chosen.Count(p => stayOff.Contains(p.Id) && !already.Contains(p.Id));
        return Results.Ok(new Added(adding.Count, chosen.Count - adding.Count - leftOff, leftOff));
    }

    /// <summary>Staff set someone's answer, places and note exactly (taking them off the waiting list, say).</summary>
    private static async Task<IResult> SetAttendee(Guid id, Guid partyId, AttendeeRequest request, ClaimsPrincipal user, PaddocksideDbContext db, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var a = await db.SocialAttendees.SingleOrDefaultAsync(x => x.SocialEventId == id && x.PartyId == partyId, cancellationToken);
        if (a is null) return Results.NotFound();
        if (!Enum.TryParse<AttendeeStatus>(request.Status, out var status)) return Problem("Choose invited, coming, maybe, not coming or waiting.");
        try
        {
            a.Set(status, request.Places, request.Note, user.FindFirstValue(ClaimTypes.Email) ?? "Staff", clock.GetUtcNow());
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> Remove(Guid id, Guid partyId, ClaimsPrincipal user, PaddocksideDbContext db, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var a = await db.SocialAttendees.SingleOrDefaultAsync(x => x.SocialEventId == id && x.PartyId == partyId, cancellationToken);
        if (a is null) return Results.NotFound();
        db.SocialAttendees.Remove(a);
        // Off this event only, answer and all, and kept off: a later invitation to their list passes them by (David, 21 Dec 2026).
        var e = await db.SocialEvents.SingleAsync(x => x.Id == id, cancellationToken);
        var party = await db.Parties.SingleAsync(p => p.Id == partyId, cancellationToken);
        if (!await db.SocialTakenOffs.AnyAsync(t => t.SocialEventId == id && t.PartyId == partyId, cancellationToken))
            db.SocialTakenOffs.Add(new SocialTakenOff(e, party, clock.GetUtcNow()));
        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// What Send invitations shows before anything goes: everyone on the list not invited yet, with the last invitation's
    /// words, or ones made from the event the first time.
    /// </summary>
    private static async Task<IResult> Draft(Guid id, ClaimsPrincipal user, PaddocksideDbContext db, IEmailSender email, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();

        var waiting = await db.SocialAttendees.AsNoTracking().Where(a => a.SocialEventId == id && a.MailoutId == null && a.Status == AttendeeStatus.Invited)
            .Select(a => a.PartyId).ToListAsync(cancellationToken);
        var parties = (await db.Parties.AsNoTracking().Where(p => waiting.Contains(p.Id)).ToListAsync(cancellationToken)).OrderBy(p => p.DisplayName).ToList();
        var last = await db.Mailouts.AsNoTracking().Where(m => m.SocialEventId == id && !m.Audience.StartsWith(Mailout.GuestsPrefix)).OrderByDescending(m => m.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var mine = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var person)
            ? await db.StaffSignatures.AsNoTracking().SingleOrDefaultAsync(s => s.PersonId == person, cancellationToken)
            : null;
        var signature = last?.Signature ?? (mine is { Text.Length: > 0 } ? mine.Text : $"Kind regards,\n{(mine?.Name is { } name ? $"{name}\n" : "")}{tenant.Name}");

        return Results.Ok(new InvitationDraft(
            last?.Subject ?? $"Invitation: {e.Title}",
            last?.Body ?? $"We'd love you to join us for {e.Title}.\n\nPlease use the buttons below to let us know if you can come, and how many places you'd like.",
            signature,
            parties.Where(p => Excluded(p) is null).Select(p => new Guest(p.Id, p.DisplayName, EmailList.Join(p.SendableEmails))).ToList(),
            parties.Where(p => Excluded(p) is not null).Select(p => new LeftOut(p.DisplayName, Excluded(p)!)).ToList(),
            e.Status != SocialStatus.Open ? "This event isn't open. Open it again to send invitations."
            : !email.CanBroadcast ? "Invitations can't be sent yet: Postmark's broadcast stream needs setting up first." : null,
            Formatted.Show(last?.BodyHtml)));
    }

    /// <summary>The email as the first person it goes to would get it. Nothing is saved or sent, and its buttons do nothing.</summary>
    private static async Task<IResult> Sample(Guid id, WordingRequest request, ClaimsPrincipal user, PaddocksideDbContext db, OwnerEmailRenderer renderer,
        IOptions<EmailOptions> options, HttpRequest http, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var first = await db.SocialAttendees.AsNoTracking().Where(a => a.SocialEventId == id && a.MailoutId == null && a.Status == AttendeeStatus.Invited)
            .Join(db.Parties, a => a.PartyId, p => p.Id, (a, p) => p).OrderBy(p => p.DisplayName).FirstOrDefaultAsync(cancellationToken);
        var link = $"{Account.Branding.BaseUrl(options.Value, http)}/email-preview";
        string Or(string? text, string instead) => string.IsNullOrWhiteSpace(text) ? instead : text;
        try
        {
            var (body, html) = Formatted.Read(request.Body, request.BodyHtml);
            var mailout = new Mailout(tenant.Id, Or(request.Subject, e.Title), Or(body, "(No message yet.)"), "", "", clock.GetUtcNow(), null, request.Signature);
            mailout.SetFormatted(html);
            return Results.Ok(new InvitationSample(renderer.RenderMailout(tenant, mailout, first ?? new Party(tenant.Id, "Guest"), link,
                new RsvpBlock(e.Title, When(e), e.Venue, link, link, link)).Html));
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }
    }

    private static async Task<IResult> Invite(Guid id, MailoutRequest request, ClaimsPrincipal user, PaddocksideDbContext db, IEmailSender email, AuditLog audit,
        TimeProvider clock, EmailDispatchSignal emailSignal, CancellationToken cancellationToken)
    {
        var e = await db.SocialEvents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        if (e.Status != SocialStatus.Open) return Problem("This event isn't open: reopen it to send invitations.");
        return await SendAsync(request, user, db, email, audit, clock, emailSignal, e, cancellationToken);
    }

    // ---- writing to the guests (David, 1 Dec 2026) -----------------------------------------------------------------

    /// <summary>The answers asked for, or null when none of them is one.</summary>
    private static List<AttendeeStatus>? Groups(IEnumerable<string>? statuses)
    {
        var chosen = GuestGroups.Where(g => (statuses ?? []).Contains(g.Status.ToString())).Select(g => g.Status).ToList();
        return chosen.Count == 0 ? null : chosen;
    }

    /// <summary>Everyone already invited (or who answered) whose answer is one of these, by name.</summary>
    private static async Task<List<Party>> GuestsAsync(PaddocksideDbContext db, Guid id, List<AttendeeStatus> groups, CancellationToken cancellationToken)
    {
        var ids = await db.SocialAttendees.AsNoTracking()
            .Where(a => a.SocialEventId == id && groups.Contains(a.Status) && (a.MailoutId != null || a.Status != AttendeeStatus.Invited))
            .Select(a => a.PartyId).ToListAsync(cancellationToken);
        return (await db.Parties.AsNoTracking().Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken)).OrderBy(p => p.DisplayName).ToList();
    }

    private static string Who(List<AttendeeStatus> groups) => string.Join(" · ", GuestGroups.Where(g => groups.Contains(g.Status)).Select(g => g.Label));

    /// <summary>Who a message to these answers goes to and who it can't reach, with a subject to start from. Sends nothing.</summary>
    private static async Task<IResult> MessageDraft(Guid id, string? statuses, ClaimsPrincipal user, PaddocksideDbContext db, IEmailSender email, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        var groups = Groups(statuses?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) ?? [];
        var parties = groups.Count == 0 ? [] : await GuestsAsync(db, id, groups, cancellationToken);
        var last = await db.Mailouts.AsNoTracking().Where(m => m.SocialEventId == id).OrderByDescending(m => m.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var mine = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var person)
            ? await db.StaffSignatures.AsNoTracking().SingleOrDefaultAsync(s => s.PersonId == person, cancellationToken)
            : null;
        var signature = last?.Signature ?? (mine is { Text.Length: > 0 } ? mine.Text : $"Kind regards,\n{(mine?.Name is { } name ? $"{name}\n" : "")}{tenant.Name}");
        return Results.Ok(new InvitationDraft($"{e.Title}: ", "", signature,
            parties.Where(p => Excluded(p) is null).Select(p => new Guest(p.Id, p.DisplayName, EmailList.Join(p.SendableEmails))).ToList(),
            parties.Where(p => Excluded(p) is not null).Select(p => new LeftOut(p.DisplayName, Excluded(p)!)).ToList(),
            !email.CanBroadcast ? "Messages can't be sent yet: Postmark's broadcast stream needs setting up first." : null));
    }

    /// <summary>The message as the first guest it goes to would get it, buttons and all if they're still to decide. Nothing is saved or sent.</summary>
    private static async Task<IResult> MessageSample(Guid id, GuestMessageRequest request, ClaimsPrincipal user, PaddocksideDbContext db, OwnerEmailRenderer renderer,
        IOptions<EmailOptions> options, HttpRequest http, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var first = Groups(request.Statuses) is { } groups ? (await GuestsAsync(db, id, groups, cancellationToken)).FirstOrDefault(p => Excluded(p) is null) : null;
        var status = first is null ? (AttendeeStatus?)null
            : await db.SocialAttendees.AsNoTracking().Where(a => a.SocialEventId == id && a.PartyId == first.Id).Select(a => (AttendeeStatus?)a.Status).SingleOrDefaultAsync(cancellationToken);
        var link = $"{Account.Branding.BaseUrl(options.Value, http)}/email-preview";
        string Or(string? text, string instead) => string.IsNullOrWhiteSpace(text) ? instead : text;
        try
        {
            var (body, html) = Formatted.Read(request.Body, request.BodyHtml);
            var mailout = new Mailout(tenant.Id, Or(request.Subject, e.Title), Or(body, "(No message yet.)"), Mailout.GuestsPrefix, "", clock.GetUtcNow(), null, request.Signature);
            mailout.SetFormatted(html);
            return Results.Ok(new InvitationSample(renderer.RenderMailout(tenant, mailout, first ?? new Party(tenant.Id, "Guest"), link,
                new RsvpBlock(e.Title, When(e), e.Venue, link, link, link, status is AttendeeStatus.Invited or AttendeeStatus.Maybe)).Html));
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }
    }

    /// <summary>
    /// A message to the guests by their answer (parking, a change of time, a last call to those who said maybe): it goes
    /// like the invitation, from the business with its look, shows the event, and replies land here. It invites nobody new.
    /// </summary>
    private static async Task<IResult> Message(Guid id, GuestMessageRequest request, ClaimsPrincipal user, PaddocksideDbContext db, IEmailSender email, AuditLog audit,
        TimeProvider clock, EmailDispatchSignal emailSignal, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))) return Forbidden();
        var e = await db.SocialEvents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        if (Groups(request.Statuses) is not { } groups) return Problem("Choose whose answers it goes to.");
        var guests = await GuestsAsync(db, id, groups, cancellationToken);
        if (guests.Count == 0) return Problem("Nobody invited has that answer.");
        var mailout = new MailoutRequest(request.Subject ?? "", request.Body ?? "", null, null, guests.Select(p => p.Id).ToList(), null, request.Signature, request.AttachmentIds, request.BodyHtml);
        return await SendAsync(mailout, user, db, email, audit, clock, emailSignal, e, cancellationToken, Who(groups));
    }

    /// <param name="Attendee">Their line on the event; null when staff took them off it, and the link doesn't put them back.</param>
    private sealed record Found(PaddocksideDbContext Db, Tenant Tenant, SocialEvent Event, SocialAttendee? Attendee, Party Party);

    private static string TakenOffPage(SocialEvent e) =>
        $"<p>You're not on the list for {E(e.Title)}. If you'd like to come, reply to the invitation and we'll sort it out.</p>";

    /// <summary>The recipient, their event and their line on it, from the token in their invitation.</summary>
    private static async Task<Found?> FindAsync(TenantScopedDb tenants, string slug, string token, CancellationToken cancellationToken)
    {
        if (!RoutingToken.IsWellFormed(token) || await tenants.TenantIdForSlugAsync(slug, cancellationToken) is not { } tenantId) return null;
        var db = tenants.For(tenantId);
        if (await db.Tenants.AnyAsync(t => t.ClosedAt != null, cancellationToken)) { await db.DisposeAsync(); return null; }
        var recipient = await db.MailoutRecipients.SingleOrDefaultAsync(r => r.Token == token, cancellationToken);
        var mailout = recipient is null ? null : await db.Mailouts.SingleAsync(m => m.Id == recipient.MailoutId, cancellationToken);
        var e = mailout?.SocialEventId is { } eventId ? await db.SocialEvents.SingleAsync(x => x.Id == eventId, cancellationToken) : null;
        if (recipient is null || e is null) { await db.DisposeAsync(); return null; }
        var party = await db.Parties.SingleAsync(p => p.Id == recipient.PartyId, cancellationToken);
        var attendee = await db.SocialAttendees.SingleOrDefaultAsync(a => a.SocialEventId == e.Id && a.PartyId == party.Id, cancellationToken);
        if (attendee is null && await db.SocialTakenOffs.AnyAsync(t => t.SocialEventId == e.Id && t.PartyId == party.Id, cancellationToken))
            return new Found(db, await db.Tenants.SingleAsync(cancellationToken), e, null, party);
        if (attendee is null) { attendee = new SocialAttendee(e, party, DateTimeOffset.UtcNow, mailout!.Id); db.SocialAttendees.Add(attendee); }
        return new Found(db, await db.Tenants.SingleAsync(cancellationToken), e, attendee, party);
    }

    /// <summary>Their answer, ready to confirm: the choice they clicked, how many places, and a note. Opening it changes nothing.</summary>
    private static async Task<IResult> ReplyPage(string slug, string token, string? answer, TenantScopedDb tenants, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await FindAsync(tenants, slug, token, cancellationToken) is not { } found) return Page("Link not recognised", "<p>This link isn't one we know. Reply to the invitation instead and we'll sort it out.</p>");
        await using var _ = found.Db;
        if (found.Attendee is null) return Page(found.Event.Title, TakenOffPage(found.Event));
        var (tenant, e, a) = (found.Tenant, found.Event, found.Attendee);
        if (e.Status != SocialStatus.Open) return Page(e.Title, $"<p>{E(e.Title)} is {(e.Status == SocialStatus.Cancelled ? "cancelled" : "no longer taking replies")}. If you need to change anything, reply to the invitation.</p>");

        var chosen = answer is "Coming" or "Maybe" or "NotComing" ? answer : a.Status is AttendeeStatus.Invited or AttendeeStatus.Waiting ? "Coming" : a.Status.ToString();
        string Choice(string value, string label) =>
            $"<label style=\"display:block;margin:0 0 8px;\"><input type=\"radio\" name=\"answer\" value=\"{value}\"{(chosen == value ? " checked" : "")} style=\"width:20px;height:20px;vertical-align:-4px;margin-right:8px;\">{label}</label>";
        var places = string.Join("", Enumerable.Range(1, Math.Max(UsualPlaces, a.Places)).Select(n => $"<option value=\"{n}\"{(n == a.Places ? " selected" : "")}>{n}</option>"));
        var now = a.Status == AttendeeStatus.Invited ? "" : $"<p class=\"note\">At the moment you're down as: {E(SocialAttendee.Label(a.Status))}{(a.Counts ? $", {a.Places} {(a.Places == 1 ? "place" : "places")}" : "")}.</p>";
        return Page(e.Title, $"""
            <p>{E(When(e))}{(e.Venue is null ? "" : $"<br>{E(e.Venue)}")}</p>
            {now}
            <form method="post">
              <fieldset style="border:0;padding:0;margin:0 0 16px;">{Choice("Coming", "I'll come")}{Choice("Maybe", "Maybe")}{Choice("NotComing", "Can't make it")}</fieldset>
              <label for="places" style="display:block;font-weight:600;margin-bottom:4px;">How many places (you and anyone coming with you)</label>
              <select id="places" name="places" style="font:inherit;min-height:44px;padding:0 12px;margin-bottom:16px;border-radius:8px;">{places}</select>
              <label for="note" style="display:block;font-weight:600;margin-bottom:4px;">Anything we should know (optional)</label>
              <input id="note" name="note" maxlength="300" value="{E(a.Note ?? "")}" placeholder="Partner's name, dietary needs" style="font:inherit;width:100%;box-sizing:border-box;min-height:44px;padding:0 12px;margin-bottom:16px;border:1px solid {Paddockside.Infrastructure.Email.PageColours.Field};border-radius:8px;">
              <button type="submit">Send my reply</button>
            </form>
            <p class="note">From {E(tenant.Name)}. You can change your reply with this link until the day.</p>
            """);
    }

    private static async Task<IResult> ReplyNow(string slug, string token, HttpRequest request, TenantScopedDb tenants, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (await FindAsync(tenants, slug, token, cancellationToken) is not { } found) return Page("Link not recognised", "<p>This link isn't one we know.</p>");
        await using var db = found.Db;
        if (found.Attendee is null) return Page(found.Event.Title, TakenOffPage(found.Event));
        var (tenant, e, a, party) = (found.Tenant, found.Event, found.Attendee, found.Party);
        if (e.Status != SocialStatus.Open) return Page(e.Title, "<p>Replies for this event have closed. Reply to the invitation if you need to change anything.</p>");

        var form = request.HasFormContentType ? await request.ReadFormAsync(cancellationToken) : null;
        if (!Enum.TryParse<AttendeeStatus>(form?["answer"].ToString(), out var answer) || answer is AttendeeStatus.Invited or AttendeeStatus.Waiting)
            return Page(e.Title, "<p>Choose whether you're coming, then send your reply.</p>");
        var places = int.TryParse(form!["places"].ToString(), out var p) ? p : 1;

        var left = await PlacesLeftAsync(db, e, a, cancellationToken);
        try
        {
            a.Answer(answer, places, form["note"].ToString(), left, "them", clock.GetUtcNow());
        }
        catch (DomainException ex)
        {
            return Page(e.Title, $"<p>{E(ex.Message)}</p>");
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(tenant.Id, "social.reply", $"{party.DisplayName}: {SocialAttendee.Label(a.Status)} to \"{e.Title}\"{(a.Counts ? $" ({a.Places})" : "")}",
            "SocialEvent", e.Id, cancellationToken: cancellationToken);
        var thanks = a.Status switch
        {
            AttendeeStatus.Coming => $"<p>Thanks, {E(party.FirstName)}: you're down for {a.Places} {(a.Places == 1 ? "place" : "places")} at {E(e.Title)}.</p><p>{E(When(e))}{(e.Venue is null ? "" : $"<br>{E(e.Venue)}")}</p>",
            AttendeeStatus.Waiting => $"<p>Thanks, {E(party.FirstName)}. {E(e.Title)} is full at the moment, so you're on the waiting list for {a.Places} {(a.Places == 1 ? "place" : "places")}. We'll be in touch if places come up.</p>",
            AttendeeStatus.Maybe => $"<p>Thanks, {E(party.FirstName)}: you're down as a maybe. Use the same link to confirm when you know.</p>",
            _ => $"<p>Thanks for letting us know, {E(party.FirstName)}. Sorry you can't make it.</p>",
        };
        return Page(e.Title, thanks + "<p class=\"note\">You can change your reply with the link in your invitation.</p>");
    }

    /// <summary>The places not taken by anyone else coming; null when there's no limit.</summary>
    internal static async Task<int?> PlacesLeftAsync(PaddocksideDbContext db, SocialEvent e, SocialAttendee a, CancellationToken cancellationToken)
    {
        if (e.Places is not { } total) return null;
        var taken = await db.SocialAttendees.Where(x => x.SocialEventId == e.Id && x.Id != a.Id && x.Status == AttendeeStatus.Coming).SumAsync(x => x.Places, cancellationToken);
        return Math.Max(0, total - taken);
    }

    private static (SocialKind Kind, DateTimeOffset Starts, DateTimeOffset? Ends) Parse(SocialRequest request)
    {
        if (!Enum.TryParse<SocialKind>(request.Kind, out var kind)) throw new DomainException("Choose what kind of event it is.");
        if (!DateOnly.TryParseExact(request.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) throw new DomainException("Choose the date.");
        var time = TimeOnly.MinValue;
        if (!string.IsNullOrWhiteSpace(request.Time) && !TimeOnly.TryParseExact(request.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
            throw new DomainException("The time isn't a time.");
        DateTimeOffset? ends = null;
        if (!string.IsNullOrWhiteSpace(request.EndDate))
        {
            if (!DateOnly.TryParseExact(request.EndDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)) throw new DomainException("The end date isn't a date.");
            ends = Words.FromLocal(end.ToDateTime(TimeOnly.MinValue));
        }

        return (kind, Words.FromLocal(date.ToDateTime(time)), ends);
    }

    internal static SocialSummary Summary(SocialEvent e, IReadOnlyCollection<SocialAttendee> attendees, DateTimeOffset now)
    {
        var last = e.EndsAt ?? e.StartsAt;
        return new SocialSummary(e.Id, e.Title, e.Kind.ToString(), SocialEvent.Label(e.Kind), When(e), Words.Local(e.StartsAt).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            e.Venue, e.Places, attendees.Where(a => a.Counts).Sum(a => a.Places), attendees.Count(a => a.Status == AttendeeStatus.Invited && !a.NotInvitedYet),
            attendees.Where(a => a.Status == AttendeeStatus.Waiting).Sum(a => a.Places), e.Status.ToString(),
            Words.Local(last).Date < Words.Local(now).Date, attendees.Count(a => a.NotInvitedYet), null, e.IsArchived(now),
            e.ArchivedAt is { } at ? $"Archived {Formatting.Words.Day(at, now)}" : e.IsArchived(now) ? "Archived 30 days after it ended" : null);
    }

    /// <summary>"Saturday 12 December 2026, 12:30 pm", or "Tuesday 3 November 2026 to Friday 6 November 2026" for a tour.</summary>
    internal static string When(SocialEvent e)
    {
        var start = Words.Local(e.StartsAt);
        string Day(DateTimeOffset at) => Words.Local(at).ToString("dddd d MMMM yyyy", Culture);
        return Day(e.StartsAt) + (start.TimeOfDay == TimeSpan.Zero ? "" : $", {Words.Time(e.StartsAt)}")
               + (e.EndsAt is { } end && Day(end) != Day(e.StartsAt) ? $" to {Day(end)}" : "");
    }

    private static int Rank(AttendeeStatus status) => status switch
    {
        AttendeeStatus.Coming => 0,
        AttendeeStatus.Waiting => 1,
        AttendeeStatus.Maybe => 2,
        AttendeeStatus.Invited => 3,
        _ => 4,
    };

    private static IResult Forbidden() => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can read social events but not change them.");

    private static IResult Problem(string title) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);
}
