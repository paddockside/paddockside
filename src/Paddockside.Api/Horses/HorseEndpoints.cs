using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Microsoft.Extensions.Options;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Inbound;
using Paddockside.Infrastructure.Persistence;
using DomainEvent = Paddockside.Domain.Event;

namespace Paddockside.Api.Horses;

/// <summary>
/// The tenant's horses and each horse's timeline (search-reporting.md §3). The tenant filter decides which rows
/// exist; another tenant's horse is simply not found.
/// </summary>
public static class HorseEndpoints
{
    /// <param name="Status">Where it's up to now (StatusEndpoints); null until staff first set it.</param>
    /// <param name="Stale">The status hasn't changed for four weeks: worth checking it's still right.</param>
    /// <param name="NextEvent">"Randwick, Race 6 · Saturday 21 November · next: Accepted".</param>
    public sealed record HorseSummary(Guid Id, string Name, bool Managed, DateTimeOffset? ManagedSince, int CurrentOwners,
        StatusEndpoints.StatusView? Status = null, bool Stale = false, Guid? NextEventId = null, string? NextEvent = null,
        WaitingReplies.Summary? Waiting = null);

    public sealed record HorseDetail(
        Guid Id,
        string Name,
        string? SexAge,
        string? Pedigree,
        bool Managed,
        string? ManagedSince,
        int CurrentOwners,
        string? NextKeyDate,
        string? InboxAddress);

    public sealed record StepView(string Label, string State, string? Detail, bool ClientVisible);

    /// <param name="Standing">The horse's General updates.</param>
    /// <param name="Over">Its day has passed.</param>
    public sealed record EventSummary(
        Guid Id,
        string Type,
        string Title,
        string KeyDate,
        string Status,
        IReadOnlyList<StepView> Steps,
        string LastActivity,
        int Unread = 0,
        bool Standing = false,
        bool Over = false,
        bool Dated = false);

    /// <summary>An item on the horse but not on an event: mail to its inbox with no event to go on, or left there from the queue.</summary>
    /// <param name="FromRole">Who the sender is to the horse ("Trainer"), once staff have said.</param>
    /// <param name="CanTagSender">Came in from someone the horse doesn't know yet: staff can say who they are.</param>
    public sealed record HorseItem(Guid Id, string Kind, string At, string? Title, string Body, string? Author, string? Channel, bool CanReplyToSender = false,
        IReadOnlyList<HorseReply>? Replies = null, IReadOnlyList<Events.EventEndpoints.MediaView>? Media = null, string? FromRole = null, bool CanTagSender = false, string? BodyHtml = null);

    public sealed record HorseReply(string Author, string At, string Body);

    public static void MapHorseEndpoints(this IEndpointRouteBuilder app)
    {
        var horses = app.MapGroup("/api/horses").RequireAuthorization(StaffPolicy.Name);
        horses.MapGet("/", ListHorses);
        horses.MapGet("/{id:guid}", GetHorse);
        horses.MapGet("/{id:guid}/events", ListEvents);
        horses.MapGet("/{id:guid}/unplaced", OnTheHorse);
    }

    /// <summary>
    /// Every horse, with its status and what's next (David, 19 Nov 2026), and its next event and where that's up to.
    /// </summary>
    private static async Task<IReadOnlyList<HorseSummary>> ListHorses(PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var horses = await LoadHorses(db).ToListAsync(cancellationToken);
        var now = clock.GetUtcNow();

        // The newest status of each horse.
        var statuses = (await db.HorseStatuses.AsNoTracking().ToListAsync(cancellationToken))
            .GroupBy(s => s.HorseId).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.SetAt).First());

        // Each horse's next open event from today, and where it's up to.
        var upcoming = (await db.Events.AsNoTracking()
                .Where(e => e.Status == EventStatus.Open && e.KeyDate != null && e.KeyDate >= now.AddHours(-12)).ToListAsync(cancellationToken))
            .GroupBy(e => e.HorseId).ToDictionary(g => g.Key, g => g.OrderBy(e => e.KeyDate).First());
        var eventIds = upcoming.Values.Select(e => e.Id).ToList();
        var steps = (await db.StreamItems.AsNoTracking().Where(i => i.EventId != null && eventIds.Contains(i.EventId.Value))
            .Select(i => new { EventId = i.EventId!.Value, i.StepCode, i.OccurredAt }).ToListAsync(cancellationToken)).ToLookup(i => i.EventId);
        string? Next(DomainEvent e)
        {
            var summary = Summarise(e, steps[e.Id].Select(s => s.StepCode), steps[e.Id].Select(s => (DateTimeOffset?)s.OccurredAt).Max(), now);
            var step = summary.Steps.FirstOrDefault(s => s.State is "Current" or "Missing");
            return $"{e.Title} · {Words.Day(e.KeyDate!.Value, now)}{(step is null ? "" : $" · next: {step.Label}")}";
        }

        // Client messages nobody has answered, and the events they're on (David, 1 Dec 2026).
        var waiting = (await WaitingReplies.ForAsync(db, null, cancellationToken)).ToLookup(w => w.HorseId);
        var waitingOn = waiting.SelectMany(g => g).Select(w => w.EventId).OfType<Guid>().Distinct().ToList();
        var titles = await db.Events.AsNoTracking().Where(e => waitingOn.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Title, cancellationToken);
        string? TitleOf(Guid? id) => id is { } e ? titles.GetValueOrDefault(e) : null;

        return horses
            .Select(h => new HorseSummary(h.Id, h.Name, h.CurrentManagementPeriod is not null, h.CurrentManagementPeriod?.From, CurrentOwners(h),
                statuses.TryGetValue(h.Id, out var status) ? StatusEndpoints.ToView(status, now) : null,
                status is not null && now - status.SetAt > StatusEndpoints.Stale,
                upcoming.TryGetValue(h.Id, out var next) ? next.Id : null,
                next is null ? null : Next(next),
                WaitingReplies.Summarise(waiting[h.Id].ToList(), TitleOf, now)))
            .OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<IResult> GetHorse(Guid id, PaddocksideDbContext db, TimeProvider clock, IOptions<EmailOptions> email, CancellationToken cancellationToken)
    {
        var horse = await LoadHorses(db).SingleOrDefaultAsync(h => h.Id == id, cancellationToken);
        if (horse is null) return Results.NotFound();

        var now = clock.GetUtcNow();
        var nextKeyDate = await db.Events.AsNoTracking()
            .Where(e => e.HorseId == id && e.Status == EventStatus.Open && e.KeyDate != null && e.KeyDate >= now.AddHours(-12))
            .OrderBy(e => e.KeyDate)
            .Select(e => new { e.KeyDate, e.Title })
            .FirstOrDefaultAsync(cancellationToken);

        // The horse's own email address (messaging-channels.md §3.1), for staff to give to the trainer.
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var addresses = await db.RoutingAddresses.AsNoTracking()
            .Where(r => r.Kind == RoutingAddressKind.HorseInbox && r.HorseId == id)
            .ToListAsync(cancellationToken);
        var inbox = tenant.Slug.Length > 0 ? HorseInboxes.Current(horse, addresses)?.EmailAddress(tenant, email.Value.InboundDomain) : null;

        return Results.Ok(new HorseDetail(
            horse.Id,
            horse.Name,
            SexAge(horse, now),
            horse.Sire is not null && horse.Dam is not null ? $"{horse.Sire} x {horse.Dam}" : null,
            horse.CurrentManagementPeriod is not null,
            horse.CurrentManagementPeriod is { } period ? Words.Day(period.From, now) : null,
            CurrentOwners(horse),
            nextKeyDate is null ? null : $"{Words.Day(nextKeyDate.KeyDate!.Value, now)} · {nextKeyDate.Title}",
            inbox));
    }

    /// <summary>The horse's events, newest key date first: the horse timeline.</summary>
    private static async Task<IResult> ListEvents(Guid id, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!await db.Horses.AnyAsync(h => h.Id == id, cancellationToken)) return Results.NotFound();

        var events = await db.Events.AsNoTracking().Where(e => e.HorseId == id).ToListAsync(cancellationToken);
        var eventIds = events.Select(e => e.Id).ToList();
        var activity = await db.StreamItems.AsNoTracking()
            .Where(i => i.EventId != null && eventIds.Contains(i.EventId.Value))
            .Select(i => new { EventId = i.EventId!.Value, i.StepCode, i.OccurredAt })
            .ToListAsync(cancellationToken);

        var now = clock.GetUtcNow();
        return Results.Ok(events
            .OrderByDescending(e => e.KeyDate ?? e.OpenedAt)
            .Select(e =>
            {
                var items = activity.Where(a => a.EventId == e.Id).ToList();
                return Summarise(e, items.Select(a => a.StepCode), items.Count == 0 ? null : items.Max(a => a.OccurredAt), now);
            })
            .ToList());
    }

    /// <summary>Items on the horse but on no event, newest first: staff see them here as well as in the inbound list.</summary>
    private static async Task<IResult> OnTheHorse(Guid id, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!await db.Horses.AnyAsync(h => h.Id == id, cancellationToken)) return Results.NotFound();
        var now = clock.GetUtcNow();
        var items = await db.StreamItems.AsNoTracking()
            .Where(i => i.HorseId == id && i.EventId == null && i.InReplyToId == null)
            .OrderByDescending(i => i.OccurredAt).Take(50)
            .ToListAsync(cancellationToken);
        var ids = items.Select(i => i.Id).ToList();
        var replies = (await db.StreamItems.AsNoTracking().Where(i => i.InReplyToId != null && ids.Contains(i.InReplyToId.Value))
            .OrderBy(i => i.OccurredAt).ToListAsync(cancellationToken)).ToLookup(i => i.InReplyToId!.Value);
        var media = (await db.MediaAssets.AsNoTracking().Where(a => ids.Contains(a.StreamItemId)).OrderBy(a => a.CreatedAt).ToListAsync(cancellationToken))
            .ToLookup(a => a.StreamItemId);
        var roles = (await db.HorseContacts.AsNoTracking().Where(c => c.HorseId == id && c.To == null).ToListAsync(cancellationToken))
            .GroupBy(c => c.PartyId).ToDictionary(g => g.Key, g => HorseContact.Label(g.Select(c => c.Role).Order().First()));
        string? RoleOf(StreamItem i) => i.AuthorPartyId is { } a ? roles.GetValueOrDefault(a) : null;
        return Results.Ok(items.Select(i => new HorseItem(i.Id, i.Kind.ToString(), Words.DayAndTime(i.OccurredAt, now), i.Title, i.Body, i.AuthorName, i.Channel,
            i is { Kind: StreamItemKind.Message, Direction: StreamItemDirection.Inbound },
            replies[i.Id].Select(r => new HorseReply(r.AuthorName ?? "Unknown", Words.Recently(r.OccurredAt, now), r.Body)).ToList(),
            media[i.Id].Select(Events.EventEndpoints.ToView).ToList(),
            i.Direction == StreamItemDirection.Inbound ? RoleOf(i) : null,
            i.Direction == StreamItemDirection.Inbound && i.Channel is not null && RoleOf(i) is null,
            Formatted.Show(i.BodyHtml))).ToList());
    }

    public static EventSummary Summarise(DomainEvent e, IEnumerable<string?> stepCodes, DateTimeOffset? lastActivity, DateTimeOffset now)
    {
        var type = EventTypes.Find(e.EventType);
        var finished = e.Status is EventStatus.Closed or EventStatus.Cancelled;
        var stages = EventTypes.Stages(type, e.KeyDate, stepCodes, now, finished);

        return new EventSummary(
            e.Id,
            e.Standing ? "Updates" : type.Name,
            e.Title,
            e.KeyDate is { } key ? Words.Day(key, now) : e.Standing ? "" : "No date set", // general updates have no day of their own
            e.Status.ToString(),
            stages.Select(s => new StepView(s.Step.Label, s.State.ToString(), Due(s, e.KeyDate, now), s.Step.ClientVisible)).ToList(),
            e.Status switch
            {
                EventStatus.Closed => $"Closed {(e.ClosedAt is { } c ? Words.Day(c, now) : "")}".Trim(),
                EventStatus.Cancelled => "Cancelled",
                _ => lastActivity is { } at ? $"Last update {Words.Recently(at, now)}" : "Nothing posted yet",
            },
            Standing: e.Standing, Over: e.IsOver(now), Dated: e.KeyDate is not null);
    }

    private static string? Due(Stage stage, DateTimeOffset? keyDate, DateTimeOffset now) =>
        stage.State is StageState.Current or StageState.Missing && keyDate is { } key
            ? $"due {Words.Local(key.AddDays(stage.Step.DaysFromKeyDate)).ToString("ddd d MMM", System.Globalization.CultureInfo.GetCultureInfo("en-AU"))}"
            : null;

    private static IQueryable<Horse> LoadHorses(PaddocksideDbContext db) =>
        db.Horses.AsNoTracking().Include(h => h.ManagementPeriods).Include(h => h.Interests).AsSplitQuery();

    private static int CurrentOwners(Horse h) =>
        h.CurrentManagementPeriod is { } period
            ? h.Interests.Where(i => i.ManagementPeriodId == period.Id && i.IsActive).Select(i => i.PartyId).Distinct().Count()
            : 0;

    private static string? SexAge(Horse h, DateTimeOffset now)
    {
        var age = h.AgeOn(DateOnly.FromDateTime(Words.Local(now).DateTime));
        var sex = h.Sex?.ToString().ToLowerInvariant();
        return (age, sex) switch
        {
            (null, null) => null,
            (null, _) => char.ToUpperInvariant(sex![0]) + sex[1..],
            (0, _) => $"Foal{(sex is null ? "" : $" ({sex})")}",
            (1, _) => $"Yearling{(sex is null ? "" : $" {sex}")}",
            _ => $"{age}yo{(sex is null ? "" : $" {sex}")}",
        };
    }
}
