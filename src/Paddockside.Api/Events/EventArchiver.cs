using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Audit;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Inbound;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Events;

/// <summary>
/// Finished horse events put themselves away (David, 2 Jan 2027): a week after their day or their last news, whichever is
/// later (<see cref="Event.ShouldArchive"/>). They close, as if staff had closed them, so mail to the horse files itself on
/// what's current; nothing is sent, and posting on one brings it back. Once when the app starts, then each night.
/// </summary>
public sealed class EventArchiver(IServiceScopeFactory scopes, IOptions<EmailOptions> options, TimeProvider clock, ILogger<EventArchiver> logger) : BackgroundService
{
    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        await Task.Delay(TimeSpan.FromMinutes(2), clock, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Archiving finished events failed; it runs again tomorrow night.");
            }

            await Task.Delay(UntilTwoAm(clock.GetUtcNow()), clock, stoppingToken);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var tenants = scope.ServiceProvider.GetRequiredService<TenantScopedDb>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditLog>();
        foreach (var tenantId in await tenants.OpenTenantIdsAsync(cancellationToken))
        {
            try
            {
                await using var db = tenants.For(tenantId);
                var archived = await ArchiveAsync(db, clock.GetUtcNow(), cancellationToken);
                foreach (var e in archived)
                    await audit.RecordAsync(tenantId, "event.archived", $"Archived \"{e.Title}\": finished, with nothing new since", "Event", e.Id,
                        actor: (null, Event.ByItself), kind: AuditActorKind.System, cancellationToken: cancellationToken);
                if (archived.Count > 0) logger.LogInformation("Archived {Count} finished events for tenant {TenantId}.", archived.Count, tenantId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Archiving finished events failed for tenant {TenantId}; it runs again tomorrow night.", tenantId);
            }
        }
    }

    /// <summary>One business's finished events, closed; returns them.</summary>
    public static async Task<IReadOnlyList<Event>> ArchiveAsync(PaddocksideDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var open = await db.Events.Where(e => e.Status == EventStatus.Open && !e.Standing).ToListAsync(cancellationToken);
        var last = await db.StreamItems.Where(i => i.EventId != null)
            .Join(db.Events.Where(e => e.Status == EventStatus.Open && !e.Standing), i => i.EventId, e => e.Id, (i, e) => new { EventId = e.Id, i.RecordedAt })
            .GroupBy(x => x.EventId).Select(g => new { g.Key, At = g.Max(x => x.RecordedAt) })
            .ToDictionaryAsync(g => g.Key, g => g.At, cancellationToken);
        var due = open.Where(e => e.ShouldArchive(last.TryGetValue(e.Id, out var at) ? at : null, now)).ToList();
        foreach (var e in due) e.Close(now, Event.ByItself, null);
        await db.SaveChangesAsync(cancellationToken);
        return due;
    }

    private static TimeSpan UntilTwoAm(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, Sydney).DateTime;
        var next = local.Date.AddHours(2);
        if (next <= local.AddMinutes(1)) next = next.AddDays(1);
        // 2 am doesn't exist on the night the clocks go forward: 3 am will do.
        if (Sydney.IsInvalidTime(next)) next = next.AddHours(1);
        return new DateTimeOffset(next, Sydney.GetUtcOffset(next)) - now;
    }
}
