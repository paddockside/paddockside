using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;
using DomainEvent = Paddockside.Domain.Event;

namespace Paddockside.Api.Events;

/// <summary>
/// Staff creating events by hand and opening drafts (event-library.md §2, §5). An event starts Open, or as a Draft
/// that owners can't see and that sends nothing until someone opens it. One event per type per key date per horse:
/// a second race start on the same day is refused, not duplicated. A tenant admin can close an event at any time; one
/// with steps still to come needs a reason (David, 10 Nov 2026).
/// </summary>
public static class EventLifecycleEndpoints
{
    /// <param name="KeyDateLabel">What the key date means for this type, in staff words ("Race day").</param>
    public sealed record EventTypeOption(string Code, string Name, string KeyDateLabel, string TitleExample);

    /// <param name="KeyDate">A calendar date, yyyy-MM-dd, Sydney time; optional for types that allow it.</param>
    public sealed record NewEventRequest(string Type, string Title, string? KeyDate, bool Open);

    public sealed record Created(Guid Id);

    /// <summary>A race's details for the day; blank clears one.</summary>
    public sealed record RaceDayRequest(string? Gate, string? Dining, string? Note);

    public sealed record CloseRequest(string? Reason);

    private static readonly string[] CanCreate = [nameof(MemberRole.Coordinator), nameof(MemberRole.Manager), nameof(MemberRole.TenantAdmin)];

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    public static readonly IReadOnlyList<EventTypeOption> Types =
    [
        new(EventTypes.RaceStart.Code, EventTypes.RaceStart.Name, "Race day", "Randwick, Race 6"),
        new(EventTypes.BarrierTrial.Code, EventTypes.BarrierTrial.Name, "Trial day", "Rosehill trial, heat 4"),
        new(EventTypes.Veterinary.Code, EventTypes.Veterinary.Name, "Date of the visit", "Scope after trackwork"),
        new(EventTypes.General.Code, EventTypes.General.Name, "Date", "Arrival at the spelling farm"),
    ];

    public static void MapEventLifecycleEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/event-types", () => Results.Ok(Types)).RequireAuthorization(StaffPolicy.Name);
        app.MapPost("/api/horses/{id:guid}/events", Create).RequireAuthorization(StaffPolicy.Name);
        app.MapPost("/api/events/{id:guid}/open", Open).RequireAuthorization(StaffPolicy.Name);
        app.MapPost("/api/events/{id:guid}/close", Close).RequireAuthorization(StaffPolicy.Name);
        app.MapPut("/api/events/{id:guid}/race-day", SetRaceDay).RequireAuthorization(StaffPolicy.Name);
    }

    /// <summary>
    /// Race-day details for owners (gate, dining, a note): shown at a glance on their event page. Saving sends
    /// nothing; staff tell owners with the tickets message as usual, and the page always has the latest.
    /// </summary>
    private static async Task<IResult> SetRaceDay(Guid id, RaceDayRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit,
        CancellationToken cancellationToken)
    {
        if (!CanCreate.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can read events but not change them.");
        var e = await db.Events.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        try
        {
            e.SetRaceDayDetails(request.Gate, request.Dining, request.Note);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(e.TenantId, "event.race-day", $"Race-day details for \"{e.Title}\": gate {e.Gate ?? "none"}, dining {e.Dining ?? "none"}",
            "Event", e.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> Create(Guid id, NewEventRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanCreate.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can read events but not create them.");
        var horse = await db.Horses.SingleOrDefaultAsync(h => h.Id == id, cancellationToken);
        if (horse is null) return Results.NotFound();
        if (Types.FirstOrDefault(t => t.Code == request.Type) is not { } type) return Problem("Choose what kind of event it is.");
        if (string.IsNullOrWhiteSpace(request.Title)) return Problem($"Give it a title, for example \"{type.TitleExample}\".");
        if (request.Title.Trim().Length > 200) return Problem("That title is too long; keep it under 200 characters.");

        DateTimeOffset? keyDate = null;
        if (!string.IsNullOrWhiteSpace(request.KeyDate))
        {
            if (!DateOnly.TryParseExact(request.KeyDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return Problem("That date isn't one we can read.");
            var midnight = day.ToDateTime(TimeOnly.MinValue);
            keyDate = new DateTimeOffset(midnight, Sydney.GetUtcOffset(midnight));
        }
        else if (type.Code is "RaceStart" or "BarrierTrial")
        {
            return Problem($"A {type.Name.ToLowerInvariant()} needs its {type.KeyDateLabel.ToLowerInvariant()}.");
        }

        // One per type per key date on a horse (event-library.md §5): a second one is a mistake, not a second race.
        var sameDay = await db.Events.Where(e => e.HorseId == id && e.EventType == type.Code && e.Status != EventStatus.Cancelled)
            .ToListAsync(cancellationToken);
        if (keyDate is { } k && sameDay.FirstOrDefault(e => e.KeyDate is { } other && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(other, Sydney).DateTime) == DateOnly.FromDateTime(k.DateTime)) is { } existing)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: $"{horse.Name} already has {(type.Code == EventTypes.General.Code ? "an" : "a")} {type.Name.ToLowerInvariant()} on {Words.Day(k, clock.GetUtcNow())}: \"{existing.Title}\".",
                extensions: new Dictionary<string, object?> { ["eventId"] = existing.Id });

        var now = clock.GetUtcNow();
        var e = new DomainEvent(horse, type.Code, request.Title.Trim(), keyDate);
        if (request.Open) e.Open(now);
        db.Events.Add(e);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(horse.TenantId, "event.created",
            $"{(request.Open ? "Opened" : "Drafted")} {type.Name.ToLowerInvariant()} \"{e.Title}\" on {horse.Name}", "Event", e.Id, cancellationToken: cancellationToken);
        return Results.Created($"/api/events/{e.Id}", new Created(e.Id));
    }

    /// <summary>A draft becomes visible to owners and can be written to (P23: facts create drafts; only people open them).</summary>
    private static async Task<IResult> Open(Guid id, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanCreate.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can read events but not open them.");
        var e = await db.Events.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();
        if (e.Status != EventStatus.Draft) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "This event is already open.");

        e.Open(clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(e.TenantId, "event.opened", $"Opened \"{e.Title}\"", "Event", e.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// Closes an event now, done or not (an old race left open stops the trainer's mail filing itself on the newest one).
    /// Before its day is over that's for tenant admins, with a reason if any step is still to come, kept on the event and in
    /// the audit log. Once its day has passed it's only tidying up (David, 2 Jan 2027, "Archive"): anyone who can post, no reason.
    /// Nothing is sent. New activity on it later reopens it, as for any closed event (D11).
    /// </summary>
    private static async Task<IResult> Close(Guid id, CloseRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var role = user.FindFirstValue(SessionClaims.Role);
        if (!CanCreate.Contains(role) || user.HasClaim(c => c.Type == SessionClaims.SupportSession))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can read events but not archive them.");
        var e = await db.Events.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (e is null) return Results.NotFound();

        var now = clock.GetUtcNow();
        var over = e.IsOver(now);
        if (!over && role != nameof(MemberRole.TenantAdmin))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only an admin can close an event before its day is over.");
        var seen = await db.StreamItems.Where(i => i.EventId == id).Select(i => i.StepCode).ToListAsync(cancellationToken);
        var toCome = EventTypes.Stages(EventTypes.Find(e.EventType), e.KeyDate, seen, now).Where(s => s.State != StageState.Done).Select(s => s.Step.Label).ToList();
        if (!over && toCome.Count > 0 && string.IsNullOrWhiteSpace(request.Reason))
            return Problem($"It isn't finished ({string.Join(", ", toCome)} still to come): say why it's being closed.");

        try
        {
            e.Close(now, user.FindFirstValue(ClaimTypes.Email) ?? "Staff", request.Reason);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(e.TenantId, over ? "event.archived" : "event.closed",
            $"{(over ? "Archived" : "Closed")} \"{e.Title}\"{(toCome.Count > 0 ? $" before {string.Join(", ", toCome)}" : "")}{(e.CloseReason is null ? "" : $": {e.CloseReason}")}",
            "Event", e.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    private static IResult Problem(string title) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);
}
