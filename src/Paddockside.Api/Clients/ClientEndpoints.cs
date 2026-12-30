using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Formatting;
using Paddockside.Api.Horses;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Clients;

/// <summary>
/// Clients: everyone the business has a relationship with (David, 15 Oct 2026). Current owners, past owners whose
/// horses have gone, and prospects who want to own one; each is shown as which they are, worked out from their
/// shares, never set by hand. Staff add prospects with how they know them (the Spam Act's record, messaging-channels.md
/// §7), correct contact details (identity-access.md: coordinators edit party contacts), resend a portal invitation,
/// and put any mix of clients on named lists such as "2026 prospective". Staff only. The client holding the house share (racing@ for Laurel Oak) is a client like any other.
/// </summary>
public static class ClientEndpoints
{
    public const string CurrentOwner = "Current owner", PastOwner = "Past owner", Prospect = "Prospect";

    /// <summary>
    /// The filter for everyone email can't reach: no address (removed after a bounce, being chased) or one that bounces
    /// (David, 21 Dec 2026). Their notes show on the row.
    /// </summary>
    public const string NoActiveEmail = "No active email";

    /// <param name="Horses">"Faultless Miss 12.5% · Northern Lark 5%", or for a past owner "Owned Ocean Ridge".</param>
    /// <param name="Notes">Their notes, given only under "No active email", where staff keep what they're chasing (David, 21 Dec 2026).</param>
    public sealed record ClientRow(Guid Id, string Name, string? Email, string? Mobile, string Status, string? Horses, bool SignedIn, bool EmailBounced,
        IReadOnlyList<string> Lists, string? Notes = null);

    public sealed record ClientHorse(Guid HorseId, string Name, string Share, string When);

    public sealed record ListRef(Guid Id, string Name);

    /// <param name="Invitation">Where their portal invitation is up to, in words; null for someone with nothing to be invited to.</param>
    public sealed record ClientDetail(Guid Id, string Name, string? Email, string? Mobile, string? HowWeKnowThem, string Status, string? Added, bool SignedIn,
        bool EmailBounced, string? Invitation, bool CanResend, IReadOnlyList<ClientHorse> CurrentHorses, IReadOnlyList<ClientHorse> PastHorses,
        IReadOnlyList<ListRef> Lists, string? Unsubscribed = null, ClientDetails? Details = null, string? SecondEmail = null, bool SecondEmailBounced = false,
        IReadOnlyList<ArchivedList>? Archived = null);

    /// <summary>A list they came off because they unsubscribed or lost their email address: why and when (David, 21 Dec 2026).</summary>
    public sealed record ArchivedList(Guid Id, string Name, string Why, string When);

    /// <summary>Everything else about them, from Relenta or typed in: never sent to, staff only.</summary>
    public sealed record ClientDetails(string? Title, string? Company, string? Address, string? Notes, string? OtherPhones, string? Website, string? Social,
        string? SourceGroups);

    /// <param name="Details">Null leaves their other details as they are; given, it replaces them (blank clears one).</param>
    public sealed record ClientRequest(string Name, string? Email, string? Mobile, string? HowWeKnowThem, IReadOnlyList<Guid>? ListIds = null, ClientDetails? Details = null,
        string? SecondEmail = null);

    /// <param name="LastChange">The change Undo would put back: "Added 23 from Prospects, 5 minutes ago".</param>
    /// <param name="Unsubscribed">How many have unsubscribed while on it, over its whole life (David, 21 Dec 2026).</param>
    /// <param name="NoEmail">How many came off it because their email address was removed, over its whole life.</param>
    public sealed record ListView(Guid Id, string Name, int Count, string? LastChange = null, int Unsubscribed = 0, string? Created = null, int NoEmail = 0);

    /// <summary>Someone who unsubscribed while on a list: when, from which mailout if known, and where they are now.</summary>
    /// <param name="From">The mailout whose link they clicked; null before 21 Dec 2026 or when it wasn't a mailout.</param>
    /// <param name="OnList">Still on the list.</param>
    /// <param name="BackOn">Put back on mailouts since (they asked).</param>
    /// <param name="Why">"Unsubscribed" or "No email address".</param>
    public sealed record UnsubscribedLine(Guid PartyId, string Name, string When, Guid? MailoutId, string? From, bool OnList, bool BackOn, string Why = "Unsubscribed");

    public sealed record ListRequest(string Name);

    public sealed record MembersRequest(IReadOnlyList<Guid> ClientIds);

    public sealed record Changed(int Count);

    internal static readonly string[] CanEdit = [nameof(MemberRole.Coordinator), nameof(MemberRole.Manager), nameof(MemberRole.TenantAdmin)];

    public static void MapClientEndpoints(this IEndpointRouteBuilder app)
    {
        var clients = app.MapGroup("/api/clients").RequireAuthorization(StaffPolicy.Name);
        clients.MapGet("/", List);
        clients.MapGet("/page", Page);
        clients.MapPost("/", Create);
        clients.MapGet("/{id:guid}", Get);
        clients.MapPut("/{id:guid}", Update);
        clients.MapPost("/{id:guid}/invitation", Resend);
        clients.MapPost("/{id:guid}/resubscribe", Resubscribe);

        var lists = app.MapGroup("/api/client-lists").RequireAuthorization(StaffPolicy.Name);
        lists.MapGet("/", Lists);
        lists.MapGet("/{id:guid}/unsubscribed", Unsubscribed);
        lists.MapPost("/", CreateList);
        lists.MapPut("/{id:guid}", RenameList);
        lists.MapPost("/{id:guid}/delete", DeleteList);
        lists.MapPost("/{id:guid}/add", (Guid id, MembersRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken ct) =>
            ChangeMembers(id, request, add: true, user, db, audit, clock, ct));
        lists.MapPost("/{id:guid}/remove", (Guid id, MembersRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken ct) =>
            ChangeMembers(id, request, add: false, user, db, audit, clock, ct));
        ClientListActions.Map(lists);
    }

    /// <summary>Every client, by name, filtered by what they are, a list, or what was typed.</summary>
    private static async Task<IReadOnlyList<ClientRow>> List(string? status, Guid? list, string? q, PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        var world = await WorldAsync(db, cancellationToken);
        var onList = list is { } listId ? world.Lists.SingleOrDefault(l => l.Id == listId)?.Members.Select(m => m.PartyId).ToHashSet() ?? [] : null;
        var search = q?.Trim();
        var noEmail = status == NoActiveEmail;
        return world.Clients
            .Select(p => (Party: p, Standing: world.Standing(p.Id)))
            .Where(x => status is null || (noEmail ? x.Party.SendableEmails.Count == 0 : x.Standing.Status == status))
            .Where(x => onList is null || onList.Contains(x.Party.Id))
            .Where(x => string.IsNullOrEmpty(search) || x.Party.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || x.Party.Contacts.Any(c => c.Value.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(x => x.Party.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(x => new ClientRow(x.Party.Id, x.Party.DisplayName, x.Party.PrimaryEmail?.Value, x.Party.PrimaryMobile?.Value, x.Standing.Status,
                x.Standing.Current.Count > 0 ? string.Join(" · ", x.Standing.Current.Select(h => $"{h.Name} {h.Share}"))
                : x.Standing.Past.Count > 0 ? $"Owned {string.Join(", ", x.Standing.Past.Select(h => h.Name))}" : null,
                x.Party.PersonId is not null, x.Party.EmailBounces,
                world.ListsOf(x.Party.Id).Select(l => l.Name).Order().ToList(), noEmail ? x.Party.Notes : null))
            .ToList();
    }

    /// <param name="Total">How many match in all; <paramref name="Rows"/> is one page of them.</param>
    public sealed record ClientPage(IReadOnlyList<ClientRow> Rows, int Total);

    /// <summary>One page of the Clients page's list, by name (David, 3 Dec 2026: the first 100, then 100 more at a time).</summary>
    private static async Task<ClientPage> Page(string? status, Guid? list, string? q, int? skip, int? take, PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        var all = await List(status, list, q, db, cancellationToken);
        var size = Math.Clamp(take ?? 100, 1, 500);
        return new ClientPage(all.Skip(Math.Max(0, skip ?? 0)).Take(size).ToList(), all.Count);
    }

    private static async Task<IResult> Get(Guid id, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var world = await WorldAsync(db, cancellationToken);
        if (world.Clients.SingleOrDefault(p => p.Id == id) is not { } party) return Results.NotFound();
        var standing = world.Standing(id);
        var invitation = await db.OwnerInvitations.AsNoTracking().SingleOrDefaultAsync(i => i.PartyId == id, cancellationToken);
        var now = clock.GetUtcNow();
        var isHouse = await db.Tenants.AnyAsync(t => t.HousePartyId == id, cancellationToken); // the business itself: never invited
        var invitationWords = isHouse ? null : party.PersonId is not null ? "Signed in to the owners' portal"
            : invitation is null ? standing.Status == CurrentOwner ? "Not invited yet" : null
            : invitation.Status switch
            {
                OwnerInvitationStatus.Queued => "Invitation on its way",
                OwnerInvitationStatus.Sent => $"Invited {Words.Recently(invitation.SentAt!.Value, now).ToLowerInvariant()}, not signed in yet",
                _ => $"Invitation not sent: {invitation.Note}",
            };
        return Results.Ok(new ClientDetail(party.Id, party.DisplayName, party.PrimaryEmail?.Value, party.PrimaryMobile?.Value, party.HowWeKnowThem, standing.Status,
            party.AddedAt is { } added ? Words.Day(added, now) : null, party.PersonId is not null, party.PrimaryEmail is { IsDeliverable: false },
            invitationWords, !isHouse && party.PersonId is null && standing.Status == CurrentOwner && party.PrimaryEmail is not null,
            standing.Current.Select(h => new ClientHorse(h.HorseId, h.Name, h.Share, $"since {Words.Day(h.At, now)}")).ToList(),
            standing.Past.Select(h => new ClientHorse(h.HorseId, h.Name, h.Share, $"until {Words.Day(h.At, now)}")).ToList(),
            world.ListsOf(id).OrderBy(l => l.Name).Select(l => new ListRef(l.Id, l.Name)).ToList(),
            party.UnsubscribedAt is { } gone ? $"Unsubscribed from mailouts {Words.Recently(gone, now).ToLowerInvariant()}" : null,
            new ClientDetails(party.Title, party.Company, party.Address, party.Notes, party.OtherPhones, party.Website, party.Social, party.SourceGroups),
            party.SecondEmail?.Value, party.SecondEmail is { IsDeliverable: false }, await ArchivedAsync(db, world, party.Id, now, cancellationToken)));
    }

    /// <summary>Lists they came off and aren't back on, newest first: why and when.</summary>
    private static async Task<List<ArchivedList>> ArchivedAsync(PaddocksideDbContext db, World world, Guid partyId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var current = world.ListsOf(partyId).Select(l => l.Id).ToHashSet();
        var names = world.Lists.ToDictionary(l => l.Id, l => l.Name);
        return (await db.ListUnsubscribes.AsNoTracking().Where(u => u.PartyId == partyId).ToListAsync(cancellationToken))
            .Where(u => !current.Contains(u.ClientListId) && names.ContainsKey(u.ClientListId))
            .OrderByDescending(u => u.At)
            .Select(u => new ArchivedList(u.ClientListId, names[u.ClientListId], Why(u.Reason), Words.Recently(u.At, now)))
            .ToList();
    }

    private static string Why(ListLeaveReason reason) => reason == ListLeaveReason.NoEmail ? "No email address" : "Unsubscribed";

    /// <param name="WasKnown">They were already known (a horse's contact, or someone staff replied to), and are now a client.</param>
    public sealed record Added(Guid Id, string Name, bool WasKnown);

    /// <summary>
    /// A prospect, or anyone not yet here: someone already known by their email is not added twice. A horse's trainer, vet
    /// or club, or someone staff replied to, added this way becomes a client under the name they already have.
    /// </summary>
    private static async Task<IResult> Create(ClientRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see clients but not add them.");
        var email = Clean(request.Email)?.ToLowerInvariant();
        if (email is not null && await ByEmailAsync(db, email, null, cancellationToken) is { } existing)
        {
            if (await ClientAsync(db, existing.Id, cancellationToken) is null)
                return await MakeClientAsync(existing, request, db, audit, clock.GetUtcNow(), cancellationToken);
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"{existing.DisplayName} already has that email address.",
                extensions: new Dictionary<string, object?> { ["clientId"] = existing.Id });
        }

        if (email is null && Clean(request.Mobile) is null) return Problem("Give an email address or a mobile number, so they can be reached.");
        var second = Clean(request.SecondEmail)?.ToLowerInvariant();
        if (second is not null && await ByEmailAsync(db, second, null, cancellationToken) is { } holder)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"{holder.DisplayName} already has {second}.",
                extensions: new Dictionary<string, object?> { ["clientId"] = holder.Id });

        var tenantId = (await db.Tenants.SingleAsync(cancellationToken)).Id;
        var now = clock.GetUtcNow();
        Party party;
        try
        {
            if (string.IsNullOrWhiteSpace(request.Name)) return Problem("Give their name.");
            party = Party.Client(tenantId, request.Name, request.HowWeKnowThem, now);
            if (email is not null) party.AddEmail(email);
            party.SetSecondEmail(second);
            if (Clean(request.Mobile) is { } mobile) party.AddMobile(mobile);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        db.Parties.Add(party);
        await PutOnListsAsync(db, request.ListIds, party, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(tenantId, "client.added", $"Added {party.DisplayName} as a client", "Party", party.Id, cancellationToken: cancellationToken);
        return Results.Created($"/api/clients/{party.Id}", new Added(party.Id, party.DisplayName, false));
    }

    private static async Task<IResult> MakeClientAsync(Party known, ClientRequest request, PaddocksideDbContext db, AuditLog audit, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            known.MakeClient(Clean(request.HowWeKnowThem) ?? "Already in touch by email", now);
            if (known.PrimaryMobile is null && Clean(request.Mobile) is { } mobile) known.AddMobile(mobile);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        await PutOnListsAsync(db, request.ListIds, known, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(known.TenantId, "client.added", $"Made {known.DisplayName} a client (already known here by email)", "Party", known.Id,
            cancellationToken: cancellationToken);
        return Results.Created($"/api/clients/{known.Id}", new Added(known.Id, known.DisplayName, true));
    }

    /// <summary>Their name, email, mobile and how we know them. A mistyped email is replaced, not kept beside the right one.</summary>
    private static async Task<IResult> Update(Guid id, ClientRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see clients but not change their details.");
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        var party = await db.Parties.SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (party is null) return Results.NotFound();

        var email = Clean(request.Email)?.ToLowerInvariant();
        if (email is not null && await ByEmailAsync(db, email, id, cancellationToken) is { } other)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"{other.DisplayName} already has that email address.",
                extensions: new Dictionary<string, object?> { ["clientId"] = other.Id });
        // Removing a bounced address with nothing to replace it yet is allowed (David, 21 Dec 2026): staff note it and chase.
        var second = Clean(request.SecondEmail)?.ToLowerInvariant();
        if (second is not null && await ByEmailAsync(db, second, id, cancellationToken) is { } holder)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"{holder.DisplayName} already has {second}.",
                extensions: new Dictionary<string, object?> { ["clientId"] = holder.Id });

        var before = Describe(party);
        var hadEmail = party.PrimaryEmail is not null;
        try
        {
            party.Rename(request.Name ?? "");
            party.ChangeEmail(email);
            party.SetSecondEmail(second);
            party.ChangeMobile(Clean(request.Mobile));
            party.SetHowWeKnowThem(request.HowWeKnowThem);
            if (request.Details is { } d) party.SetDetails(d.Title, d.Company, d.Address, d.Notes, d.OtherPhones, d.Website, d.Social);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        // No email address, no current lists; an address added again puts them back (David, 21 Dec 2026).
        var now = clock.GetUtcNow();
        if (hadEmail && party.PrimaryEmail is null) await ListLeaving.TakeOffAsync(db, party.Id, ListLeaveReason.NoEmail, null, now, cancellationToken);
        else if (!hadEmail && party.PrimaryEmail is not null) await ListLeaving.PutBackAsync(db, party, now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(tenant.Id, "client.updated", $"Changed {before} to {Describe(party)}", "Party", party.Id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>"Ann Lee &lt;ann@home, ann@work&gt; +61412…", for the audit trail.</summary>
    private static string Describe(Party party) =>
        $"{party.DisplayName} <{EmailList.Join(party.EmailAddresses)}> {party.PrimaryMobile?.Value}";

    /// <summary>Their owners' portal invitation again, to their current address: it went to a mistyped one, or was lost.</summary>
    private static async Task<IResult> Resend(Guid id, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see clients but not send invitations.");
        var world = await WorldAsync(db, cancellationToken);
        if (world.Clients.SingleOrDefault(p => p.Id == id) is not { } party) return Results.NotFound();
        var standing = world.Standing(id);
        if (await db.Tenants.AnyAsync(t => t.HousePartyId == id, cancellationToken)) return Problem($"{party.DisplayName} holds the house share, so it isn't invited to the owners' portal.");
        if (standing.Status != CurrentOwner) return Problem("Only current owners are invited to the owners' portal.");
        if (party.PersonId is not null) return Problem($"{party.DisplayName} already signs in to the owners' portal.");
        if (party.PrimaryEmail is null) return Problem($"Add an email address for {party.DisplayName} first.");

        var now = clock.GetUtcNow();
        var invitation = await db.OwnerInvitations.SingleOrDefaultAsync(i => i.PartyId == id, cancellationToken);
        if (invitation is null) db.OwnerInvitations.Add(new OwnerInvitation(party.TenantId, id, standing.Current[0].HorseId, now));
        else invitation.Resend(now);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(party.TenantId, "client.invited", $"Sent {party.DisplayName}'s portal invitation again, to {party.PrimaryEmail.Value}",
            "Party", id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>They asked to be put back on mailouts (staff record it; nobody else can).</summary>
    private static async Task<IResult> Resubscribe(Guid id, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see clients but not change them.");
        var party = await db.Parties.SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (party is null) return Results.NotFound();
        party.Resubscribe();
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(party.TenantId, "client.resubscribed", $"{party.DisplayName} put back on mailouts, at their request", "Party", id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    /// <summary>A new client on the lists ticked for them, keeping a copy of each list first.</summary>
    private static async Task PutOnListsAsync(PaddocksideDbContext db, IReadOnlyList<Guid>? listIds, Party party, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var list in await db.ClientLists.Where(l => (listIds ?? Array.Empty<Guid>()).Contains(l.Id)).ToListAsync(cancellationToken))
        {
            var before = list.Snapshot();
            list.Add([party], now);
            await ListHistory.KeepAsync(db, list, before, $"Added {party.DisplayName}", now, cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<ListView>> Lists(PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        var latest = await ListHistory.LatestAsync(db, cancellationToken);
        var now = clock.GetUtcNow();
        var left = (await db.ListUnsubscribes.AsNoTracking().GroupBy(u => new { u.ClientListId, u.Reason }).Select(g => new { g.Key.ClientListId, g.Key.Reason, Count = g.Count() })
            .ToListAsync(cancellationToken)).ToDictionary(x => (x.ClientListId, x.Reason), x => x.Count);
        return (await db.ClientLists.AsNoTracking().ToListAsync(cancellationToken))
            .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .Select(l => new ListView(l.Id, l.Name, l.Members.Count, latest.TryGetValue(l.Id, out var v) ? ClientListActions.Describe(v, now) : null,
                left.GetValueOrDefault((l.Id, ListLeaveReason.Unsubscribed)), Words.Day(l.CreatedAt, now), left.GetValueOrDefault((l.Id, ListLeaveReason.NoEmail))))
            .ToList();
    }

    /// <summary>Everyone who came off this list because they unsubscribed or lost their email address, newest first, kept for the life of the list.</summary>
    private static async Task<IResult> Unsubscribed(Guid id, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (await db.ClientLists.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, cancellationToken) is not { } list) return Results.NotFound();
        var records = await db.ListUnsubscribes.AsNoTracking().Where(u => u.ClientListId == id).OrderByDescending(u => u.At).ToListAsync(cancellationToken);
        var partyIds = records.Select(r => r.PartyId).ToList();
        var parties = await db.Parties.AsNoTracking().Where(p => partyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var mailoutIds = records.Where(r => r.MailoutId is not null).Select(r => r.MailoutId!.Value).Distinct().ToList();
        var subjects = await db.Mailouts.AsNoTracking().Where(m => mailoutIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Subject, cancellationToken);
        var onList = list.Members.Select(m => m.PartyId).ToHashSet();
        var now = clock.GetUtcNow();
        return Results.Ok(records.Where(r => parties.ContainsKey(r.PartyId)).Select(r => new UnsubscribedLine(r.PartyId, parties[r.PartyId].DisplayName,
                Words.Recently(r.At, now), r.MailoutId, r.MailoutId is { } m ? subjects.GetValueOrDefault(m) : null, onList.Contains(r.PartyId),
                r.Reason == ListLeaveReason.NoEmail ? parties[r.PartyId].PrimaryEmail is not null : parties[r.PartyId].UnsubscribedAt is null, Why(r.Reason)))
            .ToList());
    }

    private static async Task<IResult> CreateList(ListRequest request, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see lists but not make them.");
        var name = request.Name?.Trim() ?? "";
        if (await db.ClientLists.AnyAsync(l => l.Name == name, cancellationToken))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"There is already a list called {name}.");
        ClientList list;
        try
        {
            list = new ClientList((await db.Tenants.SingleAsync(cancellationToken)).Id, name, clock.GetUtcNow());
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        db.ClientLists.Add(list);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(list.TenantId, "list.created", $"Made the list \"{list.Name}\"", "ClientList", list.Id, cancellationToken: cancellationToken);
        return Results.Created($"/api/client-lists/{list.Id}", new ListView(list.Id, list.Name, 0));
    }

    private static async Task<IResult> RenameList(Guid id, ListRequest request, ClaimsPrincipal user, PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see lists but not change them.");
        var list = await db.ClientLists.SingleOrDefaultAsync(l => l.Id == id, cancellationToken);
        if (list is null) return Results.NotFound();
        var name = request.Name?.Trim() ?? "";
        if (await db.ClientLists.AnyAsync(l => l.Name == name && l.Id != id, cancellationToken))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"There is already a list called {name}.");
        try
        {
            list.Rename(name);
        }
        catch (DomainException ex)
        {
            return Problem(ex.Message);
        }

        await db.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>The list goes; the clients on it stay.</summary>
    private static async Task<IResult> DeleteList(Guid id, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see lists but not delete them.");
        var list = await db.ClientLists.SingleOrDefaultAsync(l => l.Id == id, cancellationToken);
        if (list is null) return Results.NotFound();
        await ListHistory.KeepAsync(db, list, list.Snapshot(), "Deleted the list", clock.GetUtcNow(), cancellationToken, deleted: true);
        db.ClientLists.Remove(list);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(list.TenantId, "list.deleted", $"Deleted the list \"{list.Name}\" ({list.Members.Count} on it; the clients stay)",
            "ClientList", id, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeMembers(Guid id, MembersRequest request, bool add, ClaimsPrincipal user, PaddocksideDbContext db, AuditLog audit,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!CanEdit.Contains(user.FindFirstValue(SessionClaims.Role)))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your role can see lists but not change them.");
        var list = await db.ClientLists.SingleOrDefaultAsync(l => l.Id == id, cancellationToken);
        if (list is null) return Results.NotFound();
        var ids = (request.ClientIds ?? []).Distinct().ToList();
        if (ids.Count == 0) return Problem("Choose who to " + (add ? "add." : "take off."));

        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        var before = list.Snapshot();
        int changed;
        if (add)
        {
            var parties = await db.Parties.Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken);
            if (parties.Count != ids.Count) return Results.NotFound();
            changed = list.Add(parties, clock.GetUtcNow());
        }
        else
        {
            changed = list.Remove(ids);
        }

        await ListHistory.KeepAsync(db, list, before, add ? $"Added {changed} {(changed == 1 ? "client" : "clients")}" : $"Took {changed} {(changed == 1 ? "client" : "clients")} off",
            clock.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(list.TenantId, add ? "list.added" : "list.removed", $"{(add ? "Added" : "Took")} {changed} {(changed == 1 ? "client" : "clients")} {(add ? "to" : "off")} \"{list.Name}\"",
            "ClientList", id, cancellationToken: cancellationToken);
        return Results.Ok(new Changed(changed));
    }

    /// <summary>A share in a horse: now (since when), or in the past (until when).</summary>
    private sealed record Holding(Guid HorseId, string Name, string Share, DateTimeOffset At);

    /// <summary>Everyone, their shares and the lists, read once: a business has hundreds of clients, not millions.</summary>
    private sealed class World(List<Party> clients, List<Horse> horses, List<ClientList> lists)
    {
        public List<Party> Clients { get; } = clients;

        public List<ClientList> Lists { get; } = lists;

        /// <summary>Everyone's shares, by person and horse, worked out once (3 Dec 2026: per client it was every client times every share).</summary>
        private readonly Lazy<ILookup<Guid, (Horse Horse, List<ManagedInterest> Interests)>> _holdings = new(() => horses
            .SelectMany(h => h.Interests.GroupBy(i => i.PartyId).Select(g => (Party: g.Key, Horse: h, Interests: g.ToList())))
            .ToLookup(x => x.Party, x => (x.Horse, x.Interests)));

        private readonly Lazy<ILookup<Guid, ClientList>> _listsOf = new(() => lists.SelectMany(l => l.Members.Select(m => (m.PartyId, List: l))).ToLookup(x => x.PartyId, x => x.List));

        /// <summary>The lists someone is on.</summary>
        public IEnumerable<ClientList> ListsOf(Guid partyId) => _listsOf.Value[partyId].Distinct();

        public (string Status, List<Holding> Current, List<Holding> Past) Standing(Guid partyId)
        {
            var current = new List<Holding>();
            var past = new List<Holding>();
            foreach (var (horse, theirs) in _holdings.Value[partyId])
            {
                var period = horse.CurrentManagementPeriod;
                var now = theirs.Where(i => period is not null && i.ManagementPeriodId == period.Id && i.IsActive).ToList();
                var pending = theirs.Where(i => period is not null && i.ManagementPeriodId == period.Id && i.State == InterestState.Pending).ToList();
                if (now.Count > 0)
                    current.Add(new Holding(horse.Id, horse.Name, HorseAdminEndpoints.Percent(now.Sum(i => i.Units)), now.Min(i => i.EffectiveFrom)));
                else if (pending.Count > 0)
                    current.Add(new Holding(horse.Id, horse.Name, "(share to confirm)", pending.Min(i => i.EffectiveFrom)));
                else
                    past.Add(new Holding(horse.Id, horse.Name, "",
                        theirs.Max(i => i.EffectiveTo) ?? horse.ManagementPeriods.Where(p => p.To is not null).Max(p => p.To) ?? theirs.Max(i => i.EffectiveFrom)));
            }

            return (current.Count > 0 ? CurrentOwner : past.Count > 0 ? PastOwner : Prospect, current.OrderBy(h => h.Name).ToList(), past.OrderBy(h => h.Name).ToList());
        }
    }

    private static async Task<World> WorldAsync(PaddocksideDbContext db, CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var parties = await db.Parties.AsNoTracking().ToListAsync(cancellationToken);
        var horses = await db.Horses.AsNoTracking().Include(h => h.ManagementPeriods).Include(h => h.Interests).AsSplitQuery().ToListAsync(cancellationToken);
        var lists = await db.ClientLists.AsNoTracking().ToListAsync(cancellationToken);

        // Being known isn't being a client (David, 25 Nov 2026). A client has owned a share, is on a list, or was added by staff
        // or an import; a horse's trainer, vet, authority or club, and someone staff only replied to, isn't one until made one.
        var contacts = (await db.HorseContacts.AsNoTracking().Select(c => c.PartyId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var owners = horses.SelectMany(h => h.Interests).Select(i => i.PartyId).ToHashSet();
        var listed = lists.SelectMany(l => l.Members).Select(m => m.PartyId).ToHashSet();
        parties = parties.Where(p => p.MadeClientAt is not null || owners.Contains(p.Id) || listed.Contains(p.Id) || (p.AddedAt is not null && !contacts.Contains(p.Id))).ToList();
        return new World(parties, horses, lists);
    }

    /// <summary>
    /// The client with this id, to give a share to: the same people the Clients page lists. Null for anyone else:
    /// another business's client, and anyone only known as a horse's contact or from an email staff replied to.
    /// </summary>
    /// <summary>Which of these people are clients, by the same rule as the Clients page (<see cref="WorldAsync"/>).</summary>
    internal static async Task<HashSet<Guid>> ClientsAmongAsync(PaddocksideDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        var parties = await db.Parties.AsNoTracking().Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.MadeClientAt, p.AddedAt }).ToListAsync(cancellationToken);
        var contacts = (await db.HorseContacts.AsNoTracking().Where(c => ids.Contains(c.PartyId)).Select(c => c.PartyId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var owners = (await db.Horses.AsNoTracking().SelectMany(h => h.Interests).Where(i => ids.Contains(i.PartyId)).Select(i => i.PartyId).Distinct()
            .ToListAsync(cancellationToken)).ToHashSet();
        var listed = (await db.ClientLists.AsNoTracking().ToListAsync(cancellationToken)).SelectMany(l => l.Members).Select(m => m.PartyId).ToHashSet();
        return parties.Where(p => p.MadeClientAt is not null || owners.Contains(p.Id) || listed.Contains(p.Id) || (p.AddedAt is not null && !contacts.Contains(p.Id)))
            .Select(p => p.Id).ToHashSet();
    }

    internal static async Task<Party?> ClientAsync(PaddocksideDbContext db, Guid? id, CancellationToken cancellationToken)
    {
        if (id is not { } partyId) return null;
        if (await db.Parties.SingleOrDefaultAsync(p => p.Id == partyId, cancellationToken) is not { } party) return null;
        if (party.MadeClientAt is not null) return party;
        if (party.AddedAt is not null && !await db.HorseContacts.AnyAsync(c => c.PartyId == partyId, cancellationToken)) return party;
        return await db.Horses.AnyAsync(h => h.Interests.Any(i => i.PartyId == partyId), cancellationToken)
            || await db.ClientLists.AnyAsync(l => l.Members.Any(m => m.PartyId == partyId), cancellationToken) ? party : null;
    }

    /// <summary>
    /// Who a set of lists, kinds of client and people picked by hand comes to, once each: the people for a mailout.
    /// </summary>
    internal static async Task<List<Party>> ChooseAsync(PaddocksideDbContext db, IReadOnlyCollection<Guid> listIds, IReadOnlyCollection<string> statuses,
        IReadOnlyCollection<Guid> clientIds, CancellationToken cancellationToken)
    {
        var world = await WorldAsync(db, cancellationToken);
        var onLists = world.Lists.Where(l => listIds.Contains(l.Id)).SelectMany(l => l.Members).Select(m => m.PartyId).ToHashSet();
        return world.Clients
            .Where(p => onLists.Contains(p.Id) || clientIds.Contains(p.Id) || (statuses.Count > 0 && statuses.Contains(world.Standing(p.Id).Status)))
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<Party?> ByEmailAsync(PaddocksideDbContext db, string email, Guid? except, CancellationToken cancellationToken) =>
        await db.Parties.FirstOrDefaultAsync(p => p.Id != except && p.Contacts.Any(c => c.Kind == ContactKind.Email && c.Value == email), cancellationToken);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IResult Problem(string title) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);
}
