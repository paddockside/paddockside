using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Paddockside.Api.Operators;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Inbound;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// A business leaving (David, 31 Dec 2026): closed at once, brought back within 14 days as it was, and after that erased from
/// every table and file, with every other business, and anyone who belongs to one, left exactly alone.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record LeavingSeen(List<ClosedSeen> Closed, List<ErasedSeen> Erased);

    private sealed record ClosedSeen(Guid Id, string Name, string ClosedBy, bool CanUndo);

    private sealed record ErasedSeen(string Name, string ClosedBy, string? ErasedOn);

    private async Task<T> IdentityAsync<T>(Func<PaddocksideIdentityDbContext, Task<T>> read)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>());
    }

    private Task<int> EraseDueAsync() => EraseService.RunAsync(Api.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, CancellationToken.None);

    /// <summary>Signs in afresh, without waiting out the minute between links.</summary>
    private async Task<HttpClient> SignInAgainAsync(string address)
    {
        await IdentityAsync(i => i.SignInTokens.Where(t => t.Email == address).ExecuteDeleteAsync());
        return await SignInAsync(address);
    }

    /// <summary>As if its 14 days were over.</summary>
    private async Task WaitOutAsync(Guid tenantId)
    {
        await using var context = db.ContextFor(tenantId);
        Assert.Equal(1, await context.Tenants.ExecuteUpdateAsync(s => s.SetProperty(t => t.EraseAfter, DateTimeOffset.UtcNow.AddMinutes(-1))));
    }

    /// <summary>How many rows a business has in every table that says whose its rows are, read from the database itself, both schemas.</summary>
    private async Task<Dictionary<string, int>> RowsAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new SqlCommand("SELECT s.name + '].[' + t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.columns c ON c.object_id = t.object_id WHERE c.name = 'TenantId'", connection))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        var rows = new Dictionary<string, int>();
        foreach (var table in tables)
        {
            await using var count = new SqlCommand($"SELECT COUNT(*) FROM [{table}] WHERE [TenantId] = @t", connection);
            count.Parameters.AddWithValue("t", tenantId);
            rows[table] = (int)(await count.ExecuteScalarAsync())!;
        }

        return rows;
    }

    [Fact]
    public async Task Erasing_empties_every_table_and_folder_of_one_business_and_touches_no_other()
    {
        var going = await db.SeedAnotherAsync($"Going {Guid.NewGuid():N}"[..20]);
        var before = await RowsAsync(going.TenantId);
        Assert.True(before.Count > 40);
        // A new table has to be in the seed, or this test proves nothing about it.
        Assert.Empty(before.Where(t => t.Key.StartsWith("dbo", StringComparison.Ordinal) && t.Value == 0).Select(t => t.Key));
        var (a, b) = (await RowsAsync(db.A.TenantId), await RowsAsync(db.B.TenantId));

        var (media, inbound) = (Api.Services.GetRequiredService<IMediaStore>(), Api.Services.GetRequiredService<IInboundStore>());
        foreach (var id in new[] { going.TenantId, db.A.TenantId })
        {
            await media.SaveAsync($"{id}/{Guid.NewGuid()}/mare.jpg", new MemoryStream([1, 2, 3]), "image/jpeg", default);
            await media.SaveAsync($"{id}/brand/logo.png", new MemoryStream([1]), "image/png", default);
            await inbound.SaveAsync($"{id}/2026/12/x/postmark.json", new byte[] { 1 }, "application/json", default);
        }

        await using (var scope = Api.Services.CreateAsyncScope())
        {
            var eraser = scope.ServiceProvider.GetRequiredService<BusinessEraser>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => eraser.EraseAsync(going.TenantId, default)); // open
            Assert.Null(await scope.ServiceProvider.GetRequiredService<BusinessClosing>().CloseAsync(going.TenantId, (null, "Test"), "op@paddockside.test", default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => eraser.EraseAsync(going.TenantId, default)); // still in its 14 days
        }

        await EraseDueAsync();
        Assert.NotNull(await media.OpenReadAsync($"{going.TenantId}/brand/logo.png", default) is { } still ? Closed(still) : null);
        Assert.Equal(before.Values.Sum() + 1, (await RowsAsync(going.TenantId)).Values.Sum()); // only the audit line for closing it

        await WaitOutAsync(going.TenantId);
        Assert.True(await EraseDueAsync() >= 1);

        Assert.Equal(["identity].[ErasedBusinesses"], (await RowsAsync(going.TenantId)).Where(t => t.Value > 0).Select(t => t.Key));
        await using (var context = db.ContextFor(going.TenantId)) Assert.False(await context.Tenants.AnyAsync());
        Assert.Null(await media.OpenReadAsync($"{going.TenantId}/brand/logo.png", default));
        Assert.Null(await inbound.ReadAsync($"{going.TenantId}/2026/12/x/postmark.json", default));

        Assert.Equal(a, await RowsAsync(db.A.TenantId));
        Assert.Equal(b, await RowsAsync(db.B.TenantId));
        Assert.NotNull(await inbound.ReadAsync($"{db.A.TenantId}/2026/12/x/postmark.json", default));
        Assert.NotNull(await media.OpenReadAsync($"{db.A.TenantId}/brand/logo.png", default) is { } kept ? Closed(kept) : null);
        await media.DeleteBusinessAsync(db.A.TenantId, default); // the test's own files
        await inbound.DeleteBusinessAsync(db.A.TenantId, default);
        await Assert.ThrowsAsync<ArgumentException>(() => media.DeleteBusinessAsync(Guid.Empty, default));

        static Stream Closed(Stream s) { s.Dispose(); return s; }
    }

    [Fact]
    public async Task Closing_shuts_everyone_out_at_once_and_undo_brings_it_back_as_it_was()
    {
        var (seed, other) = (await SeedAsync(), await SeedAsync());
        var (ops, opsEmail) = await Api.SignedInOperatorAsync();
        using var _ops = ops;
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var elsewhere = await Api.SignedInAsync(other.TenantId, MemberRole.TenantAdmin);
        var (staffEmail, staffPassword) = await Api.CreatePersonAsync(seed.TenantId, MemberRole.Manager);
        var (suspendedEmail, _) = await Api.CreatePersonAsync(seed.TenantId, MemberRole.Viewer);
        await IdentityAsync(i => i.Memberships.Where(m => i.Users.Any(p => p.Id == m.PersonId && p.Email == suspendedEmail)).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MembershipStatus.Suspended)));
        using var owner = await SignInAsync(seed.AnnEmail);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/api/my/horses")).StatusCode);
        var (closePath, name) = ($"/api/ops/tenants/{seed.TenantId}/close", seed.TenantName);

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostApiAsync(closePath, new { name })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/ops/leaving")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostApiAsync(closePath, new { name = other.TenantName })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ops.PostApiAsync($"/api/ops/tenants/{Guid.NewGuid()}/close", new { name })).StatusCode);

        // Something queued to go, a card link already emailed, and an invitation still open.
        Assert.Equal(HttpStatusCode.Created, (await admin.PostApiAsync($"/api/events/{seed.EventId}/items",
            new { audience = "Owners", scope = "Owners", step = (string?)null, channel = "Email", namedParties = Array.Empty<Guid>(), body = "Sent before closing." })).StatusCode);
        var card = (await (await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/card", new { plan = "Small", billing = "Monthly", email = "pay@owners.test" })).Content.ReadFromJsonAsync<CardSent>())!;
        var invited = $"new-{Guid.NewGuid():N}@owners.test";
        (await admin.PostApiAsync("/api/members/invitations", new { email = invited, role = "Viewer", name = "New Person" })).EnsureSuccessStatusCode();
        var join = Api.Emails.Sent.Last(e => e.Email.ToAddress == invited).Email.TextBody.Split("/join#")[1].Split()[0].TrimEnd('.', ')');

        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync(closePath, new { name = $" {name.ToLowerInvariant()} " })).StatusCode);

        foreach (var (who, path) in new[] { (admin, "/api/auth/me"), (admin, "/api/horses"), (owner, "/api/my/session"), (owner, "/api/my/horses") })
            Assert.Contains((await who.GetAsync(path)).StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.Equal(HttpStatusCode.OK, (await elsewhere.GetAsync("/api/horses")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ops.GetAsync("/api/ops/tenants")).StatusCode);
        Assert.DoesNotContain(seed.TenantId.ToString(), await ops.GetStringAsync("/api/ops/tenants"));

        // No way back in: a fresh sign-in, an owner's link, an invitation.
        using var stranger = Api.Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.PostApiAsync("/api/auth/password", new { email = staffEmail, password = staffPassword })).StatusCode);
        await using (var scope = Api.Services.CreateAsyncScope())
        {
            var link = await scope.ServiceProvider.GetRequiredService<Infrastructure.ClientAccess.ClientSignIn>().IssueDeepLinkAsync(seed.TenantId, seed.BobId, "bob@owners.test", seed.MessageId, seed.EventId, default);
            Assert.False((await stranger.PostApiAsync("/api/client-auth/link", new { token = link!.Split('#')[1] })).IsSuccessStatusCode);
        }

        Assert.Equal(HttpStatusCode.Gone, (await stranger.PostApiAsync("/api/join/inspect", new { token = join })).StatusCode);
        using var visitor = Api.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.Equal("/card?state=used", (await visitor.GetAsync(new Uri(card.Link!).PathAndQuery)).Headers.Location!.ToString());

        // Nothing goes out, and nothing can be started on it.
        await DispatchAsync();
        Assert.DoesNotContain(Api.Emails.Sent, e => e.Email.TextBody.Contains("Sent before closing.") && e.Email.ToAddress == seed.AnnEmail);
        Assert.Equal(HttpStatusCode.NotFound, (await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/card", new { plan = "Small", billing = "Monthly", email = "pay@owners.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/support", new { reason = "Looking", hours = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostApiAsync(closePath, new { name })).StatusCode);

        // A checkout they'd left open finishes: cancelled, never charged.
        var late = $"sub_{Guid.NewGuid():N}";
        await NoticeAsync(Completed(seed.TenantId, late));
        Assert.Contains(late, Api.Stripe.Cancelled);
        Assert.False((await TenantAsync(seed.TenantId)).HasLiveSubscription);

        var row = Assert.Single((await ops.GetFromJsonAsync<LeavingSeen>("/api/ops/leaving"))!.Closed, c => c.Id == seed.TenantId);
        Assert.Equal((name, opsEmail, true), (row.Name, row.ClosedBy, row.CanUndo));

        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/reopen", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await stranger.PostApiAsync("/api/auth/password", new { email = staffEmail, password = staffPassword })).StatusCode);
        using (var back = await SignInAgainAsync(seed.AnnEmail)) Assert.Equal(HttpStatusCode.OK, (await back.GetAsync("/api/my/horses")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/api/my/horses")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await stranger.PostApiAsync("/api/join/inspect", new { token = join })).StatusCode);
        var statuses = await IdentityAsync(i => i.Memberships.Where(m => m.TenantId == seed.TenantId).Join(i.Users, m => m.PersonId, p => p.Id, (m, p) => new { p.Email, m.Status }).ToListAsync());
        Assert.Equal([suspendedEmail], statuses.Where(s => s.Status != MembershipStatus.Active).Select(s => s.Email));
        await DispatchAsync();
        Assert.Contains(Api.Emails.Sent, e => e.Email.TextBody.Contains("Sent before closing.") && e.Email.ToAddress == seed.AnnEmail);
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/reopen", new { })).StatusCode);

        // Paying by card: Stripe first.
        await using (var context = db.ContextFor(seed.TenantId))
        {
            (await context.Tenants.SingleAsync()).CardAdded("cs_live", $"cus_{Guid.NewGuid():N}", "sub_live", SubscriptionStatus.Active, null, DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        var refused = await ops.PostApiAsync(closePath, new { name });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Stripe", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Erasing_removes_only_the_people_nobody_else_needs()
    {
        var shared = $"shared-{Guid.NewGuid():N}@owners.test";
        var (seed, other) = (await SeedAsync(), await SeedAsync(annsEmail: shared));
        await using (var context = db.ContextFor(seed.TenantId)) // the same person owns in both
        {
            (await context.Parties.SingleAsync(p => p.Id == seed.BobId)).AddEmail(shared);
            await context.SaveChangesAsync();
        }

        using var both = await SignInAsync(shared);
        using (var ann = await SignInAsync(seed.AnnEmail)) Assert.Equal(HttpStatusCode.OK, (await ann.GetAsync("/api/my/session")).StatusCode);
        var (staff, _) = await Api.CreatePersonAsync(seed.TenantId, MemberRole.TenantAdmin);
        var (ops, opsEmail) = await Api.SignedInOperatorAsync();
        using var _ops = ops;
        await IdentityAsync(async i =>
        {
            i.Memberships.Add(new Membership { PersonId = await i.Users.Where(p => p.Email == opsEmail).Select(p => p.Id).SingleAsync(), TenantId = seed.TenantId, Role = MemberRole.TenantAdmin });
            var lead = new SalesLead(LeadSource.Added, "Kate", "Going", staff, null, null, null, DateTimeOffset.UtcNow);
            lead.SetUp(seed.TenantId, DateTimeOffset.UtcNow);
            i.SalesLeads.AddRange(lead, new SalesLead(LeadSource.Added, "Someone else", "Staying", "else@owners.test", null, null, null, DateTimeOffset.UtcNow));
            return await i.SaveChangesAsync();
        });
        Task<List<string?>> PeopleAsync() => IdentityAsync(i => i.Users.Where(p => p.Email == shared || p.Email == seed.AnnEmail || p.Email == staff || p.Email == opsEmail).Select(p => p.Email).ToListAsync());
        Assert.Equal(4, (await PeopleAsync()).Count);
        Assert.True(await IdentityAsync(i => i.SignInAttempts.AnyAsync(a => a.Email == seed.AnnEmail)));

        (await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/close", new { name = seed.TenantName })).EnsureSuccessStatusCode();
        await WaitOutAsync(seed.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/reopen", new { })).StatusCode); // too late

        // Stopped half way last night: its tables are empty but its people are still there. It carries on.
        await IdentityAsync(async i =>
        {
            i.ErasedBusinesses.Add(new ErasedBusiness { TenantId = seed.TenantId, Name = seed.TenantName, Slug = (await TenantAsync(seed.TenantId)).Slug, ClosedAt = DateTimeOffset.UtcNow.AddDays(-14), ClosedBy = opsEmail });
            return await i.SaveChangesAsync();
        });
        var slug = (await TenantAsync(seed.TenantId)).Slug;
        await EraseDueAsync();

        Assert.Equal(new[] { opsEmail, shared }.Order(), (await PeopleAsync()).Order());
        Assert.False(await IdentityAsync(i => i.SignInAttempts.AnyAsync(a => a.Email == seed.AnnEmail)));
        Assert.False(await IdentityAsync(i => i.SalesLeads.AnyAsync(l => l.TenantId == seed.TenantId)));
        Assert.True(await IdentityAsync(i => i.SalesLeads.AnyAsync(l => l.Email == "else@owners.test")));
        Assert.Equal(HttpStatusCode.OK, (await ops.GetAsync("/api/ops/tenants")).StatusCode);
        using (var stays = await SignInAgainAsync(shared)) Assert.Equal(other.TenantName, (await stays.GetFromJsonAsync<Session>("/api/my/session"))!.TenantName);

        var gone = (await ops.GetFromJsonAsync<LeavingSeen>("/api/ops/leaving"))!;
        Assert.DoesNotContain(gone.Closed, c => c.Id == seed.TenantId);
        var line = Assert.Single(gone.Erased, e => e.Name == seed.TenantName);
        Assert.Equal(opsEmail, line.ClosedBy);
        Assert.NotNull(line.ErasedOn);

        // Its short name is never handed on, and mail to it is turned away.
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostApiAsync("/api/ops/tenants", new { name = "Newcomer", slug, adminEmail = "x@owners.test" })).StatusCode);
        Assert.Equal(0, await EraseDueAsync());
    }

    [Fact]
    public async Task Mail_to_a_closed_business_is_kept_until_its_two_weeks_are_over()
    {
        var seed = await SeedAsync();
        var slug = (await TenantAsync(seed.TenantId)).Slug;
        async Task<InboundReceipt> ArriveAsync()
        {
            await using var scope = Api.Services.CreateAsyncScope();
            var to = $"belesprit@{slug}.in.paddockside.com.au";
            return await scope.ServiceProvider.GetRequiredService<InboundReceiver>().ReceiveAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                MessageID = Guid.NewGuid().ToString(), From = "vet@clinic.test", FromFull = new { Email = "vet@clinic.test", Name = "Vet" }, To = to, ToFull = new[] { new { Email = to, Name = "" } },
                OriginalRecipient = to, Subject = "Scan", TextBody = "All good.", Headers = Array.Empty<object>(), Attachments = Array.Empty<object>(),
            })), default);
        }

        await using (var scope = Api.Services.CreateAsyncScope())
            Assert.Null(await scope.ServiceProvider.GetRequiredService<BusinessClosing>().CloseAsync(seed.TenantId, (null, "Test"), "op@paddockside.test", default));
        Assert.NotNull((await ArriveAsync()).InboundMessageId);
        await WaitOutAsync(seed.TenantId);
        Assert.Null((await ArriveAsync()).InboundMessageId);
        await EraseDueAsync();
    }
}
