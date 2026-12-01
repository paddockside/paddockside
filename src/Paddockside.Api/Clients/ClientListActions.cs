using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Clients;

/// <summary>
/// Duplicate a list, add one list to another, undo a list's last change, bring a deleted list back (David, 1 Dec 2026).
/// Merging never touches the list merged from.
/// </summary>
public static class ClientListActions
{
    public sealed record MergeRequest(Guid FromId);

    /// <summary>What adding one list to another would do: how many are new to it, how many are on it already.</summary>
    public sealed record MergePreview(int Adds, int Already);

    public sealed record DeletedList(Guid VersionId, string Name, int Count, string Deleted);

    public sealed record Undone(string Change, int Count);

    public static void Map(RouteGroupBuilder lists)
    {
        lists.MapPost("/{id:guid}/duplicate", Duplicate);
        lists.MapGet("/{id:guid}/merge", Preview);
        lists.MapPost("/{id:guid}/merge", Merge);
        lists.MapPost("/{id:guid}/undo", Undo);
        lists.MapGet("/deleted", Deleted);
        lists.MapPost("/deleted/{versionId:guid}/restore", Restore);
    }

    /// <summary>"Added 23 from Prospects, today, 3:15 pm".</summary>
    public static string Describe(ClientListVersion v, DateTimeOffset now) => $"{v.Change}, {When(v.At, now)}";

    private static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var when = Words.Recently(at, now);
        return when.StartsWith("Today", StringComparison.Ordinal) || when.StartsWith("Yesterday", StringComparison.Ordinal)
            ? char.ToLowerInvariant(when[0]) + when[1..] : when;
    }

    private static IResult? Refused(ClaimsPrincipal user) => ClientEndpoints.CanEdit.Contains(user.FindFirstValue(SessionClaims.Role))
        ? null : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see lists but not change them.");

    private static IResult Problem(string title, int status = StatusCodes.Status400BadRequest) => Results.Problem(statusCode: status, title: title);

    /// <summary>The clients on a list as people, leaving out the business's own house share.</summary>
    private static async Task<List<Party>> PeopleAsync(PaddocksideDbContext db, ClientList list, CancellationToken cancellationToken)
    {
        var house = (await db.Tenants.SingleAsync(cancellationToken)).HousePartyId;
        var ids = list.Members.Select(m => m.PartyId).ToList();
        return await db.Parties.Where(p => ids.Contains(p.Id) && p.Id != house).ToListAsync(cancellationToken);
    }

    private static async Task<IResult> Duplicate(Guid id, ClientEndpoints.ListRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (Refused(user) is { } refused) return refused;
        if (await db.ClientLists.SingleOrDefaultAsync(l => l.Id == id, cancellationToken) is not { } from) return Results.NotFound();
        var name = request.Name?.Trim() ?? "";
        if (await db.ClientLists.AnyAsync(l => l.Name == name, cancellationToken)) return Problem($"There is already a list called {name}.", StatusCodes.Status409Conflict);
        var now = clock.GetUtcNow();
        ClientList copy;
        try
        {
            copy = new ClientList(from.TenantId, name, now);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        copy.Add(await PeopleAsync(db, from, cancellationToken), now);
        db.ClientLists.Add(copy);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(copy.TenantId, "list.duplicated", $"Made the list \"{copy.Name}\" as a copy of \"{from.Name}\" ({copy.Members.Count} on it)",
            "ClientList", copy.Id, cancellationToken: cancellationToken);
        return Results.Created($"/api/client-lists/{copy.Id}", new ClientEndpoints.ListView(copy.Id, copy.Name, copy.Members.Count));
    }

    private static async Task<IResult> Preview(Guid id, Guid from, PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        if (id == from) return Problem("Choose a different list to add.");
        var lists = await db.ClientLists.AsNoTracking().Where(l => l.Id == id || l.Id == from).ToListAsync(cancellationToken);
        if (lists.SingleOrDefault(l => l.Id == id) is not { } into || lists.SingleOrDefault(l => l.Id == from) is not { } source) return Results.NotFound();
        var on = into.Members.Select(m => m.PartyId).ToHashSet();
        var people = await PeopleAsync(db, source, cancellationToken);
        var already = people.Count(p => on.Contains(p.Id));
        return Results.Ok(new MergePreview(people.Count - already, already));
    }

    private static async Task<IResult> Merge(Guid id, MergeRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (Refused(user) is { } refused) return refused;
        if (id == request.FromId) return Problem("Choose a different list to add.");
        var lists = await db.ClientLists.Where(l => l.Id == id || l.Id == request.FromId).ToListAsync(cancellationToken);
        if (lists.SingleOrDefault(l => l.Id == id) is not { } into || lists.SingleOrDefault(l => l.Id == request.FromId) is not { } from) return Results.NotFound();
        var now = clock.GetUtcNow();
        var before = into.Snapshot();
        var people = await PeopleAsync(db, from, cancellationToken);
        var added = into.Add(people, now);
        await ListHistory.KeepAsync(db, into, before, $"Added {added} from {from.Name}", now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(into.TenantId, "list.merged", $"Added \"{from.Name}\" to \"{into.Name}\": {added} new, {people.Count - added} already on it",
            "ClientList", into.Id, cancellationToken: cancellationToken);
        return Results.Ok(new ClientEndpoints.Changed(added));
    }

    /// <summary>Back to the newest copy, which is then used up: Undo again goes back another step.</summary>
    private static async Task<IResult> Undo(Guid id, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, CancellationToken cancellationToken)
    {
        if (Refused(user) is { } refused) return refused;
        if (await db.ClientLists.SingleOrDefaultAsync(l => l.Id == id, cancellationToken) is not { } list) return Results.NotFound();
        var version = await db.ClientListVersions.Where(v => v.ListId == id && !v.Deleted).OrderByDescending(v => v.At).FirstOrDefaultAsync(cancellationToken);
        if (version is null) return Problem("Nothing to undo: this list hasn't changed since copies started being kept.");
        list.Restore(await ListHistory.StillHereAsync(db, version, cancellationToken));
        db.ClientListVersions.Remove(version);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(list.TenantId, "list.undone", $"Undid \"{version.Change}\" on \"{list.Name}\" ({list.Members.Count} on it now)",
            "ClientList", id, cancellationToken: cancellationToken);
        return Results.Ok(new Undone(version.Change, list.Members.Count));
    }

    /// <summary>Lists deleted in the last 30 days that haven't been brought back.</summary>
    private static async Task<IReadOnlyList<DeletedList>> Deleted(PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var cutoff = now - ClientListVersion.DeletedKeptFor;
        var live = (await db.ClientLists.AsNoTracking().Select(l => l.Id).ToListAsync(cancellationToken)).ToHashSet();
        return (await db.ClientListVersions.AsNoTracking().Where(v => v.Deleted && v.At >= cutoff).ToListAsync(cancellationToken))
            .Where(v => !live.Contains(v.ListId)).OrderByDescending(v => v.At)
            .Select(v => new DeletedList(v.Id, v.ListName, v.Places().Count, When(v.At, now))).ToList();
    }

    private static async Task<IResult> Restore(Guid versionId, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (Refused(user) is { } refused) return refused;
        var now = clock.GetUtcNow();
        var version = await db.ClientListVersions.SingleOrDefaultAsync(v => v.Id == versionId && v.Deleted, cancellationToken);
        if (version is null || version.At < now - ClientListVersion.DeletedKeptFor) return Results.NotFound();
        if (await db.ClientLists.AnyAsync(l => l.Id == version.ListId, cancellationToken)) return Problem("That list is already back.", StatusCodes.Status409Conflict);

        var name = version.ListName;
        if (await db.ClientLists.AnyAsync(l => l.Name == name, cancellationToken))
        {
            const string restored = " (restored)";
            name = (name.Length + restored.Length > ClientList.NameLength ? name[..(ClientList.NameLength - restored.Length)] : name) + restored;
            if (await db.ClientLists.AnyAsync(l => l.Name == name, cancellationToken))
                return Problem($"There is already a list called {name}. Rename it first.", StatusCodes.Status409Conflict);
        }

        var list = ClientList.Recreate(version.ListId, version.TenantId, name, now, await ListHistory.StillHereAsync(db, version, cancellationToken));
        db.ClientLists.Add(list);
        db.ClientListVersions.Remove(version);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(list.TenantId, "list.restored", $"Brought back the deleted list \"{list.Name}\" ({list.Members.Count} on it)",
            "ClientList", list.Id, cancellationToken: cancellationToken);
        return Results.Ok(new ClientEndpoints.ListView(list.Id, list.Name, list.Members.Count));
    }
}
