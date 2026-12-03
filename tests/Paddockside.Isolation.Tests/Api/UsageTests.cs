using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Plan and usage (David, 4 Dec 2026): admins and managers see this month's emails against the plan's allowance and what
/// they were; retired horses don't count; Paddockside sets the plan and any quote; an admin is warned past 80%.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record UsageLineSeen(string Kind, string Label, int Count);

    private sealed record UsageSeen(string PlanName, string Billing, bool Quoted, int CountedHorses, int Allowance, int Used, int Percent,
        List<UsageLineSeen> ByKind, List<int> Days, int Today, int Texts, bool CanAskForMore);

    private sealed record NoticeSeen(int Percent, int Used, int Allowance);

    private sealed record PlanSeen(string Plan, string PlanName, string Billing, int? CustomEmailAllowance, decimal? CustomMonthlyPrice, decimal MonthlyPrice, string? Note);

    private sealed record OpsRowSeen(Guid Id, PlanSeen Plan, int CountedHorses, int EmailsThisMonth, int Allowance);

    [Fact]
    public async Task Admins_see_the_months_emails_against_the_plan_and_Paddockside_sets_the_plan()
    {
        var seed = await SeedAsync();

        // A second horse, retired: it doesn't count toward the plan.
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var old = new Paddockside.Domain.Horse(seed.TenantId, "Old Timer", HorseNameKind.Registered, DateTimeOffset.UtcNow.AddYears(-5));
            old.OpenManagementPeriod(DateTimeOffset.UtcNow.AddYears(-5));
            context.AddRange(old, new HorseStatusEntry(old, HorseStatus.Retired, null, null, null, null, "Kate", DateTimeOffset.UtcNow.AddDays(-3)));
            await context.SaveChangesAsync();
        }

        using var coordinator = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        Assert.Equal(HttpStatusCode.Forbidden, (await coordinator.GetAsync("/api/account/usage")).StatusCode);

        // Two social invitations go out this month.
        var day = DateTime.Today.AddDays(20).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var id = (await (await coordinator.PostApiAsync("/api/social", new { title = "Stable morning", kind = "StableVisit", date = day })).Content.ReadFromJsonAsync<SocialMade>())!.Id;
        await coordinator.PostApiAsync($"/api/social/{id}/invite", new { subject = "Stable morning", body = "Come and see the yearlings.",
            listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId, seed.BobId } });
        await DispatchAsync();

        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        var usage = (await admin.GetFromJsonAsync<UsageSeen>("/api/account/usage"))!;
        // The two invitations, and the two portal invitations Ann and Bob were sent as owners: four emails.
        Assert.Equal(("Up to 15 horses", "Monthly", false, 1, 5_000, 4, 0), (usage.PlanName, usage.Billing, usage.Quoted, usage.CountedHorses, usage.Allowance, usage.Used, usage.Percent));
        Assert.Equal((2, 2), (usage.ByKind.Single(k => k.Kind == "Social").Count, usage.ByKind.Single(k => k.Kind == "Invitations").Count));
        Assert.Equal(4, usage.Days.Sum());
        Assert.Equal(0, usage.Texts);
        Assert.False(usage.CanAskForMore); // nowhere to send a request in tests (no Ops:AlertTo)
        Assert.Equal(HttpStatusCode.NoContent, (await admin.GetAsync("/api/account/usage/notice")).StatusCode); // under 80%
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await admin.PostApiAsync("/api/account/usage/more", new { message = "More please" })).StatusCode);

        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);
        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/api/account/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostApiAsync("/api/account/usage/more", new { message = "More please" })).StatusCode);

        // Only Paddockside sets the plan; a quote of 4 emails puts them at 100%, and the admin is warned.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/plan", new { plan = "Large", billing = "Monthly" })).StatusCode);
        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await ops.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/plan", new { plan = "Huge", billing = "Monthly" })).StatusCode);
            var set = await ops.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/plan", new { plan = "Medium", billing = "Yearly", customEmailAllowance = 4, note = "Test quote" });
            var plan = (await set.Content.ReadFromJsonAsync<PlanSeen>())!;
            Assert.Equal(("Medium", "Yearly", 4, 74.17m, "Test quote"), (plan.Plan, plan.Billing, plan.CustomEmailAllowance, plan.MonthlyPrice, plan.Note));

            var row = (await ops.GetFromJsonAsync<List<OpsRowSeen>>("/api/ops/tenants"))!.Single(t => t.Id == seed.TenantId);
            Assert.Equal((1, 4, 4, "16 to 50 horses"), (row.CountedHorses, row.EmailsThisMonth, row.Allowance, row.Plan.PlanName));
        }

        var quoted = (await admin.GetFromJsonAsync<UsageSeen>("/api/account/usage"))!;
        Assert.Equal((true, 4, 100), (quoted.Quoted, quoted.Allowance, quoted.Percent));
        Assert.Equal((100, 4, 4), await admin.GetFromJsonAsync<NoticeSeen>("/api/account/usage/notice") is { } n ? (n.Percent, n.Used, n.Allowance) : default);
        Assert.Equal(HttpStatusCode.NoContent, (await manager.GetAsync("/api/account/usage/notice")).StatusCode); // admins only
    }
}
