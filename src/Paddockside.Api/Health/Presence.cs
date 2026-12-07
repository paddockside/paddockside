using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Health;

/// <summary>
/// Who is using Paddockside right now (Health and status, 7 Dec 2026): every signed-in request marks its person as seen, in
/// memory (there is one web server). "Online" is seen in the last five minutes. Each person's <see cref="Person.LastActiveAt"/>
/// is written at most once every 15 minutes, so a busy day costs a handful of small updates, not one per request.
/// A restart forgets who was online a moment ago; last active survives it.
/// </summary>
public sealed class Presence
{
    public static readonly TimeSpan OnlineWithin = TimeSpan.FromMinutes(5), WriteEvery = TimeSpan.FromMinutes(15);

    public sealed record Seen(Guid PersonId, SignInKind Kind, Guid? TenantId, DateTimeOffset At);

    private readonly ConcurrentDictionary<Guid, Seen> _seen = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _written = new();

    /// <summary>Marks the request's person as seen; true when their last active time is due to be written.</summary>
    public bool Saw(ClaimsPrincipal user, DateTimeOffset now, out Guid personId)
    {
        personId = Guid.Empty;
        if (user.Identity?.IsAuthenticated != true || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out personId)) return false;

        // An operator inside a business on a support session is still the operator.
        var kind = user.HasClaim(SessionClaims.Operator, "true") || user.HasClaim(c => c.Type == SessionClaims.SupportSession) ? SignInKind.Operator
            : user.HasClaim(c => c.Type == SessionClaims.Party) ? SignInKind.Owner
            : SignInKind.Staff;
        Guid? tenant = Guid.TryParse(user.FindFirstValue(SessionClaims.Tenant), out var t) ? t : null;
        _seen[personId] = new Seen(personId, kind, tenant, now);

        var id = personId;
        var due = !_written.TryGetValue(id, out var last) || now - last >= WriteEvery;
        if (due) _written[id] = now;
        return due;
    }

    /// <summary>Everyone seen within <see cref="OnlineWithin"/>; forgets anyone not seen for a day.</summary>
    public IReadOnlyList<Seen> Online(DateTimeOffset now)
    {
        foreach (var stale in _seen.Values.Where(s => now - s.At > TimeSpan.FromDays(1)).ToList()) _seen.TryRemove(stale.PersonId, out _);
        return _seen.Values.Where(s => now - s.At <= OnlineWithin).ToList();
    }
}

/// <summary>Marks each signed-in request's person as seen, and writes their last active time when it's due.</summary>
public sealed class PresenceMiddleware(RequestDelegate next, Presence presence, TimeProvider clock, ILogger<PresenceMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var now = clock.GetUtcNow();
        if (presence.Saw(context.User, now, out var personId))
        {
            try
            {
                var identity = context.RequestServices.GetRequiredService<PaddocksideIdentityDbContext>();
                await identity.Users.Where(p => p.Id == personId).ExecuteUpdateAsync(s => s.SetProperty(p => p.LastActiveAt, now), context.RequestAborted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't record when someone was last active.");
            }
        }

        await next(context);
    }
}
