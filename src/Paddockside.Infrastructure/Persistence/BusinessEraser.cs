using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Infrastructure.Persistence;

/// <summary>
/// Erases a business that has left, once its two weeks are over (David, 31 Dec 2026): its files, then every row in every
/// table, then the sign-ins nobody else needs. What's left is its <see cref="ErasedBusiness"/> line. The tables come from the
/// database model, so a new one is included without anyone remembering to. Every step can be run again, so an erase that
/// stops half way carries on from there.
/// </summary>
public sealed class BusinessEraser(PaddocksideIdentityDbContext identity, TenantScopedDb tenants,
    IMediaStore media, IInboundStore inbound, TimeProvider clock, ILogger<BusinessEraser> logger)
{
    /// <summary>Rows at a time, so other businesses never wait on a locked table.</summary>
    private const int Batch = 1000;

    /// <summary>The businesses whose wait is over, and any erase not finished.</summary>
    public async Task<IReadOnlyList<(Guid Id, string Name)>> DueAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var over = (await tenants.AllTenantsAsync(cancellationToken)).Where(t => t.IsClosed && t.IsBeingErased(now)).Select(t => (t.Id, t.Name));
        var unfinished = await identity.ErasedBusinesses.AsNoTracking().Where(e => e.ErasedAt == null).Select(e => new { e.TenantId, e.Name }).ToListAsync(cancellationToken);
        return over.Concat(unfinished.Select(e => (e.TenantId, e.Name))).DistinctBy(b => b.Item1).ToList();
    }

    /// <summary>Erases it. Refuses one that is open, still in its two weeks, or paying by card.</summary>
    public async Task EraseAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (tenant is not null && (!tenant.IsClosed || !tenant.IsBeingErased(clock.GetUtcNow()) || tenant.HasLiveSubscription))
            throw new InvalidOperationException($"{tenant.Name} can't be erased: it's open, still in its two weeks, or paying by card.");

        if (!await identity.ErasedBusinesses.AnyAsync(e => e.TenantId == tenantId, cancellationToken))
        {
            if (tenant is null) throw new InvalidOperationException("There's no such business.");
            identity.ErasedBusinesses.Add(new ErasedBusiness { TenantId = tenantId, Name = tenant.Name, Slug = tenant.Slug, ClosedAt = tenant.ClosedAt!.Value, ClosedBy = tenant.ClosedBy ?? "Paddockside" });
            await identity.SaveChangesAsync(cancellationToken);
        }

        await FilesAsync(tenantId, cancellationToken);
        foreach (var table in Tables(db.Model))
        {
            await RepeatAsync(db, table.Unlink, tenantId, cancellationToken);
            await RepeatAsync(db, table.Delete, tenantId, cancellationToken);
        }

        await db.Database.ExecuteSqlRawAsync("DELETE FROM [Tenants] WHERE [Id] = @tenant AND [ClosedAt] IS NOT NULL", [new SqlParameter("tenant", tenantId)], cancellationToken);
        if (await db.Tenants.AnyAsync(cancellationToken)) throw new InvalidOperationException("The business is still there after erasing it.");
        await FilesAsync(tenantId, cancellationToken); // anything that arrived while it ran
        await SignInsAsync(tenantId, cancellationToken);
        logger.LogInformation("Erased the business {TenantId}.", tenantId);
    }

    private async Task FilesAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await media.DeleteBusinessAsync(tenantId, cancellationToken);
        await inbound.DeleteBusinessAsync(tenantId, cancellationToken);
    }

    private static async Task RepeatAsync(PaddocksideDbContext db, string? sql, Guid tenantId, CancellationToken cancellationToken)
    {
        if (sql is null) return;
        while (await db.Database.ExecuteSqlRawAsync(sql, [new SqlParameter("tenant", tenantId)], cancellationToken) > 0) { }
    }

    /// <summary>
    /// What to run for each table, in order: one is emptied only after every table that points to it. A table that points to
    /// itself (a reply to a message) has those links cleared first. Tables with no business of their own (a client's
    /// addresses) go with the row they belong to.
    /// </summary>
    internal static IReadOnlyList<(string Table, string? Unlink, string Delete)> Tables(IModel model)
    {
        static IEntityType Root(IEntityType type) => type.FindOwnership() is { } o ? Root(o.PrincipalEntityType) : type;
        var left = model.GetEntityTypes().Where(e => !e.IsOwned() && e.ClrType != typeof(Tenant)).ToList();
        if (left.FirstOrDefault(e => e.FindProperty(PaddocksideDbContext.TenantIdProperty) is null) is { } stray)
            throw new InvalidOperationException($"{stray.DisplayName()} doesn't say which business it belongs to, so it can't be erased.");
        var links = model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()).Where(f => !f.IsOwnership).Select(f => (From: Root(f.DeclaringEntityType), To: Root(f.PrincipalEntityType))).ToList();

        var steps = new List<(string, string?, string)>();
        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(e => !links.Any(l => l.To == e && l.From != e && left.Contains(l.From)))
                ?? throw new InvalidOperationException($"These tables point to each other in a circle, so they can't be erased: {string.Join(", ", left.Select(e => e.GetTableName()))}.");
            left.Remove(next);
            var table = $"[{next.GetTableName()}]";
            var tenant = $"[{next.FindProperty(PaddocksideDbContext.TenantIdProperty)!.GetColumnName()}] = @tenant";
            var own = next.GetForeignKeys().Where(f => f.PrincipalEntityType == next).SelectMany(f => f.Properties).Where(p => p.IsNullable).Select(p => $"[{p.GetColumnName()}]").Distinct().ToList();
            steps.Add((next.GetTableName()!,
                own.Count == 0 ? null : $"UPDATE TOP ({Batch}) {table} SET {string.Join(", ", own.Select(c => $"{c} = NULL"))} WHERE {tenant} AND ({string.Join(" OR ", own.Select(c => $"{c} IS NOT NULL"))})",
                $"DELETE TOP ({Batch}) FROM {table} WHERE {tenant}"));
        }

        return steps;
    }

    /// <summary>
    /// Memberships, invitations, links, sales and support records of the business, and the people who had no other reason to
    /// be here: not in another business, and not one of Paddockside's own. All at once, with the line that says it's done.
    /// </summary>
    private async Task SignInsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        identity.ChangeTracker.Clear();
        await identity.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var all = await identity.Database.BeginTransactionAsync(cancellationToken);
            var members = await identity.Memberships.Where(m => m.TenantId == tenantId).Select(m => m.PersonId).Distinct().ToListAsync(cancellationToken);
            await identity.Memberships.Where(m => m.TenantId == tenantId).ExecuteDeleteAsync(cancellationToken);
            await identity.StaffInvitations.Where(i => i.TenantId == tenantId).ExecuteDeleteAsync(cancellationToken);
            await identity.SignInTokens.Where(t => t.TenantId == tenantId).ExecuteDeleteAsync(cancellationToken);

            var elsewhere = await tenants.PeopleStillLinkedAsync(members, cancellationToken);
            var going = await identity.Users.AsNoTracking()
                .Where(p => members.Contains(p.Id) && !elsewhere.Contains(p.Id) && !p.IsOperator && !identity.Memberships.Any(m => m.PersonId == p.Id))
                .Select(p => new { p.Id, p.Email, p.PhoneNumber }).ToListAsync(cancellationToken);
            var (ids, emails, phones) = (going.Select(p => p.Id).ToList(), going.Select(p => p.Email).OfType<string>().ToList(), going.Select(p => p.PhoneNumber).OfType<string>().ToList());

            await identity.SupportConversations.Where(c => c.TenantId == tenantId || (c.PersonId != null && ids.Contains(c.PersonId.Value))).ExecuteDeleteAsync(cancellationToken);
            await identity.SalesLeads.Where(l => l.TenantId == tenantId).ExecuteDeleteAsync(cancellationToken);
            await identity.SignInAttempts.Where(a => (a.PersonId != null && ids.Contains(a.PersonId.Value)) || (a.Email != null && emails.Contains(a.Email))).ExecuteDeleteAsync(cancellationToken);
            await identity.SignInTokens.Where(t => (t.Email != null && emails.Contains(t.Email)) || (t.Mobile != null && phones.Contains(t.Mobile))).ExecuteDeleteAsync(cancellationToken);
            await identity.Users.Where(p => ids.Contains(p.Id)).ExecuteDeleteAsync(cancellationToken); // devices, passwords and accepted terms go with them
            await identity.ErasedBusinesses.Where(e => e.TenantId == tenantId).ExecuteUpdateAsync(s => s.SetProperty(e => e.ErasedAt, clock.GetUtcNow()), cancellationToken);
            await all.CommitAsync(cancellationToken);
        });
    }
}
