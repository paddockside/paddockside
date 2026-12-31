using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Paddockside.Application.Tenancy;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Isolation.Tests;

/// <summary>
/// A throwaway SQL Server database, built by applying the real migrations and seeded with two tenants that
/// have the same shape of data. Uses <c>PADDOCKSIDE_TEST_SQL</c> when set (CI), otherwise LocalDB.
/// Fails — never skips — when no server is reachable: an isolation suite that silently does not run is
/// worse than none.
/// </summary>
public sealed class IsolationDatabase : IAsyncLifetime
{
    private const string LocalDb = "Server=(localdb)\\Paddockside;Integrated Security=true;TrustServerCertificate=true";

    public string ConnectionString { get; }

    public IsolationDatabase()
    {
        var server = Environment.GetEnvironmentVariable("PADDOCKSIDE_TEST_SQL") is { Length: > 0 } configured ? configured : LocalDb;
        ConnectionString = new SqlConnectionStringBuilder(server) { InitialCatalog = $"PaddocksideIsolation_{Guid.NewGuid():N}" }.ConnectionString;
    }

    public SeededTenant A { get; private set; } = null!;

    public SeededTenant B { get; private set; } = null!;

    public PaddocksideDbContext ContextFor(Guid? tenantId) =>
        new(new DbContextOptionsBuilder<PaddocksideDbContext>().UseSqlServer(ConnectionString).Options, new FixedTenant(tenantId));

    public async Task InitializeAsync()
    {
        await using (var identity = new PaddocksideIdentityDbContext(new DbContextOptionsBuilder<PaddocksideIdentityDbContext>().UseSqlServer(ConnectionString).Options))
            await identity.Database.MigrateAsync();
        await using (var context = ContextFor(null))
            await context.Database.MigrateAsync();

        A = await SeedAsync("Tenant A");
        B = await SeedAsync("Tenant B");
    }

    public async Task DisposeAsync()
    {
        await using var context = ContextFor(null);
        await context.Database.EnsureDeletedAsync();
    }

    /// <summary>Another business with one of everything, for a test that destroys it.</summary>
    public Task<SeededTenant> SeedAnotherAsync(string name) => SeedAsync(name);

    /// <summary>One of everything, including a transfer (so derived interests exist) and a named-parties item.</summary>
    private async Task<SeededTenant> SeedAsync(string name)
    {
        var tenant = new Tenant(name);
        var bought = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.FromHours(10));

        var ann = new Party(tenant.Id, $"{name} Ann");
        var dee = new Party(tenant.Id, $"{name} Dee");
        var eve = new Party(tenant.Id, $"{name} Eve");
        var mailDomain = $"{tenant.Slug}.test";
        ann.AddEmail($"ann@{mailDomain}");
        dee.AddEmail($"dee@{mailDomain}");
        eve.AddEmail($"eve@{mailDomain}");
        var syndicate = new HoldingEntity(tenant.Id, $"{name} Syndicate", HoldingEntityType.ManagedSyndicate);
        var external = new HoldingEntity(tenant.Id, $"{name} External", HoldingEntityType.External);

        var horse = new Horse(tenant.Id, $"{name} Mare", HorseNameKind.Registered, bought);
        horse.AddName($"{name} Stable Name", HorseNameKind.StableName, bought);
        horse.OpenManagementPeriod(bought);
        horse.AddInterest(ann, syndicate, 500, bought);
        var deeInterest = horse.AddInterest(dee, syndicate, 500, bought);
        horse.TransferInterest(deeInterest.Id, bought.AddYears(2), [(eve, 500)]);

        var raceStart = new Event(horse, "RaceStart", $"{name} race", bought.AddMonths(6));
        raceStart.Open(bought.AddMonths(5));
        var update = StreamItem.Message(horse, raceStart, null, $"{name} update", StreamItemScope.Owners, bought.AddMonths(6), "Staff", prompt: MessagePrompt.Count("How many tickets?"));
        var personal = new StreamItem(horse, null, StreamItemKind.Message, StreamItemScope.NamedParties, StreamItemDirection.Outbound, bought.AddMonths(7), $"{name} personal", namedPartyIds: [ann.Id]);
        var note = new StreamItem(horse, raceStart, StreamItemKind.Note, StreamItemScope.Internal, StreamItemDirection.Internal, bought.AddMonths(6), $"{name} note");

        var deliveries = Delivery.ForOwners(tenant, horse, update, DeliveryChannel.Email, bought.AddMonths(6));
        var routing = deliveries.Select(dl =>
        {
            var address = RoutingAddress.ForRecipient(update, dl.PartyId, RoutingToken.New(), bought.AddMonths(6));
            dl.AssignRoutingAddress(address);
            return address;
        }).ToList();

        var inbound = new InboundMessage(tenant.Id, "Postmark", $"seed-{Guid.NewGuid()}", bought.AddMonths(6), "trainer@stable.test", "Trainer",
            $"{HorseSlug.From(horse.Name)}@{tenant.Slug}.in.paddockside.com.au", "", $"{name} trainer", "Going well.", null, "[]", $"{tenant.Id}/seed/postmark.json");
        inbound.Park("Seeded.", "Going well.", null, bought.AddMonths(6));

        await using var context = ContextFor(tenant.Id);
        var audit = new AuditEntry(tenant.Id, bought, AuditActorKind.System, null, "System", "tenant.seeded", $"{name} seeded for the isolation suite");
        var support = new SupportSession(tenant.Id, Guid.NewGuid(), "Paddockside support: seed", "Seeded request", SupportSession.DefaultDuration, bought);
        context.AddRange(tenant, ann, dee, eve, syndicate, external, horse, raceStart, update, personal, note, inbound, audit, support);
        context.AddRange(routing);
        context.Add(new ItemRead(update, ann.Id, bought.AddMonths(6)));
        context.Add(new NotificationPreference(ann, NotificationCategories.Media, DeliveryChannel.Email, true, bought));
        context.Add(new PromptAnswer(update, ann.Id, "2", AnswerSource.Portal, ann.DisplayName, bought.AddMonths(6)));
        var tickets = new TicketAllocation(raceStart, bought.AddMonths(6));
        tickets.Set(8, [(ann.Id, 2)], bought.AddMonths(6));
        context.Add(tickets);
        context.Add(new MatchCandidate(inbound, new MatchSuggestion(horse.Id, raceStart.Id, 60, ["Seeded"])));
        var photos = StreamItem.Media(horse, raceStart, "New photos", $"{name} photos", StreamItemScope.Owners, bought.AddMonths(6), "Staff");
        context.AddRange(photos, new MediaAsset(photos, "mare.jpg", "image/jpeg", 1234, bought.AddMonths(6)));
        context.AddRange(new MediaUpload(horse, Guid.NewGuid(), "gallop.mp4", "video/mp4", 1234, bought.AddMonths(6)), new SentUpdate(photos, Guid.NewGuid(), Guid.NewGuid(), 2, bought.AddMonths(6)));
        var prospects = new ClientList(tenant.Id, $"{name} prospects", bought);
        var before = prospects.Snapshot();
        prospects.Add([ann, eve], bought);
        context.AddRange(prospects, new ClientListVersion(prospects, before, "Added 2 clients", bought));
        var mailout = new Mailout(tenant.Id, $"{name} news", "Season news.", $"{name} prospects", "Staff", bought);
        var mailed = new MailoutRecipient(mailout, ann, RoutingToken.New(), bought);
        var thanks = new MailoutReply(mailed, inbound, "Thanks!");
        context.AddRange(mailout, mailed, thanks, new MailoutAnswer(mailed, thanks, "You're welcome.", "Staff", "Staff", bought));
        var offer = new MailoutAttachment(tenant.Id, $"{name} offer.pdf", 1234, bought);
        offer.AttachTo(mailout);
        context.AddRange(offer, new StaffSignature(tenant.Id, Guid.NewGuid(), $"Kate, {name}", bought));
        context.Add(new HorseContact(horse, dee, ContactRole.Trainer, bought));
        context.Add(new HorseStatusEntry(horse, HorseStatus.Spelling, $"{name} Farm", "Usual spell", "late December", null, "Staff", bought));
        var lunch = new SocialEvent(tenant.Id, $"{name} Christmas Lunch", SocialKind.Lunch, bought.AddMonths(6), null, "The Sydney Club", 60, null, bought);
        mailout.Invites(lunch);
        context.AddRange(lunch, new SocialAttendee(lunch, ann, bought, mailout.Id));
        context.AddRange(new SocialTakenOff(lunch, eve, bought), new ListUnsubscribe(prospects, eve.Id, ListLeaveReason.Unsubscribed, mailout.Id, bought));
        context.AddRange(new DigestRun(tenant.Id, DigestRun.Team, bought, bought.AddHours(-2), bought), new DigestPreference(tenant.Id, Guid.NewGuid(), DigestFrequency.Daily),
            new MessageSummary(tenant.Id, $"stream:{Guid.NewGuid()}", "Asks when the horse races next.", bought),
            new OperatorAlert(tenant.Id, OperatorAlertKind.Spike, $"Spike:seed-{name}", "A sudden spike in email", "Seeded", bought));
        context.AddRange(deliveries);
        await context.SaveChangesAsync();

        return new SeededTenant(tenant.Id, horse.Id, ann.Id, raceStart.Id, update.Id);
    }

    private sealed class FixedTenant(Guid? tenantId) : ITenantContext
    {
        public Guid? TenantId => tenantId;
    }
}

public sealed record SeededTenant(Guid TenantId, Guid HorseId, Guid PartyId, Guid EventId, Guid StreamItemId);

[CollectionDefinition(Name)]
public sealed class IsolationCollection : ICollectionFixture<IsolationDatabase>
{
    public const string Name = "Isolation database";
}
