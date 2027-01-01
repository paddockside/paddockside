using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Account;
using Paddockside.Api.Formatting;
using Paddockside.Api.Horses;
using Paddockside.Api.Security;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;
using DomainEvent = Paddockside.Domain.Event;

namespace Paddockside.Api.Events;

/// <summary>
/// The event page (search-reporting.md §3, event stream): one event's items, newest first, and writing to it.
/// Staff only; the owner view arrives with the owner portal.
/// </summary>
public static class EventEndpoints
{
    public sealed record FieldView(string Label, string Value, string? Was);

    /// <param name="Answer">What this owner answered the message's question ("Answered 2 tickets"), shown with their reply.</param>
    public sealed record ReplyView(string Author, string Channel, string At, string Body, string? Answer = null);

    public sealed record RecipientView(string Name, string Channel, string Status, string? Note);

    public sealed record ItemView(
        Guid Id,
        string Kind,
        string Scope,
        string At,
        string? Title,
        string Body,
        string? Author,
        string? Step,
        string? Source,
        IReadOnlyList<FieldView> Fields,
        string? Correction,
        string? Audience,
        IReadOnlyList<ReplyView> Replies,
        IReadOnlyList<RecipientView> Recipients,
        PromptView? Prompt = null,
        bool CanReplyToSender = false,
        string? Channel = null,
        IReadOnlyList<MediaView>? Media = null,
        string? Shared = null,
        string? FromRole = null,
        bool CanTagSender = false,
        string? SendOnStep = null,
        bool AwaitingReply = false,
        string? BodyHtml = null);

    /// <summary>One photo, video or voice note; its file is at /api/media/{Id}.</summary>
    public sealed record MediaView(Guid Id, string Kind, string ContentType, string FileName, long Length);

    internal static MediaView ToView(MediaAsset a) => new(a.Id, a.Kind.ToString(), a.ContentType, a.FileName, a.Length);

    /// <summary>A message's question, with the tally: totals, then each owner's answer and how it was given.</summary>
    public sealed record PromptView(string Kind, string Question, IReadOnlyList<string> Answers, string Summary,
        IReadOnlyList<TallyCount> Counts, IReadOnlyList<PromptOwnerView> Owners);

    public sealed record TallyCount(string Answer, int Count);

    public sealed record PromptOwnerView(Guid PartyId, string Name, string? Answer, string? How, string? At);

    public sealed record OwnerOption(Guid Id, string Name);

    public sealed record EventPage(
        HorseEndpoints.EventSummary Event,
        Guid HorseId,
        string HorseName,
        IReadOnlyList<ItemView> Items,
        IReadOnlyList<string> StepOptions,
        IReadOnlyList<OwnerOption> Owners,
        IReadOnlyDictionary<string, PromptRequest> StepPrompts,
        string? Tickets = null,
        RaceDayView? RaceDay = null,
        IReadOnlyList<FactEndpoints.FactTemplate>? FactTemplates = null,
        IReadOnlyList<string>? FactSources = null,
        string? Closed = null);

    /// <param name="Kind">Count, YesNo or Choice.</param>
    public sealed record PromptRequest(string Kind, string Question, IReadOnlyList<string>? Options, int? Max);

    /// <param name="Audience">Owners, Trainer or InternalNote: one class only (D12).</param>
    public sealed record ComposeRequest(string Audience, string Scope, string? Step, string Channel, IReadOnlyList<Guid>? NamedParties, string Body,
        PromptRequest? Prompt = null, string? BodyHtml = null);

    /// <summary>Staff recording an owner's answer for them, e.g. from a phone call.</summary>
    public sealed record AnswerRequest(Guid PartyId, string Value);

    public sealed record Posted(Guid Id, int Recipients);

    /// <param name="Photos">Photos, video or a voice note shared with owners, rather than a message.</param>
    public sealed record RecipientsRequest(string Scope, string? Step, string Channel, IReadOnlyList<Guid>? NamedParties, bool Photos = false);

    /// <param name="How">"Email", "Email and text", "On their page only".</param>
    public sealed record Going(Guid PartyId, string Name, string How);

    public sealed record LeftOut(Guid PartyId, string Name, string Why);

    /// <param name="Category">The kind of update it counts as, which owners can switch off: "Nominations and entries".</param>
    /// <param name="ToConfirm">Owners still on "share to confirm", who are sent nothing until their share is set.</param>
    public sealed record Recipients(string Category, IReadOnlyList<Going> Going, IReadOnlyList<LeftOut> LeftOut, int ToConfirm);

    /// <summary>A race's details for the day, for owners; null for other event types.</summary>
    public sealed record RaceDayView(string? Gate, string? Dining, string? Note);

    private static readonly string[] CanPost = [nameof(MemberRole.Coordinator), nameof(MemberRole.Manager), nameof(MemberRole.TenantAdmin)];

    public static void MapEventEndpoints(this IEndpointRouteBuilder app)
    {
        var events = app.MapGroup("/api/events").RequireAuthorization(StaffPolicy.Name);
        events.MapGet("/{id:guid}", GetEvent);
        events.MapPost("/{id:guid}/items", Post);
        events.MapPost("/{id:guid}/recipients", RecipientsAsync);
        events.MapPost("/{id:guid}/items/{itemId:guid}/answers", RecordAnswer);
        events.MapGet("/{id:guid}/as-owner/{partyId:guid}", AsOwner);
    }

    /// <summary>
    /// "View as an owner": the event exactly as one of the horse's owners sees it in the portal, built by the same code
    /// as their page. Read-only; it marks nothing as seen.
    /// </summary>
    private static async Task<IResult> AsOwner(Guid id, Guid partyId, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        if (!await db.Parties.AnyAsync(p => p.Id == partyId, cancellationToken)) return Results.NotFound();
        return await Owners.OwnerEndpoints.EventPageForAsync(partyId, id, db, clock.GetUtcNow(), cancellationToken) is { } page
            ? Results.Ok(page)
            : Results.NotFound();
    }

    private static async Task<IResult> GetEvent(Guid id, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var e = await db.Events.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();

        var horse = await db.Horses.AsNoTracking().Include(h => h.ManagementPeriods).Include(h => h.Interests).AsSplitQuery()
            .SingleAsync(h => h.Id == e.HorseId, cancellationToken);
        var items = await db.StreamItems.AsNoTracking().Where(i => i.EventId == id).ToListAsync(cancellationToken);
        var itemIds = items.Select(i => i.Id).ToList();
        var deliveries = await db.Deliveries.AsNoTracking().Where(d => itemIds.Contains(d.StreamItemId)).ToListAsync(cancellationToken);
        var partyIds = deliveries.Select(d => d.PartyId).Concat(horse.Interests.Select(i => i.PartyId)).Distinct().ToList();
        var answers = (await db.PromptAnswers.AsNoTracking().Where(a => itemIds.Contains(a.StreamItemId)).ToListAsync(cancellationToken)).ToLookup(a => a.StreamItemId);
        var media = (await db.MediaAssets.AsNoTracking().Where(a => itemIds.Contains(a.StreamItemId)).OrderBy(a => a.CreatedAt).ToListAsync(cancellationToken))
            .ToLookup(a => a.StreamItemId);
        // An email's photos that staff shared with owners: when, in words, on the email.
        var sharedFrom = media.SelectMany(g => g).Where(a => a.SharedFromId != null)
            .GroupBy(a => a.SharedFromId!.Value).ToDictionary(g => g.Key, g => g.Min(a => a.CreatedAt));
        partyIds = partyIds.Concat(answers.SelectMany(g => g).Select(a => a.PartyId)).Distinct().ToList();
        var parties = await db.Parties.AsNoTracking().Where(p => partyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.DisplayName, cancellationToken);
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);

        var now = clock.GetUtcNow();
        var type = EventTypes.Find(e.EventType);
        string? StepLabel(string? code) => code is null ? null : type.Steps.FirstOrDefault(s => s.Code == code)?.Label ?? code;

        var byId = items.ToDictionary(i => i.Id);
        var superseded = items.Where(i => i.SupersedesId is not null).Select(i => i.SupersedesId!.Value).ToHashSet();
        var replies = items.Where(i => i.InReplyToId is not null).ToLookup(i => i.InReplyToId!.Value);
        // Who the horse's emails come from: its trainer, vet, authority, clubs (ContactEndpoints).
        var roles = (await db.HorseContacts.AsNoTracking().Where(c => c.HorseId == horse.Id && c.To == null).ToListAsync(cancellationToken))
            .GroupBy(c => c.PartyId).ToDictionary(g => g.Key, g => g.Select(c => c.Role).Order().First());
        ContactRole? RoleOf(StreamItem i) => i.AuthorPartyId is { } a && roles.TryGetValue(a, out var r) ? r : null;
        // A trainer's email goes on to owners on the owners' step of the one it's filed under ("Pre-race update"), or none.
        string? SendOn(StreamItem i) => RoleOf(i) == ContactRole.Trainer
            ? (EventTypes.OwnerStepFor(i.StepCode) is { } owners ? StepLabel(owners) : "")
            : null;

        // Client messages here nobody has answered yet: marked, with a way to say none is needed (David, 1 Dec 2026).
        var awaiting = (await Horses.WaitingReplies.ForAsync(db, horse.Id, cancellationToken)).Where(w => w.EventId == e.Id).Select(w => w.ItemId).ToHashSet();

        var views = items
            .Where(i => i.InReplyToId is null && !superseded.Contains(i.Id))
            .OrderByDescending(i => i.OccurredAt)
            .Select(i =>
            {
                var fields = i.Fields.Select(f => new FieldView(f.Label, f.Value, WasValue(i, f, byId))).ToList();
                var itemDeliveries = deliveries.Where(d => d.StreamItemId == i.Id).ToList();
                return new ItemView(
                    i.Id,
                    i.Kind.ToString(),
                    i.Scope.ToString(),
                    Words.DayAndTime(i.OccurredAt, now),
                    i.Title,
                    i.Body,
                    i.AuthorName,
                    StepLabel(i.StepCode),
                    i.Source,
                    fields,
                    i.SupersedesId is null ? null
                        : $"Corrected by {i.Source} on {Words.DayAndTime(i.OccurredAt, now)}{(i.CorrectionNote is null ? "" : $" ({i.CorrectionNote})")}",
                    i.Kind == StreamItemKind.Message && i.Direction == StreamItemDirection.Outbound
                        ? $"{Audience(i.Scope)} ({itemDeliveries.Count})"
                        : null,
                    replies[i.Id].OrderBy(r => r.OccurredAt)
                        .Select(r => new ReplyView(r.AuthorName ?? "Unknown sender", r.Channel ?? "email", Words.Recently(r.OccurredAt, now), r.Body,
                            AnswerWords(i, answers[i.Id].FirstOrDefault(a => a.PartyId == r.AuthorPartyId))))
                        .ToList(),
                    itemDeliveries
                        .OrderBy(d => parties.GetValueOrDefault(d.PartyId))
                        .Select(d => new RecipientView(parties.GetValueOrDefault(d.PartyId) ?? "Unknown", Channel(d.Channel), d.Status.ToString(), d.Note))
                        .ToList(),
                    i.Prompt is null ? null : Tally(i, tenant, horse, answers[i.Id].ToList(), parties, now),
                    i is { Kind: StreamItemKind.Message, Direction: StreamItemDirection.Inbound },
                    i.Direction == StreamItemDirection.Inbound ? i.Channel : null,
                    media[i.Id].Select(ToView).ToList(),
                    media[i.Id].Select(a => sharedFrom.TryGetValue(a.Id, out var at) ? at : (DateTimeOffset?)null).Min() is { } shared
                        ? $"Shared with owners {Words.Recently(shared, now).ToLowerInvariant()}" : null,
                    i.Direction == StreamItemDirection.Inbound && RoleOf(i) is { } role ? HorseContact.Label(role) : null,
                    i is { Direction: StreamItemDirection.Inbound, InReplyToId: null } && i.Channel is not null && RoleOf(i) is null,
                    i is { Direction: StreamItemDirection.Inbound, InReplyToId: null } ? SendOn(i) : null,
                    awaiting.Contains(i.Id) || replies[i.Id].Any(r => awaiting.Contains(r.Id)),
                    Formatted.Show(i.BodyHtml));
            })
            .ToList();

        var period = horse.CurrentManagementPeriod;
        var owners = period is null ? [] : horse.Interests
            .Where(i => i.ManagementPeriodId == period.Id && i.IsActive)
            .Select(i => i.PartyId).Distinct()
            .Select(pid => new OwnerOption(pid, parties.GetValueOrDefault(pid) ?? "Unknown"))
            .OrderBy(o => o.Name)
            .ToList();

        var summary = HorseEndpoints.Summarise(e, items.Select(i => i.StepCode), items.Count == 0 ? null : items.Max(i => i.OccurredAt), now);
        var stepPrompts = type.Steps.Where(s => s.Prompt is not null)
            .ToDictionary(s => s.Label, s => ToRequest(s.Prompt!));
        // Race starts carry owners tickets: the one-line state, linking to the allocation screen.
        string? tickets = null;
        if (e.EventType == EventTypes.RaceStart.Code)
        {
            var allocation = await db.TicketAllocations.AsNoTracking().SingleOrDefaultAsync(a => a.EventId == id, cancellationToken);
            var question = items.Where(i => i.StepCode == "TICKETS" && i.InReplyToId == null && i.Prompt is { Kind: PromptKind.Count }).MaxBy(i => i.OccurredAt);
            var asked = question is null ? 0 : answers[question.Id].Sum(a => int.Parse(a.Value));
            tickets = TicketEndpoints.Summary(allocation?.Available, asked, allocation?.Given ?? 0);
        }

        return Results.Ok(new EventPage(summary, horse.Id, horse.Name, views, type.Steps.Select(s => s.Label).ToList(), owners, stepPrompts, tickets,
            e.EventType == EventTypes.RaceStart.Code ? new RaceDayView(e.Gate, e.Dining, e.RaceDayNote) : null,
            FactEndpoints.For(type), FactEndpoints.Sources,
            e is { Status: EventStatus.Closed, ClosedAt: { } closedAt }
                ? e.ClosedBy == DomainEvent.ByItself ? $"Archived {Words.Day(closedAt, now)}: it was finished, with nothing new since. Posting on it brings it back."
                : $"Closed {Words.Day(closedAt, now)}{(e.ClosedBy is null ? "" : $" by {e.ClosedBy}")}{(e.CloseReason is null ? "." : $": {e.CloseReason}")}"
                : null));
    }

    /// <summary>
    /// Who a message (or photos) would go to before it is sent, and who it won't reach and why, worked out exactly as the
    /// send does (OutboundQueue.PlanAsync). Nothing is saved.
    /// </summary>
    private static async Task<IResult> RecipientsAsync(Guid id, RecipientsRequest request, PaddocksideDbContext db, TimeProvider clock, ISmsSender texts,
        CancellationToken cancellationToken)
    {
        var e = await db.Events.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        var horse = await db.Horses.AsNoTracking().Include(h => h.ManagementPeriods).Include(h => h.Interests).AsSplitQuery()
            .SingleAsync(h => h.Id == e.HorseId, cancellationToken);
        // The event page's photos and video always go by each person's preference.
        return await RecipientsForAsync(horse, e, request.Photos ? request with { Channel = "Preferred" } : request, db, clock.GetUtcNow(), texts, cancellationToken);
    }

    internal static async Task<IResult> RecipientsForAsync(Horse horse, DomainEvent e, RecipientsRequest request, PaddocksideDbContext db, DateTimeOffset now, ISmsSender texts,
        CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<StreamItemScope>(request.Scope, out var scope) || scope is not (StreamItemScope.Owners or StreamItemScope.OwnersAtTheTime or StreamItemScope.NamedParties))
            return Problem("Choose who can see it.");
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var stepCode = string.IsNullOrWhiteSpace(request.Step) ? null
            : EventTypes.Find(e.EventType).Steps.FirstOrDefault(s => s.Label == request.Step || s.Code == request.Step)?.Code;

        // The message as it would be, never saved: the access rule and the categories need its scope, step and date.
        if (scope == StreamItemScope.NamedParties && request.NamedParties is not { Count: > 0 }) return Problem("Choose at least one owner.");
        var named = scope == StreamItemScope.NamedParties ? request.NamedParties : null;
        var draft = request.Photos
            ? StreamItem.Media(horse, e, null, null, scope, now, "Staff", named)
            : StreamItem.Message(horse, e, null, "(not sent)", scope, now, "Staff", named, stepCode);
        var channel = ToChannel(request.Channel);
        var plan = await OutboundQueue.PlanAsync(db, tenant, horse, e, draft, channel, texts.IsConfigured, cancellationToken);

        var period = horse.CurrentManagementPeriod;
        var toConfirm = period is null ? 0 : horse.Interests
            .Where(i => i.ManagementPeriodId == period.Id && i.State == InterestState.Pending && i.PartyId != tenant.HousePartyId).Select(i => i.PartyId).Distinct().Count();
        return Results.Ok(new Recipients(
            NotificationCategories.For(draft, e).Label,
            plan.Where(r => r.Why is null).OrderBy(r => r.Party.DisplayName).Select(r => new Going(r.Party.Id, r.Party.DisplayName, How(r.Channels))).ToList(),
            plan.Where(r => r.Why is not null).OrderBy(r => r.Party.DisplayName).Select(r => new LeftOut(r.Party.Id, r.Party.DisplayName, r.Why!)).ToList(),
            toConfirm));
    }

    private static string How(IReadOnlySet<DeliveryChannel> channels) => channels.Order().ToList() switch
    {
        [DeliveryChannel.Email, DeliveryChannel.Sms] => "Email and text",
        [DeliveryChannel.Email] => "Email",
        [DeliveryChannel.Sms] => "Text",
        _ => "On their page only",
    };

    private static async Task<IResult> Post(
        Guid id,
        ComposeRequest request,
        ClaimsPrincipal user,
        PaddocksideDbContext db,
        TimeProvider clock,
        EmailDispatchSignal emailSignal,
        ISmsSender texts,
        CancellationToken cancellationToken)
    {
        if (!CanPost.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can read events but not post to them.");

        var e = await db.Events.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        var horse = await db.Horses.Include(h => h.ManagementPeriods).Include(h => h.Interests).AsSplitQuery()
            .SingleAsync(h => h.Id == e.HorseId, cancellationToken);
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        var author = await StaffNames.AuthorAsync(user, db, cancellationToken);
        var (problem, item, deliveries) = await PrepareAsync(e, horse, tenant, request, author, db, texts, clock.GetUtcNow(), cancellationToken);
        if (problem is not null) return problem;
        item?.SentBy(StaffNames.PersonOf(user)); // so a reply to it is in their own summary email

        e.RecordActivity();
        await db.SaveChangesAsync(cancellationToken);
        if (deliveries.Count > 0) emailSignal.Notify();
        return Results.Created($"/api/events/{id}", new Posted(item!.Id, deliveries.Count));
    }

    /// <summary>A message, question or note on an event, checked and added but not saved; or why not.</summary>
    internal static async Task<(IResult? Problem, StreamItem? Item, IReadOnlyList<Delivery> Deliveries)> PrepareAsync(DomainEvent e, Horse horse, Tenant tenant, ComposeRequest request,
        string author, PaddocksideDbContext db, ISmsSender texts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        (IResult?, StreamItem?, IReadOnlyList<Delivery>) Refused(string title) => (Problem(title), null, []);
        var (plain, html) = Formatted.Read(request.Body, request.BodyHtml);
        request = request with { Body = plain };

        // Nothing is sent from a draft (event-library.md §2); staff notes are fine.
        if (e.Status == EventStatus.Draft && request.Audience != "InternalNote")
            return Refused("This event is still a draft: owners can't see it and nothing is sent. Open it first, or add a staff note.");
        // A question can be the whole message; anything else needs words.
        if (string.IsNullOrWhiteSpace(request.Body) && !(request.Audience == "Owners" && request.Prompt is not null)) return Refused("Write something first.");

        var type = EventTypes.Find(e.EventType);
        string? stepCode = null;
        if (!string.IsNullOrWhiteSpace(request.Step))
        {
            stepCode = type.Steps.FirstOrDefault(s => s.Label == request.Step || s.Code == request.Step)?.Code;
            if (stepCode is null) return Refused("That step is not part of this event.");
        }

        if (!Enum.TryParse<StreamItemScope>(request.Scope, out var scope)) return Refused("Choose who can see it.");

        StreamItem item;
        IReadOnlyList<Delivery> deliveries = [];
        switch (request.Audience)
        {
            case "InternalNote":
                if (scope != StreamItemScope.Internal) return Refused("A staff note is internal.");
                item = StreamItem.Note(horse, e, request.Body.Trim(), now, author, stepCode);
                break;

            case "Owners":
                if (scope is not (StreamItemScope.Owners or StreamItemScope.OwnersAtTheTime or StreamItemScope.NamedParties))
                    return Refused("A message to owners must be visible to owners.");
                var named = request.NamedParties ?? [];
                if (scope == StreamItemScope.NamedParties)
                {
                    var current = horse.CurrentManagementPeriod is { } period
                        ? horse.Interests.Where(i => i.ManagementPeriodId == period.Id && i.IsActive).Select(i => i.PartyId).ToHashSet()
                        : [];
                    if (named.Count == 0 || !named.All(current.Contains)) return Refused("Choose at least one current owner.");
                }

                MessagePrompt? prompt = null;
                if (request.Prompt is { } asked)
                {
                    if (!Enum.TryParse<PromptKind>(asked.Kind, out var kind)) return Refused("Choose what kind of answer you want.");
                    try
                    {
                        prompt = MessagePrompt.Create(kind, asked.Question ?? "", asked.Options ?? [], asked.Max ?? 10);
                    }
                    catch (DomainException ex)
                    {
                        return Refused(ex.Message);
                    }
                }

                item = StreamItem.Message(horse, e, null, (request.Body ?? "").Trim(), scope, now, author, scope == StreamItemScope.NamedParties ? named : null, stepCode, prompt);
                // Recipients are worked out now, at send time, and each gets its own routing token (messaging-channels.md §1).
                db.StreamItems.Add(item);
                deliveries = await OutboundQueue.QueueAsync(db, tenant, horse, e, item, ToChannel(request.Channel), texts.IsConfigured, now, cancellationToken);
                break;

            case "Trainer":
                if (scope != StreamItemScope.Trainer) return Refused("A message to the trainer is scoped to the trainer.");
                // The trainer becomes a recipient once party roles exist; until then it is recorded, not sent.
                item = StreamItem.Message(horse, e, null, request.Body.Trim(), scope, now, author, stepCode: stepCode);
                break;

            default:
                return Refused("Choose who to send it to.");
        }

        item.SetFormatted(html);
        if (db.Entry(item).State == EntityState.Detached) db.StreamItems.Add(item);
        return (null, item, deliveries);
    }

    /// <summary>For a corrected fact, the value it had before, when it changed.</summary>
    internal static string? WasValue(StreamItem item, FactField field, IReadOnlyDictionary<Guid, StreamItem> byId)
    {
        if (item.SupersedesId is not { } previousId || !byId.TryGetValue(previousId, out var previous)) return null;
        var before = previous.Fields.FirstOrDefault(f => f.Label == field.Label)?.Value;
        return before is not null && before != field.Value ? before : null;
    }

    private static string Audience(StreamItemScope scope) => scope switch
    {
        StreamItemScope.Owners => "Owners",
        StreamItemScope.OwnersAtTheTime => "Owners at the time",
        StreamItemScope.NamedParties => "Named owners",
        StreamItemScope.Trainer => "Trainer",
        _ => "Staff",
    };

    private static string Channel(DeliveryChannel channel) => channel switch
    {
        DeliveryChannel.Sms => "Text",
        DeliveryChannel.Portal => "Portal",
        _ => "Email",
    };

    /// <summary>
    /// The tally for a message's question: who it was asked of (the owners the access rule admits now, plus anyone
    /// who has answered), what each said and how, and the totals. Words for staff, not raw numbers.
    /// </summary>
    private static PromptView Tally(StreamItem item, Tenant tenant, Horse horse, List<PromptAnswer> answers, IReadOnlyDictionary<Guid, string> names, DateTimeOffset now)
    {
        var prompt = item.Prompt!;
        var asked = AccessRule.CurrentOwnerAudience(tenant, horse, item).Concat(answers.Select(a => a.PartyId)).Distinct().ToList();
        var byParty = answers.ToDictionary(a => a.PartyId);
        var owners = asked
            .Select(id => byParty.TryGetValue(id, out var a)
                ? new PromptOwnerView(id, names.GetValueOrDefault(id) ?? "Unknown", a.Value, How(a), Words.Recently(a.AnsweredAt, now))
                : new PromptOwnerView(id, names.GetValueOrDefault(id) ?? "Unknown", null, null, null))
            .OrderBy(o => o.Answer is null).ThenBy(o => o.Name)
            .ToList();
        var waiting = owners.Count(o => o.Answer is null);
        var waitingText = waiting == 0 ? "everyone has answered" : $"{waiting} not answered yet";

        var counts = prompt.Answers.Select(a => new TallyCount(a, answers.Count(x => x.Value == a))).ToList();
        var summary = answers.Count == 0 ? $"No answers yet · asked of {owners.Count} {(owners.Count == 1 ? "owner" : "owners")}"
            : prompt.Kind == PromptKind.Count
            ? $"{answers.Sum(a => int.Parse(a.Value))} asked for by {answers.Count(a => a.Value != "0")} {(answers.Count(a => a.Value != "0") == 1 ? "owner" : "owners")} · {waitingText}"
            : $"{string.Join(" · ", counts.Select(c => $"{c.Answer} {c.Count}"))} · {waitingText}";

        return new PromptView(prompt.Kind.ToString(), prompt.Question, prompt.Answers, summary,
            prompt.Kind == PromptKind.Count ? [] : counts, owners);

        static string How(PromptAnswer a) => a.Source switch
        {
            AnswerSource.Portal => "in the portal",
            AnswerSource.ReadFromReply => "read from their reply",
            AnswerSource.EmailButton => "from the email",
            _ => $"set by {a.RecordedBy}",
        };
    }

    /// <summary>"Answered 2 tickets" under an owner's reply: their answer to the message's question, if they gave one.</summary>
    private static string? AnswerWords(StreamItem item, PromptAnswer? answer) => answer is null || item.Prompt is null ? null
        : item.StepCode == "TICKETS" && item.Prompt.Kind == PromptKind.Count ? $"Answered {answer.Value} {(answer.Value == "1" ? "ticket" : "tickets")}"
        : $"Answered {answer.Value}";

    /// <summary>Staff set an owner's answer, e.g. taken over the phone, or correcting one read from a reply.</summary>
    private static async Task<IResult> RecordAnswer(Guid id, Guid itemId, AnswerRequest request, ClaimsPrincipal user, PaddocksideDbContext db, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!CanPost.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can read events but not change answers.");
        var item = await db.StreamItems.SingleOrDefaultAsync(i => i.Id == itemId && i.EventId == id, cancellationToken);
        if (item?.Prompt is null) return Results.NotFound();
        if (!await db.Parties.AnyAsync(p => p.Id == request.PartyId, cancellationToken)) return Results.NotFound();

        try
        {
            var by = user.FindFirstValue(ClaimTypes.Email) ?? "staff";
            await PromptAnswering.RecordAsync(db, item, request.PartyId, request.Value, AnswerSource.Staff, by, clock.GetUtcNow(), cancellationToken);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Staff's channel override; null is "Preferred", each owner by their notification choices.</summary>
    internal static PromptRequest ToRequest(MessagePrompt prompt) => new(prompt.Kind.ToString(), prompt.Question, prompt.Options, prompt.Max);

    internal static DeliveryChannel? ToChannel(string channel) => channel switch
    {
        "Email" => DeliveryChannel.Email,
        "Sms" => DeliveryChannel.Sms,
        "PortalOnly" => DeliveryChannel.Portal,
        _ => null,
    };

    private static IResult Problem(string title) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);
}
