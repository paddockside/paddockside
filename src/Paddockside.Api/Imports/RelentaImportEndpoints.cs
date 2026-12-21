using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Horses;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Imports;

/// <summary>
/// Bringing Laurel Oak's clients across from Relenta (David, 23 Oct 2026). Everyone in the file comes in, so nobody
/// is lost, and everyone in it is a client (P65), even someone already known here only from an email or as a horse's
/// trainer (David, 30 Nov 2026). Someone already here is filled in, not doubled: by email, or without one by their mobile
/// or by their name among those who came from Relenta, so the same file can be imported again. The preview reads the file and saves
/// nothing: how many are new, and every Relenta group sorted three ways (a horse already in Paddockside, a list, or
/// probably a horse). Staff then choose which groups become client lists and which horses to link; linked people
/// are "share to confirm" on the horse, with no access, updates or invitation until their share is entered. Every
/// client keeps the groups they were in, so a horse added later for its history can find its people.
/// </summary>
public static class RelentaImportEndpoints
{
    public sealed record GroupView(string Name, int Contacts, string Kind, Guid? HorseId, string? Horse);

    public sealed record Couple(int Row, string Name);

    public sealed record PreviewView(int Contacts, int New, int Existing, int WithoutEmail, int Unsubscribed, IReadOnlyList<GroupView> Groups, IReadOnlyList<Couple> Couples);

    /// <param name="Lists">Groups to keep as client lists (made if missing).</param>
    /// <param name="Horses">Groups naming a horse here, whose people are linked to it, share to confirm.</param>
    public sealed record ImportChoices(IReadOnlyList<string>? Lists, IReadOnlyList<string>? Horses);

    public sealed record ImportResult(int Added, int Updated, int Unsubscribed, int ListsMade, int OnLists, int LinkedToHorses, IReadOnlyList<Couple> Couples);

    public const long MaxFileBytes = 20L * 1024 * 1024;

    private static readonly string[] CanImport = [nameof(MemberRole.Manager), nameof(MemberRole.TenantAdmin)];

    public static void MapRelentaImportEndpoints(this IEndpointRouteBuilder app)
    {
        var imports = app.MapGroup("/api/imports/relenta").RequireAuthorization(StaffPolicy.Name).DisableAntiforgery();
        imports.MapPost("/preview", Preview);
        imports.MapPost("/", Import);
    }

    private static async Task<IResult> Preview(HttpRequest request, ClaimsPrincipal user, PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        var read = await ReadAsync(request, user, cancellationToken);
        if (read.Contacts is not { } contacts) return read.Problem!;
        var horses = await HorseNamesAsync(db, cancellationToken);
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var matcher = new Matcher(await db.Parties.AsNoTracking().ToListAsync(cancellationToken));

        var groups = contacts.SelectMany(c => c.Groups).GroupBy(RelentaCsv.Normalise)
            .Select(g =>
            {
                var name = g.First();
                var horseId = RelentaCsv.HorseFor(name, horses.ByName);
                return new GroupView(name, g.Count(), RelentaCsv.Classify(name, horses.ByName).ToString(), horseId, horseId is { } h ? horses.Names[h] : null);
            })
            .OrderBy(g => g.Kind).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existing = 0;
        foreach (var contact in contacts)
            if (matcher.Find(contact) is not null) existing++;
            else matcher.Added(contact, new Party(tenant.Id, contact.Name)); // counted, never saved
        return Results.Ok(new PreviewView(contacts.Count, contacts.Count - existing, existing, contacts.Count(c => c.Email is null), contacts.Count(c => c.Unsubscribed),
            groups, contacts.Where(c => c.LooksLikeACouple).Select(c => new Couple(c.Row, c.Name)).ToList()));
    }

    /// <summary>The businesses with an import under way (one app server): a second click while the first runs would double everyone.</summary>
    private static readonly ConcurrentDictionary<string, bool> Running = new();

    private static async Task<IResult> Import(HttpRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var business = user.FindFirstValue(SessionClaims.Tenant) ?? "";
        if (!Running.TryAdd(business, true))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "An import for this business is still running. Look at Clients in a few minutes; importing the same file again after that doubles nobody.");
        try
        {
            return await ImportAsync(request, user, db, audit, clock, cancellationToken);
        }
        finally
        {
            Running.TryRemove(business, out _);
        }
    }

    private static async Task<IResult> ImportAsync(HttpRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var read = await ReadAsync(request, user, cancellationToken);
        if (read.Contacts is not { } contacts) return read.Problem!;

        // Read: from here it finishes even if the browser stops waiting. It's all or nothing, and the same file again doubles nobody.
        var finish = CancellationToken.None;
        var choices = read.Choices ?? new ImportChoices([], []);
        var keepLists = (choices.Lists ?? []).Select(RelentaCsv.Normalise).ToHashSet();
        var linkHorses = (choices.Horses ?? []).Select(RelentaCsv.Normalise).ToHashSet();

        var tenant = await db.Tenants.SingleAsync(finish);
        var now = clock.GetUtcNow();
        var parties = await db.Parties.ToListAsync(finish);
        var matcher = new Matcher(parties);
        var horseNames = await HorseNamesAsync(db, finish);
        var horseIds = horseNames.Names.Keys.ToList();
        var horses = await db.Horses.Include(h => h.ManagementPeriods).Include(h => h.Interests).AsSplitQuery()
            .Where(h => horseIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, finish);
        var lists = (await db.ClientLists.ToListAsync(finish)).ToDictionary(l => RelentaCsv.Normalise(l.Name));
        var before = lists.Values.ToDictionary(l => l.Id, l => l.Snapshot()); // so an import onto a list can be undone

        var (added, updated, unsubscribed, listsMade, onLists, linked) = (0, 0, 0, 0, 0, 0);
        var syndicates = new Dictionary<Guid, HoldingEntity>();

        // A whole account is thousands of people (David, 30 Nov 2026): nothing is re-checked after each one, only once at the end.
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var contact in contacts)
            {
                // The same person if they're already here; everyone else is new (nobody in the file is left out).
                var how = contact.Since is { } since ? $"Relenta contact since {since:MMMM yyyy}" : "Imported from Relenta";
                if (matcher.Find(contact) is { } party)
                {
                    updated++;
                }
                else
                {
                    party = Party.Client(tenant.Id, contact.Name, how, now);
                    if (contact.Email is { } address) party.AddEmail(address);
                    db.Parties.Add(party);
                    matcher.Added(contact, party);
                    added++;
                }

                // In Relenta, so a client: someone known only from an email, or as a horse's trainer, is one from now on.
                party.MakeClient(how, now);

                if (contact.Mobile is { } mobile && party.PrimaryMobile is null) party.AddMobile(mobile);
                party.SetDetails(contact.Title ?? party.Title, contact.Company ?? party.Company, contact.Address ?? party.Address,
                    Join(party.Notes, contact.Notes), Join(party.OtherPhones, contact.OtherPhones, "; "), contact.Website ?? party.Website, contact.Social ?? party.Social);
                party.RecordSource(contact.Since, string.Join("; ", contact.Groups));
                if (contact.Unsubscribed && party.UnsubscribedAt is null)
                {
                    party.Unsubscribe(now);
                    unsubscribed++;
                    await Mailouts.MailoutEndpoints.TakeOffListsAsync(db, party.Id, null, now, cancellationToken);
                }

                foreach (var group in contact.Groups)
                {
                    var key = RelentaCsv.Normalise(group);
                    if (keepLists.Contains(key))
                    {
                        if (!lists.TryGetValue(key, out var list))
                        {
                            list = new ClientList(tenant.Id, group.Length > ClientList.NameLength ? group[..ClientList.NameLength] : group, now);
                            db.ClientLists.Add(list);
                            lists[key] = list;
                            listsMade++;
                        }

                        onLists += list.Add([party], now);
                    }

                    // A horse here: linked, share to confirm, unless they already have a share in it.
                    if (linkHorses.Contains(key) && RelentaCsv.HorseFor(group, horseNames.ByName) is { } horseId && horses.TryGetValue(horseId, out var horse)
                        && horse.CurrentManagementPeriod is { } period
                        && !horse.Interests.Any(i => i.PartyId == party.Id && i.ManagementPeriodId == period.Id && (i.IsActive || i.State == InterestState.Pending)))
                    {
                        if (!syndicates.TryGetValue(horse.Id, out var holding))
                            syndicates[horse.Id] = holding = await HorseAdminEndpoints.HoldingAsync(db, horse, HoldingEntityType.ManagedSyndicate, $"{horse.Name} Syndicate", finish);
                        horse.AddShareToConfirm(party, holding, now);
                        linked++;
                    }
                }
            }
        }
        catch (DomainException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: ex.Message);
        }
        finally
        {
            db.ChangeTracker.AutoDetectChangesEnabled = true;
        }

        foreach (var list in lists.Values.Where(l => before.ContainsKey(l.Id)))
            await Clients.ListHistory.KeepAsync(db, list, before[list.Id], $"Relenta import added {list.Members.Count - before[list.Id].Count}", now, finish);
        db.ChangeTracker.DetectChanges();
        await db.SaveChangesAsync(finish);
        await audit.RecordAsync(tenant.Id, "clients.imported",
            $"Imported {contacts.Count} Relenta contacts: {added} new, {updated} updated, {unsubscribed} unsubscribed, {onLists} placed on lists, {linked} linked to horses (share to confirm)",
            "Tenant", tenant.Id, cancellationToken: finish);
        return Results.Ok(new ImportResult(added, updated, unsubscribed, listsMade, onLists, linked,
            contacts.Where(c => c.LooksLikeACouple).Select(c => new Couple(c.Row, c.Name)).ToList()));
    }

    private sealed record Read(IReadOnlyList<RelentaContact>? Contacts, ImportChoices? Choices, IResult? Problem);

    /// <summary>The uploaded file (and the choices, for an import), read and checked; or why not.</summary>
    private static async Task<Read> ReadAsync(HttpRequest request, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!CanImport.Contains(user.FindFirstValue(SessionClaims.Role)))
            return new(null, null, Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Importing clients is for managers and admins."));
        if (!request.HasFormContentType) return new(null, null, Results.Problem(statusCode: 400, title: "Choose the Relenta export file."));
        var form = await request.ReadFormAsync(cancellationToken);
        if (form.Files.GetFile("file") is not { Length: > 0 } file) return new(null, null, Results.Problem(statusCode: 400, title: "Choose the Relenta export file."));
        if (file.Length > MaxFileBytes) return new(null, null, Results.Problem(statusCode: 400, title: "That file is too big for one import."));

        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var (contacts, problem) = RelentaCsv.Read(await reader.ReadToEndAsync(cancellationToken));
        if (problem is not null) return new(null, null, Results.Problem(statusCode: 400, title: problem));
        var choices = form["choices"].ToString() is { Length: > 0 } json
            ? JsonSerializer.Deserialize<ImportChoices>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            : null;
        return new(contacts, choices, null);
    }

    private sealed record HorseNames(Dictionary<string, Guid> ByName, Dictionary<Guid, string> Names);

    /// <summary>Every horse under management, by each of its names (a sale lot that was named later answers to both).</summary>
    private static async Task<HorseNames> HorseNamesAsync(PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        var horses = (await db.Horses.AsNoTracking().Include(h => h.ManagementPeriods).ToListAsync(cancellationToken)).Where(h => h.CurrentManagementPeriod is not null).ToList();
        var byName = new Dictionary<string, Guid>();
        foreach (var horse in horses)
            foreach (var name in horse.Names.Select(n => n.Name).Append(horse.Name))
                byName.TryAdd(RelentaCsv.Normalise(name), horse.Id);
        return new HorseNames(byName, horses.ToDictionary(h => h.Id, h => h.Name));
    }

    /// <summary>
    /// Who in the file is already here. By email when they have one (two rows with one address are one person). Without
    /// one, by their mobile, or else by the same name among people with no email who came from Relenta; each person here
    /// answers for one row only, so two "John Smith"s stay two however often the file is imported.
    /// </summary>
    private sealed class Matcher
    {
        private readonly Dictionary<string, Party> _byEmail = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<Party>> _byMobile = [];
        private readonly Dictionary<string, List<Party>> _byName = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<Party> _taken = new(ReferenceEqualityComparer.Instance);

        public Matcher(IEnumerable<Party> parties)
        {
            foreach (var party in parties.OrderBy(p => p.Id.ToString(), StringComparer.Ordinal)) // the order they were made in
            {
                var emails = party.Contacts.Where(c => c.Kind == ContactKind.Email).Select(c => c.Value).ToList();
                foreach (var email in emails) _byEmail.TryAdd(email, party);
                foreach (var mobile in party.Contacts.Where(c => c.Kind == ContactKind.Mobile)) Add(_byMobile, mobile.Value, party);
                if (emails.Count == 0 && FromRelenta(party)) Add(_byName, party.DisplayName.Trim(), party);
            }
        }

        public Party? Find(RelentaContact contact) => contact.Email is { } email
            ? _byEmail.GetValueOrDefault(email)
            : Take(_byMobile, contact.Mobile) ?? Take(_byName, contact.Name.Trim());

        /// <summary>A new client for a row; in a preview, one made only to be counted.</summary>
        public void Added(RelentaContact contact, Party party)
        {
            if (contact.Email is { } email) { _byEmail.TryAdd(email, party); return; }
            if (contact.Mobile is { } mobile) Add(_byMobile, mobile, party);
            Add(_byName, contact.Name.Trim(), party);
            _taken.Add(party);
        }

        private Party? Take(Dictionary<string, List<Party>> index, string? key) =>
            key is not null && index.TryGetValue(key, out var list) && list.FirstOrDefault(p => !_taken.Contains(p)) is { } party && _taken.Add(party) ? party : null;

        private static bool FromRelenta(Party party) => party.SourceGroups is not null
            || party.HowWeKnowThem is { } how && (how.StartsWith("Relenta contact since", StringComparison.Ordinal) || how == "Imported from Relenta");

        private static void Add(Dictionary<string, List<Party>> index, string key, Party party)
        {
            if (!index.TryGetValue(key, out var list)) index[key] = list = [];
            list.Add(party);
        }
    }

    private static string? Join(string? existing, string? more, string separator = "\n\n") =>
        more is null ? existing : existing is null ? more : existing.Contains(more, StringComparison.Ordinal) ? existing : existing + separator + more;
}
