using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Api.Billing;
using Paddockside.Api.Health;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Health and status, part 2 (David, 7 Dec 2026): Postmark, Twilio and Stripe on the Health page, read on a schedule. Postmark's
/// spend is worked out from the plan David set (Basic: 10,000 emails for US$15, then US$1.80 per 1,000), and the numbers can be
/// changed on the page; past the plan, a suppressed warning address and a Twilio balance running out are warnings that clear
/// themselves; a suppressed address can be reactivated (not a spam complaint). Staff never see any of it.
/// </summary>
[Collection(IsolationCollection.Name)]
public sealed class ServiceHealthTests(IsolationDatabase db, ApiFactoryFixture api) : IClassFixture<ApiFactoryFixture>
{
    private ApiFactory Api => api.For(db);

    private const string AlertTo = "ops-warnings@paddockside.test";

    private sealed record Figure(string Label, string Value, string? Note);

    private sealed record Row(List<string> Cells, string? Url);

    private sealed record Suppressed(string Email, string Reason, string StreamId, bool CanReactivate, bool IsAlertAddress);

    private sealed record Panel(string Name, string Level, string Reason, List<Figure> Figures, List<string> Notes, List<Row> Table, List<Suppressed> Suppressed);

    private sealed record Status(string Name, string Level, string Reason);

    private sealed record Settings(int PostmarkPlanEmails, decimal PostmarkPlanUsd, decimal PostmarkOverPer1000Usd, int TwilioWarnDays, decimal AzureBudgetAud);

    private sealed record Page(List<Status> Status, List<Panel> Services, Settings Settings);

    private sealed record Alert(Guid Id, Guid TenantId, string Kind, string Detail, bool NeedsAttention);

    private sealed record AlertList(List<Alert> Alerts);

    [Fact]
    public async Task Postmark_past_its_plan_with_the_warning_address_suppressed_is_red_warned_once_and_fixable()
    {
        Api.Postmark.Reading = new PostmarkReading(
            [new PostmarkStream("outbound", 10_400, 30, 0), new PostmarkStream("broadcast", 100, 2, 0)],
            [(DateOnly.FromDateTime(DateTime.Today), 400)],
            [new PostmarkSuppression(AlertTo, "HardBounce", "outbound", DateTimeOffset.UtcNow.AddDays(-3)),
                new PostmarkSuppression("angry@owner.test", "SpamComplaint", "broadcast", DateTimeOffset.UtcNow.AddDays(-1))]);

        // The scheduled read, with somewhere to send warnings.
        using (var configured = Api.WithWebHostBuilder(b => b.UseSetting("Ops:AlertTo", AlertTo)))
        using (var scope = configured.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ServiceCollector>().CollectAsync(CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ServiceCollector>().CollectAsync(CancellationToken.None);
        }

        var warning = Assert.Single(Api.Emails.Sent, e => e.Email.ToAddress == AlertTo).Email; // read twice, emailed once
        Assert.Contains("Postmark past its plan", warning.TextBody);
        Assert.Contains("10,500 emails sent this month", warning.TextBody);
        Assert.Contains("US$15.90 so far", warning.TextBody); // 500 over at US$1.80 per 1,000
        Assert.Contains("Warning emails aren't arriving", warning.TextBody);

        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            // The warnings first: this test host has no warning address, so its own reads won't find the suppressed one.
            var alerts = (await ops.GetFromJsonAsync<AlertList>("/api/ops/alerts"))!.Alerts;
            Assert.Contains(alerts, a => a.Kind == "PostmarkPlan" && a.TenantId == Guid.Empty && a.NeedsAttention);
            Assert.Contains(alerts, a => a.Kind == "PostmarkAlertAddress" && a.Detail.Contains(AlertTo) && a.NeedsAttention);

            Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync("/api/ops/health/refresh", new { })).StatusCode); // the page shows the last reading
            var page = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!;
            var postmark = page.Services.Single(s => s.Name == "Postmark");
            Assert.Equal("red", postmark.Level);
            Assert.StartsWith("Past the Postmark plan: 10,500 of 10,000 emails", postmark.Reason);
            Assert.Equal("red", page.Status.Single(s => s.Name == "Postmark").Level);
            Assert.Contains(postmark.Figures, f => f.Label == "Bounces" && f.Value == "0.3%");
            Assert.False(postmark.Suppressed.Single(s => s.Email == "angry@owner.test").CanReactivate);
            Assert.Equal(new Settings(10_000, 15m, 1.80m, 14, 80m), page.Settings);

            // Reactivate the warning address; a spam complaint can't be.
            Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync("/api/ops/health/postmark/reactivate", new { email = AlertTo, stream = "outbound" })).StatusCode);
            Assert.Contains(Api.Postmark.Reactivated, r => r.Email == AlertTo);
            Assert.Equal(HttpStatusCode.Conflict, (await ops.PostApiAsync("/api/ops/health/postmark/reactivate", new { email = "angry@owner.test", stream = "broadcast" })).StatusCode);

            // A bigger plan: no longer past it, and the plan warning clears itself.
            Assert.Equal(HttpStatusCode.BadRequest, (await ops.PutApiAsync("/api/ops/health/settings", new Settings(0, 15m, 1.8m, 14, 80m))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await ops.PutApiAsync("/api/ops/health/settings", new Settings(1_000_000, 50m, 1.30m, 14, 80m))).StatusCode);
            page = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!;
            Assert.Equal(1_000_000, page.Settings.PostmarkPlanEmails);
            Assert.DoesNotContain("Past", page.Services.Single(s => s.Name == "Postmark").Reason);
            alerts = (await ops.GetFromJsonAsync<AlertList>("/api/ops/alerts"))!.Alerts;
            Assert.DoesNotContain(alerts, a => a.Kind == "PostmarkPlan" && a.NeedsAttention);

            Assert.Equal(HttpStatusCode.NoContent, (await ops.PutApiAsync("/api/ops/health/settings", new Settings(10_000, 15m, 1.80m, 14, 80m))).StatusCode);
        }

        using var staff = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostApiAsync("/api/ops/health/refresh", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostApiAsync("/api/ops/health/postmark/reactivate", new { email = AlertTo, stream = "outbound" })).StatusCode);
    }

    [Fact]
    public async Task Twilio_running_low_warns_and_Stripe_shows_revenue_trials_and_failed_payments()
    {
        Api.Twilio.Reading = new TwilioReading(2m, "USD", [new TwilioUse("sms-outbound", "Texts sent", 900, 60m)], 60m);
        Api.Stripe.Overview = new StripeOverview(false, "AUD",
        [
            new StripeSubscriptionRow("sub_1", "cus_1", "Riverbend Racing", "active", "paddockside_medium_monthly", 89m, "month", null),
            new StripeSubscriptionRow("sub_2", "cus_2", "Hilltop Syndications", "active", "paddockside_small_yearly", 1200m, "year", null),
            new StripeSubscriptionRow("sub_3", "cus_3", "Coast Bloodstock", "past_due", "paddockside_small_monthly", 59m, "month", null),
            new StripeSubscriptionRow("sub_4", "cus_4", "New Stables", "trialing", "paddockside_small_monthly", 59m, "month", DateTimeOffset.UtcNow.AddDays(3)),
        ], 207m, 6.2m, 150m);

        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync("/api/ops/health/refresh", new { })).StatusCode);
            var page = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!;

            var twilio = page.Services.Single(s => s.Name == "Twilio");
            Assert.Contains(twilio.Level, new[] { "amber", "red" });
            Assert.Contains("The balance lasts about", twilio.Reason);
            Assert.Contains(twilio.Figures, f => f.Label == "Balance" && f.Value == "US$2.00");
            Assert.Contains((await ops.GetFromJsonAsync<AlertList>("/api/ops/alerts"))!.Alerts, a => a.Kind == "TwilioBalance" && a.NeedsAttention);

            var stripe = page.Services.Single(s => s.Name == "Stripe");
            Assert.Equal("amber", stripe.Level);
            Assert.Equal("Test mode: 1 payment failed; Stripe is retrying", stripe.Reason);
            Assert.Contains(stripe.Figures, f => f.Label == "Monthly revenue" && f.Value == "A$248"); // 89 + 1200/12 + 59 (still owed)
            Assert.Contains(stripe.Figures, f => f.Label == "On trial" && f.Value == "1" && f.Note == "1 ending this week");
            Assert.Equal("Coast Bloodstock", stripe.Table[0].Cells[0]); // failed payments first
            Assert.Equal("https://dashboard.stripe.com/test/customers/cus_3", stripe.Table[0].Url);
            Assert.Contains("test mode", stripe.Notes.Single());

            // Topped up: the warning clears itself.
            Api.Twilio.Reading = Api.Twilio.Reading with { Balance = 5000m };
            await ops.PostApiAsync("/api/ops/health/refresh", new { });
            Assert.Equal("green", (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!.Services.Single(s => s.Name == "Twilio").Level);
            Assert.DoesNotContain((await ops.GetFromJsonAsync<AlertList>("/api/ops/alerts"))!.Alerts, a => a.Kind == "TwilioBalance" && a.NeedsAttention);
        }
    }

    [Fact]
    public void Dotnet_9_is_out_of_support_and_dotnet_10_is_not()
    {
        var month = ServicePanels.MonthOf(new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));

        var (old, oldFound) = ServicePanels.Software(new Version(9, 0, 11), null, month);
        Assert.Equal("red", old.Level);
        Assert.StartsWith(".NET 9 is out of support", old.Reason);
        Assert.Contains(oldFound, f => f.Kind == "SoftwareSupport");

        var (current, currentFound) = ServicePanels.Software(new Version(10, 0, 5), null, month);
        Assert.DoesNotContain("out of support", current.Reason);
        Assert.DoesNotContain(currentFound, f => f.Kind == "SoftwareSupport");
    }

    [Fact]
    public async Task Azure_past_its_budget_or_a_certificate_running_out_warns()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        Api.Azure.Costs = new AzureCost("AUD", 95.5m, [("Azure App Service", 80m), ("SQL Database", 15.5m)], [(today.AddDays(-1), 3m), (today, 4m)]);
        Api.Azure.Health = new AzureHealth(40, 85, 60, 70, 3, 10, 2, 5000, 120, 3, 2, 55, [("app.paddockside.com.au", DateTimeOffset.UtcNow.AddDays(5))]);

        var (ops, _) = await Api.SignedInOperatorAsync();
        using (ops)
        {
            await ops.PostApiAsync("/api/ops/health/refresh", new { });
            await ops.PostApiAsync("/api/ops/health/refresh", new { });
            Assert.Equal(1, Api.Azure.CostReads); // costs every 6 hours: Azure allows only a few cost queries an hour

            var page = (await ops.GetFromJsonAsync<Page>("/api/ops/health"))!;
            var azure = page.Services.Single(s => s.Name == "Azure");
            Assert.Equal("red", azure.Level);
            Assert.Equal("Past the Azure budget: A$95.50 of A$80", azure.Reason);
            Assert.Contains(azure.Figures, f => f.Label == "Web server CPU" && f.Value == "40%" && f.Note == "busiest hour 85%");
            Assert.Equal(["Azure App Service", "A$80.00"], azure.Table[0].Cells);
            Assert.Equal("red", page.Status.Single(s => s.Name == "Azure").Level);

            var software = page.Services.Single(s => s.Name == "Software");
            Assert.DoesNotContain("out of support", software.Reason); // the app runs on a supported .NET

            var alerts = (await ops.GetFromJsonAsync<AlertList>("/api/ops/alerts"))!.Alerts.Where(a => a.NeedsAttention).Select(a => a.Kind).ToList();
            Assert.Contains("AzureBudget", alerts);
            Assert.Contains("AzureLoad", alerts);
            Assert.Contains("AzureCertificate", alerts);
            Assert.DoesNotContain("SoftwareSupport", alerts);
        }

        Api.Azure.Costs = null; // back to "not set up" for the other tests
    }
}
