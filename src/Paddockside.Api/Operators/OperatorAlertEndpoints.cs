using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Operators;

/// <summary>The operator console's "Needs attention" (David, 4 Dec 2026): the warnings standing, the last fortnight's, and dismissing one.</summary>
public static class OperatorAlertEndpoints
{
    public sealed record AlertRow(Guid Id, Guid TenantId, string Business, string Kind, string Title, string Detail, string Raised, string Seen,
        bool NeedsAttention, string? Cleared, string? Dismissed, bool Emailed);

    public sealed record AlertsPage(IReadOnlyList<AlertRow> Alerts, bool EmailsGo);

    public sealed record Checked(int Raised);

    public static void MapOperatorAlertEndpoints(this IEndpointRouteBuilder app)
    {
        var alerts = app.MapGroup("/api/ops/alerts").RequireAuthorization(OperatorPolicy.Name);
        alerts.MapGet("/", List);
        alerts.MapPost("/check", async (OperatorAlerts checks, CancellationToken ct) => Results.Ok(new Checked(await checks.CheckAsync(ct))));
        alerts.MapPost("/{tenantId:guid}/{id:guid}/dismiss", Dismiss);
    }

    private static async Task<IResult> List(TenantScopedDb tenants, PaddocksideIdentityDbContext identity, OperatorMail mail, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var names = (await tenants.AllTenantsAsync(cancellationToken)).ToDictionary(t => t.Id, t => t.Name);
        var rows = (await tenants.OperatorAlertsAsync(now.AddDays(-14), cancellationToken))
            .Select(a => new AlertRow(a.Id, a.TenantId, names.GetValueOrDefault(a.TenantId, "A business"), a.Kind.ToString(), a.Title, a.Detail,
                Words.Moment(a.RaisedAt), Words.Moment(a.SeenAt), a.NeedsAttention,
                a.ClearedAt is { } cleared ? Words.Moment(cleared) : null,
                a.DismissedAt is { } dismissed ? $"{Words.Moment(dismissed)} by {a.DismissedBy}" : null,
                a.EmailedAt is not null))
            .ToList();

        // Paddockside's own warnings (sign-in guessing and the like) sit alongside, as from "Paddockside" with an empty business id.
        var since = now.AddDays(-14);
        var platform = await identity.PlatformAlerts.AsNoTracking()
            .Where(a => (a.ClearedAt == null && a.DismissedAt == null) || a.SeenAt >= since || a.DismissedAt >= since)
            .ToListAsync(cancellationToken);
        rows = rows.Concat(platform.Select(a => new AlertRow(a.Id, Guid.Empty, "Paddockside", a.Kind, a.Title, a.Detail,
                Words.Moment(a.RaisedAt), Words.Moment(a.SeenAt), a.NeedsAttention,
                a.ClearedAt is { } cleared ? Words.Moment(cleared) : null,
                a.DismissedAt is { } dismissed ? $"{Words.Moment(dismissed)} by {a.DismissedBy}" : null,
                a.EmailedAt is not null)))
            .OrderByDescending(r => r.NeedsAttention).ToList();
        return Results.Ok(new AlertsPage(rows, mail.CanSend));
    }

    private static async Task<IResult> Dismiss(Guid tenantId, Guid id, ClaimsPrincipal user, TenantScopedDb tenants, PaddocksideIdentityDbContext identity, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (tenantId == Guid.Empty)
        {
            if (await identity.PlatformAlerts.SingleOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } mine) return Results.NotFound();
            mine.Dismiss(user.FindFirstValue(ClaimTypes.Email) ?? "an operator", clock.GetUtcNow());
            await identity.SaveChangesAsync(cancellationToken);
            return Results.NoContent();
        }

        await using var db = tenants.For(tenantId);
        if (await db.OperatorAlerts.SingleOrDefaultAsync(a => a.Id == id, cancellationToken) is not { } alert) return Results.NotFound();
        alert.Dismiss(user.FindFirstValue(ClaimTypes.Email) ?? "an operator", clock.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }
}
