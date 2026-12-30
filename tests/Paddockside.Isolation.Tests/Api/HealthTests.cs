using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Health and status, part 1 (David, 7 Dec 2026): every sign-in attempt is logged for the operator; someone locked out and
/// one address guessing across accounts raise a Paddockside warning once; an operator can unlock someone and sign them out
/// everywhere; who's online and last active is counted. Staff never see any of it.
/// </summary>
[Collection(IsolationCollection.Name)]
public sealed class HealthTests(IsolationDatabase db, ApiFactoryFixture api) : IClassFixture<ApiFactoryFixture>
{
    private ApiFactory Api => api.For(db);

    private sealed record Status(string Name, string Level, string Reason);

    private sealed record Online(int Total, int Staff, int Owners, int Operators);

    private sealed record Business(Guid Id, string Name, string Status, int Staff, int Owners, int OnlineNow, string? LastActive);

    private sealed record People(Online Online, int ActiveToday, List<Business> Businesses);

    private sealed record Attempt(string Who, string Kind, string Outcome, bool Succeeded, string? IpAddress);

    private sealed record Locked(Guid PersonId, string Email);

    private sealed record Address(string IpAddress, int Failures, int Accounts);

    private sealed record Security(int Failed24h, List<Locked> LockedNow, List<Address> FailingAddresses, List<Attempt> Recent);

    private sealed record Page(List<Status> Status, People People, Security Security);

    private sealed record Alert(Guid Id, Guid TenantId, string Business, string Kind, string Detail, bool NeedsAttention);

    private sealed record AlertList(List<Alert> Alerts);

    private sealed record NextStep(string Next);

    [Fact]
    public async Task Sign_in_attempts_are_logged_for_operators_only()
    {
        var (email, _) = await Api.CreatePersonAsync(db.A.TenantId, MemberRole.Coordinator);
        var stranger = $"nobody-{Guid.NewGuid():N}@tenant.test";
        using (var browser = Api.Browser())
        {
            await browser.PostApiAsync("/api/auth/password", new { email, password = "not the password at all" });
            await browser.PostApiAsync("/api/auth/password", new { email = stranger, password = "not the password at all" });
        }

        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            var page = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!;
            Assert.Contains(page.Security.Recent, a => a.Who == email && a.Outcome == "Wrong password" && a.Kind == "staff" && !a.Succeeded);
            Assert.Contains(page.Security.Recent, a => a.Who == stranger && a.Outcome == "No such account" && a.Kind == "no account");
            Assert.Contains(page.Security.Recent, a => a.Kind == "operator" && a.Succeeded); // the operator's own sign-in
            Assert.Equal(["People", "Security", "Postmark", "Twilio", "Stripe", "Azure", "Software", "Support", "Sales"], page.Status.Select(s => s.Name));
        }

        using var admin = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/ops/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostApiAsync($"/api/ops/health/people/{Guid.NewGuid()}/unlock", new { })).StatusCode);
    }

    [Fact]
    public async Task A_lockout_warns_Paddockside_once_and_an_operator_can_unlock_them()
    {
        var (email, password) = await Api.CreatePersonAsync(db.A.TenantId, MemberRole.Coordinator);
        using (var browser = Api.Browser())
        {
            for (var attempt = 0; attempt < 5; attempt++)
                await browser.PostApiAsync("/api/auth/password", new { email, password = $"wrong guess number {attempt}" });
            Assert.Equal(HttpStatusCode.Locked, (await browser.PostApiAsync("/api/auth/password", new { email, password })).StatusCode);
        }

        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            var locked = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!.Security.LockedNow.Single(l => l.Email == email);

            await ops.PostApiAsync("/api/ops/alerts/check", new { });
            await ops.PostApiAsync("/api/ops/alerts/check", new { });
            var warnings = (await ops.GetFromJsonAsync<AlertList>("/api/ops/alerts"))!.Alerts.Where(a => a.Kind == "LockedOut" && a.Detail.Contains(email)).ToList();
            var warning = Assert.Single(warnings); // checked twice, raised once
            Assert.Equal(Guid.Empty, warning.TenantId);
            Assert.Equal("Paddockside", warning.Business);
            Assert.True(warning.NeedsAttention);

            Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"/api/ops/alerts/{Guid.Empty}/{warning.Id}/dismiss", new { })).StatusCode);
            Assert.False((await ops.GetFromJsonAsync<AlertList>("/api/ops/alerts"))!.Alerts.Single(a => a.Id == warning.Id).NeedsAttention);

            Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"/api/ops/health/people/{locked.PersonId}/unlock", new { })).StatusCode);
        }

        using var again = Api.Browser();
        var step = await again.PostApiAsync("/api/auth/password", new { email, password });
        Assert.Equal(HttpStatusCode.OK, step.StatusCode);
        Assert.Equal("enrol", (await step.Content.ReadFromJsonAsync<NextStep>())!.Next);
    }

    [Fact]
    public async Task One_address_failing_across_many_accounts_is_a_warning()
    {
        var address = $"203.0.113.{Random.Shared.Next(1, 250)}";
        using (var browser = Api.Browser())
        {
            browser.DefaultRequestHeaders.Add("X-Forwarded-For", address);
            for (var i = 0; i < 5; i++)
                await browser.PostApiAsync("/api/auth/password", new { email = $"guess-{i}-{Guid.NewGuid():N}@tenant.test", password = "summer2026summer" });
        }

        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            var failing = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!.Security.FailingAddresses.Single(a => a.IpAddress == address);
            Assert.Equal(5, failing.Accounts);

            await ops.PostApiAsync("/api/ops/alerts/check", new { });
            var alerts = (await ops.GetFromJsonAsync<AlertList>("/api/ops/alerts"))!.Alerts;
            Assert.Contains(alerts, a => a.Kind == "PasswordSpray" && a.Detail.Contains(address) && a.NeedsAttention);
            var security = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!.Status.Single(s => s.Name == "Security");
            Assert.Equal("red", security.Level);
        }
    }

    [Fact]
    public async Task Whos_online_and_last_active_are_counted_and_sign_out_everywhere_ends_their_session()
    {
        var (email, password) = await Api.CreatePersonAsync(db.A.TenantId, MemberRole.Coordinator);
        using var staff = await Api.SignedInWithAsync(email, password);
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync("/api/horses")).StatusCode);

        await using (var scope = Api.Services.CreateAsyncScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>();
            Assert.NotNull((await identity.Users.SingleAsync(p => p.Email == email)).LastActiveAt);
        }

        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            var page = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!;
            Assert.True(page.People.Online.Staff >= 1);
            Assert.True(page.People.Online.Operators >= 1);
            Assert.True(page.People.ActiveToday >= 2);
            var business = page.People.Businesses.Single(b => b.Id == db.A.TenantId);
            Assert.True(business.OnlineNow >= 1);
            Assert.True(business.Staff >= 1);
            Assert.NotNull(business.LastActive);

            Guid personId;
            await using (var scope = Api.Services.CreateAsyncScope())
                personId = (await scope.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>().Users.SingleAsync(p => p.Email == email)).Id;
            Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"/api/ops/health/people/{personId}/sign-out-everywhere", new { })).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await staff.GetAsync("/api/horses")).StatusCode);
    }
}
