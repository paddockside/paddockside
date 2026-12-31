using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Audit;
using Paddockside.Api.Billing;
using Paddockside.Api.Health;
using Paddockside.Api.Security;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Operators;

/// <summary>Which businesses anyone may come in to, asked of the database at most twice a minute.</summary>
public sealed class OpenBusinesses(TimeProvider clock)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);
    private volatile Known? _known;

    private sealed record Known(HashSet<Guid> Ids, DateTimeOffset At);

    public async ValueTask<bool> ContainsAsync(Guid tenantId, TenantScopedDb tenants, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (_known is { } known && now - known.At < Fresh && known.Ids.Contains(tenantId)) return true;
        var read = new Known((await tenants.OpenTenantIdsAsync(cancellationToken)).ToHashSet(), now); // a new one, or a closed one
        _known = read;
        return read.Ids.Contains(tenantId);
    }

    public void Changed() => _known = null;
}

/// <summary>
/// Keeps everyone out of a business that has been closed: staff, owners and Paddockside's own support, reading included. They
/// can still sign out, or move to another business they belong to.
/// </summary>
public sealed class ClosedGuard(RequestDelegate next)
{
    private static readonly string[] Allowed = ["/api/ops", "/api/auth", "/api/client-auth", "/api/join", "/api/webhooks"];

    public async Task InvokeAsync(HttpContext http, OpenBusinesses open, TenantScopedDb tenants)
    {
        var path = http.Request.Path;
        if (!path.StartsWithSegments("/api") || (Allowed.Any(a => path.StartsWithSegments(a)) && !path.StartsWithSegments("/api/auth/me"))
            || !Guid.TryParse(http.User.FindFirstValue(SessionClaims.Tenant), out var tenantId) || await open.ContainsAsync(tenantId, tenants, http.RequestAborted))
        {
            await next(http);
            return;
        }

        http.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await http.Response.WriteAsJsonAsync(new { title = "This business is no longer on Paddockside.", status = 401 }, options: null, contentType: "application/problem+json");
    }
}

/// <summary>Closing a business that's leaving, and bringing it back (David, 31 Dec 2026). Nothing is deleted here.</summary>
public sealed class BusinessClosing(TenantScopedDb tenants, PaddocksideIdentityDbContext identity, OpenBusinesses open, AuditLog audit, TimeProvider clock)
{
    /// <summary>Closes it at once: its people's memberships stop, and so do its emails and texts. Null when done, or why not.</summary>
    public async Task<string?> CloseAsync(Guid id, (Guid? Id, string Name) actor, string by, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(id);
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        try
        {
            tenant.Close(by, clock.GetUtcNow());
        }
        catch (DomainException ex)
        {
            return ex.Message;
        }

        await db.SaveChangesAsync(cancellationToken); // from here nobody can come in, whatever happens next
        open.Changed();
        await identity.Memberships.Where(m => m.TenantId == id && m.Status == MembershipStatus.Active)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MembershipStatus.Closed), cancellationToken);
        await audit.RecordAsync(id, "tenant.closed", $"Paddockside closed {tenant.Name}. Everything is erased after {BillingEndpoints.Day(tenant.EraseAfter!.Value)}", "Tenant", id,
            actor: actor, kind: AuditActorKind.Operator, cancellationToken: cancellationToken);
        return null;
    }

    /// <summary>Brings it back as it was. People suspended before it was closed stay suspended.</summary>
    public async Task<string?> ReopenAsync(Guid id, (Guid? Id, string Name) actor, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(id);
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        try
        {
            tenant.Reopen(clock.GetUtcNow());
        }
        catch (DomainException ex)
        {
            return ex.Message;
        }

        // Its people first: if this stops half way, pressing it again finishes it.
        await identity.Memberships.Where(m => m.TenantId == id && m.Status == MembershipStatus.Closed)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MembershipStatus.Active), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        open.Changed();
        await audit.RecordAsync(id, "tenant.reopened", $"Paddockside brought {tenant.Name} back", "Tenant", id, actor: actor, kind: AuditActorKind.Operator, cancellationToken: cancellationToken);
        return null;
    }
}

/// <summary>The operator console's way to close a business, bring it back, and see those already erased.</summary>
public static class ClosingEndpoints
{
    /// <param name="EraseAfter">The last day it can be brought back.</param>
    /// <param name="CanUndo">False once that day is over: it's erased the next night.</param>
    public sealed record ClosedRow(Guid Id, string Name, string ClosedOn, string ClosedBy, string EraseAfter, bool CanUndo);

    public sealed record ErasedRow(string Name, string ClosedOn, string ClosedBy, string? ErasedOn);

    public sealed record LeavingPage(IReadOnlyList<ClosedRow> Closed, IReadOnlyList<ErasedRow> Erased);

    public sealed record CloseRequest(string? Name);

    public static void MapClosingEndpoints(this IEndpointRouteBuilder app)
    {
        var ops = app.MapGroup("/api/ops").RequireAuthorization(OperatorPolicy.Name);
        ops.MapGet("/leaving", Leaving);
        ops.MapPost("/tenants/{id:guid}/close", Close);
        ops.MapPost("/tenants/{id:guid}/reopen", Reopen);
    }

    private static IResult Problem(int status, string title) => Results.Problem(statusCode: status, title: title);

    private static string Email(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Email) ?? "an operator";

    private static (Guid?, string) Actor(ClaimsPrincipal user) => (Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!), $"Paddockside: {Email(user)}");

    private static async Task<IResult> Leaving(TenantScopedDb tenants, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var erased = await identity.ErasedBusinesses.AsNoTracking().OrderByDescending(e => e.ClosedAt).ToListAsync(cancellationToken);
        var started = erased.Select(e => e.TenantId).ToHashSet();
        var closed = (await tenants.AllTenantsAsync(cancellationToken)).Where(t => t.IsClosed && !started.Contains(t.Id)).OrderBy(t => t.EraseAfter);
        return Results.Ok(new LeavingPage(
            closed.Select(t => new ClosedRow(t.Id, t.Name, BillingEndpoints.Day(t.ClosedAt!.Value), t.ClosedBy ?? "", BillingEndpoints.Day(t.EraseAfter!.Value), !t.IsBeingErased(now))).ToList(),
            erased.Select(e => new ErasedRow(e.Name, BillingEndpoints.Day(e.ClosedAt), e.ClosedBy, e.ErasedAt is { } at ? BillingEndpoints.Day(at) : null)).ToList()));
    }

    private static async Task<IResult> Close(Guid id, CloseRequest request, ClaimsPrincipal user, TenantScopedDb tenants, BusinessClosing closing, CancellationToken cancellationToken)
    {
        await using (var db = tenants.For(id))
        {
            if (await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { } tenant) return Results.NotFound();
            if (!string.Equals(request.Name?.Trim(), tenant.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                return Problem(StatusCodes.Status400BadRequest, $"That doesn't match. Type {tenant.Name} to close it.");
        }

        return await closing.CloseAsync(id, Actor(user), Email(user), cancellationToken) is { } problem ? Problem(StatusCodes.Status409Conflict, problem) : Results.NoContent();
    }

    private static async Task<IResult> Reopen(Guid id, ClaimsPrincipal user, TenantScopedDb tenants, BusinessClosing closing, CancellationToken cancellationToken)
    {
        await using (var db = tenants.For(id))
            if (!await db.Tenants.AnyAsync(cancellationToken)) return Results.NotFound();
        return await closing.ReopenAsync(id, Actor(user), cancellationToken) is { } problem ? Problem(StatusCodes.Status409Conflict, problem) : Results.NoContent();
    }
}

/// <summary>
/// Erases the businesses whose two weeks are over, each night between 1 and 5 am in Sydney, when nobody is waiting on the
/// database. Emails Paddockside when one is gone, and warns it when one can't be.
/// </summary>
public sealed class EraseService(IServiceScopeFactory scopes, IOptions<EmailOptions> options, TimeProvider clock, ILogger<EraseService> logger) : BackgroundService
{
    private const string FailedKind = "EraseFailed";
    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        await Task.Delay(TimeSpan.FromMinutes(6), clock, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Sydney).Hour is >= 1 and < 5) await RunAsync(scopes, logger, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Erasing businesses that have left failed; it runs again next hour.");
            }

            var now = clock.GetUtcNow();
            var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 40, 0, TimeSpan.Zero);
            if (next <= now) next = next.AddHours(1);
            await Task.Delay(next - now, clock, stoppingToken);
        }
    }

    /// <summary>Erases every one that's due; returns how many are gone.</summary>
    public static async Task<int> RunAsync(IServiceScopeFactory scopes, ILogger logger, CancellationToken cancellationToken)
    {
        await using var outer = scopes.CreateAsyncScope();
        var due = await outer.ServiceProvider.GetRequiredService<BusinessEraser>().DueAsync(cancellationToken);
        var (gone, failed) = (0, new List<AlertFound>());
        foreach (var (id, name) in due)
        {
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<BusinessEraser>().EraseAsync(id, cancellationToken);
                gone++;
                await scope.ServiceProvider.GetRequiredService<OperatorMail>().SendAsync($"{name} has been erased",
                    $"{name}'s two weeks are over, so everything it had on Paddockside has been erased: its horses, clients, messages, photos and files, and the sign-ins of anyone who isn't in another business.\n\n" +
                    "Only its name, the dates and who closed it are kept. Backups holding its information are gone within another week. Stripe keeps its own invoices.",
                    "business-erased", null, null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Erasing {TenantId} failed; it carries on next hour.", id);
                failed.Add(new AlertFound(FailedKind, $"{FailedKind}:{id}", "A business couldn't be erased",
                    $"{name}'s two weeks are over, but erasing it stopped part way. It's tried again each hour between 1 and 5 am. If this stays here tomorrow, it needs looking at.", IsCondition: true));
            }
        }

        await outer.ServiceProvider.GetRequiredService<PlatformAlertWriter>().ApplyAsync(failed, [FailedKind], cancellationToken);
        return gone;
    }
}
