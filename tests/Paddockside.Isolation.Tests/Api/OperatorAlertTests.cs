using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Api.Operators;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The operator warnings (David, 4 Dec 2026): the hourly check finds a business past its allowance and its sender address
/// refused, emails Paddockside once, never raises the same warning twice, lets an operator dismiss one, and clears a
/// condition when it stops.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record AlertSeen(Guid Id, Guid TenantId, string Kind, string Title, string Detail, bool NeedsAttention, string? Cleared, string? Dismissed, bool Emailed);

    private sealed record AlertsSeen(List<AlertSeen> Alerts, bool EmailsGo);

    [Fact]
    public async Task The_hourly_check_warns_Paddockside_once_and_clears_what_stops()
    {
        var seed = await SeedAsync();
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var tenant = context.Tenants.Single();
            tenant.SetPlan(PlanSize.Small, BillingCycle.Monthly, 1, null, null); // a quote of one email a month
            tenant.SetSender($"office@{tenant.Slug}.test", null);
            tenant.RefuseSender("The domain isn't verified.");
            await context.SaveChangesAsync();
        }

        using var coordinator = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(20).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await coordinator.PostApiAsync("/api/social", new { title = "Stable morning", kind = "StableVisit", date = day })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        await coordinator.PostApiAsync($"/api/social/{id}/invite", new { subject = "Stable morning", body = "Come along.",
            listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId, seed.BobId } });
        await DispatchAsync();

        // With somewhere to send them, the new warnings are emailed to Paddockside.
        using (var configured = Api.WithWebHostBuilder(b => b.UseSetting("Ops:AlertTo", "ops@paddockside.test")))
        using (var scope = configured.Services.CreateScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<OperatorAlerts>().CheckAsync(CancellationToken.None) >= 2);
        }

        var warning = Api.Emails.Sent.Last(e => e.Email.ToAddress == "ops@paddockside.test").Email;
        Assert.Contains(seed.TenantName, warning.TextBody);
        Assert.Contains("Past this month's email allowance", warning.TextBody);

        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            List<AlertSeen> Mine(AlertsSeen page) => page.Alerts.Where(a => a.TenantId == seed.TenantId).ToList();
            var first = Mine((await ops.GetFromJsonAsync<AlertsSeen>("/api/ops/alerts"))!);
            Assert.Equal(["Over", "SenderRefused"], first.Where(a => a.NeedsAttention).Select(a => a.Kind).Order());
            Assert.All(first, a => Assert.True(a.Emailed));
            Assert.Contains("4 emails", first.Single(a => a.Kind == "Over").Detail);

            // Checked again: nothing raised twice.
            await ops.PostApiAsync("/api/ops/alerts/check", new { });
            Assert.Equal(first.Count, Mine((await ops.GetFromJsonAsync<AlertsSeen>("/api/ops/alerts"))!).Count);

            // Dismissed, the sender warning stops needing attention; the allowance back to normal, the other clears itself.
            var sender = first.Single(a => a.Kind == "SenderRefused");
            Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"/api/ops/alerts/{seed.TenantId}/{sender.Id}/dismiss", new { })).StatusCode);
            await ops.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/plan", new { plan = "Small", billing = "Monthly" });
            await ops.PostApiAsync("/api/ops/alerts/check", new { });
            var after = Mine((await ops.GetFromJsonAsync<AlertsSeen>("/api/ops/alerts"))!);
            Assert.DoesNotContain(after, a => a.NeedsAttention);
            Assert.NotNull(after.Single(a => a.Kind == "Over").Cleared);
            Assert.NotNull(after.Single(a => a.Kind == "SenderRefused").Dismissed);
        }

        // Staff never see them.
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/ops/alerts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostApiAsync("/api/ops/alerts/check", new { })).StatusCode);
    }
}
