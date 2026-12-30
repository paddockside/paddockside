using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Api.Billing;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Signing up and paying online (David, 4 Dec 2026): closed until Signup:Open; a sign-up starts a free trial with no card
/// (TrialTests has the move to paying); Stripe's later notices keep its status; admins open Stripe's
/// billing page; extras are billed once a month, never for the free trial.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record Started(string Url);

    private sealed record BillingSeen(string Status, string? TrialEnds, int? DaysLeft, decimal MonthlyPrice, bool CanManage);

    /// <summary>Sets a setting for one test; the Api reads it on every request.</summary>
    private sealed class Setting : IDisposable
    {
        private readonly IConfiguration _configuration;
        private readonly string _key;

        public Setting(IServiceProvider services, string key, string value)
        {
            (_configuration, _key) = (services.GetRequiredService<IConfiguration>(), key);
            _configuration[key] = value;
        }

        public void Dispose() => _configuration[_key] = null;
    }

    private async Task<HttpResponseMessage> NoticeAsync(StripeNotice notice, string signature = FakeStripe.GoodSignature)
    {
        using var stripe = Api.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Post, BillingEndpoints.WebhookPath) { Content = JsonContent.Create(notice) };
        request.Headers.Add("Stripe-Signature", signature);
        return await stripe.SendAsync(request);
    }

    [Fact]
    public async Task A_sign_up_starts_a_free_trial_with_no_card_and_only_one_business()
    {
        using var visitor = Api.Browser();
        var form = new { business = "Example Bloodstock", name = "Sam Example", email = $"sam-{Guid.NewGuid():N}@example.test", plan = "medium", billing = "yearly" };

        // Closed until it's opened.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await visitor.PostApiAsync("/api/signup", form)).StatusCode);
        Assert.False((await visitor.GetFromJsonAsync<OpenSeen>("/api/signup/open"))!.Open);
        using var open = new Setting(Api.Services, "Signup:Open", "test");
        Assert.False((await visitor.GetFromJsonAsync<OpenSeen>("/api/signup/open"))!.Open); // works, but not shown on the website
        Assert.Equal(HttpStatusCode.BadRequest, (await visitor.PostApiAsync("/api/signup", form with { email = "not an address" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await visitor.PostApiAsync("/api/signup", form with { plan = "huge" })).StatusCode);

        var checkouts = Api.Stripe.Checkouts.Count;
        Assert.Equal(HttpStatusCode.NoContent, (await visitor.PostApiAsync("/api/signup", form)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await visitor.PostApiAsync("/api/signup", form)).StatusCode); // pressed twice
        Assert.Equal(checkouts, Api.Stripe.Checkouts.Count); // Stripe isn't involved
        Assert.Single(Api.Emails.Sent, e => e.Email.ToAddress == form.email);

        using var scope = Api.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>();
        var invited = Assert.Single(await identity.StaffInvitations.Where(i => i.Email == form.email).ToListAsync());
        Assert.Equal(MemberRole.TenantAdmin, invited.Role);
        await using var context = db.ContextFor(invited.TenantId!.Value);
        var tenant = await context.Tenants.SingleAsync();
        Assert.Equal(("Example Bloodstock", PlanSize.Medium, BillingCycle.Yearly, SubscriptionStatus.Trialing, null), (tenant.Name, tenant.Plan, tenant.Billing, tenant.Subscription, tenant.StripeCustomerId));
        Assert.InRange((tenant.TrialEndsAt!.Value - DateTimeOffset.UtcNow).TotalDays, 29.9, 30);
        Assert.StartsWith("examplebloodstock", tenant.Slug);
        Assert.Single(await context.OperatorAlerts.ToListAsync(), a => a.Kind == OperatorAlertKind.SignedUp);
    }

    private sealed record OpenSeen(bool Open);

    [Fact]
    public async Task Stripe_keeps_a_business_status_and_admins_open_the_billing_page()
    {
        var seed = await SeedAsync();
        var customer = $"cus_{Guid.NewGuid():N}";
        var subscription = $"sub_{Guid.NewGuid():N}";
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var t = await context.Tenants.SingleAsync();
            t.SignedUp($"cs_test_{Guid.NewGuid():N}", customer, subscription);
            t.SubscriptionChanged(subscription, SubscriptionStatus.Trialing, DateTimeOffset.UtcNow.AddDays(3), DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);
        using var coordinator = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);

        var seen = (await admin.GetFromJsonAsync<BillingSeen>("/api/account/billing"))!;
        Assert.Equal(("Trialing", 3, true), (seen.Status, seen.DaysLeft, seen.CanManage));
        Assert.False((await manager.GetFromJsonAsync<BillingSeen>("/api/account/billing"))!.CanManage);
        Assert.Equal(HttpStatusCode.Forbidden, (await coordinator.GetAsync("/api/account/billing")).StatusCode);

        var portal = await admin.PostApiAsync("/api/account/billing/portal", new { });
        Assert.Equal($"https://billing.stripe.test/{customer}", (await portal.Content.ReadFromJsonAsync<Started>())!.Url);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostApiAsync("/api/account/billing/portal", new { })).StatusCode);

        // The trial ends and they switch to the bigger plan, monthly, on Stripe's billing page.
        await NoticeAsync(new StripeNotice("evt_1", "customer.subscription.updated", CustomerId: customer, SubscriptionId: subscription, Status: "active",
            PriceKey: StripeGateway.PriceKey(PlanSize.Large, BillingCycle.Monthly)));
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var t = await context.Tenants.SingleAsync();
            Assert.Equal((SubscriptionStatus.Active, PlanSize.Large, BillingCycle.Monthly), (t.Subscription, t.Plan, t.Billing));
        }

        // An invoice for extra emails fails: a warning for Paddockside, but the plan is still paid.
        await NoticeAsync(new StripeNotice("evt_x", "invoice.payment_failed", CustomerId: customer, InvoiceId: "in_x", AmountDue: 5.50m));
        Assert.Equal("Active", (await admin.GetFromJsonAsync<BillingSeen>("/api/account/billing"))!.Status);
        await using (var context = db.ContextFor(seed.TenantId))
            Assert.Contains(await context.OperatorAlerts.ToListAsync(), a => a.Kind == OperatorAlertKind.PaymentFailed && a.Detail.Contains("extra emails"));

        // A payment for the plan fails: their status, and a warning for Paddockside.
        await NoticeAsync(new StripeNotice("evt_2", "invoice.payment_failed", CustomerId: customer, SubscriptionId: subscription, InvoiceId: "in_1", AmountDue: 141.90m));
        Assert.Equal("PastDue", (await admin.GetFromJsonAsync<BillingSeen>("/api/account/billing"))!.Status);
        await using (var context = db.ContextFor(seed.TenantId))
            Assert.Contains(await context.OperatorAlerts.ToListAsync(), a => a.Kind == OperatorAlertKind.PaymentFailed && a.Detail.Contains("$141.90"));

        // They cancel.
        await NoticeAsync(new StripeNotice("evt_3", "customer.subscription.deleted", CustomerId: customer, SubscriptionId: subscription, Status: "canceled"));
        Assert.Equal("Cancelled", (await admin.GetFromJsonAsync<BillingSeen>("/api/account/billing"))!.Status);
        await using (var context = db.ContextFor(seed.TenantId))
            Assert.Contains(await context.OperatorAlerts.ToListAsync(), a => a.Kind == OperatorAlertKind.Cancelled);
    }

    [Fact]
    public async Task A_business_on_a_quote_has_no_billing_page_and_extras_are_billed_once_a_month()
    {
        var seed = await SeedAsync();
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(("None", false), ((await admin.GetFromJsonAsync<BillingSeen>("/api/account/billing"))!.Status, (await admin.GetFromJsonAsync<BillingSeen>("/api/account/billing"))!.CanManage));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostApiAsync("/api/account/billing/portal", new { })).StatusCode);

        // Signed up online: last month is looked at once, and with nothing past the allowance there's no invoice.
        var customer = $"cus_{Guid.NewGuid():N}";
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var t = await context.Tenants.SingleAsync();
            t.SignedUp($"cs_test_{Guid.NewGuid():N}", customer, null);
            t.SubscriptionChanged(null, SubscriptionStatus.Active, DateTimeOffset.UtcNow.AddDays(-60), DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        using (var scope = Api.Services.CreateScope())
        {
            var extras = scope.ServiceProvider.GetRequiredService<ExtrasBilling>();
            await extras.RunAsync(CancellationToken.None);
            await extras.RunAsync(CancellationToken.None);
        }

        Assert.DoesNotContain(Api.Stripe.Invoices, i => i.Customer == customer);
        await using (var context = db.ContextFor(seed.TenantId))
            Assert.NotNull((await context.Tenants.SingleAsync()).ExtrasBilledThrough);
    }

    [Fact]
    public void Nothing_sent_during_the_free_trial_is_charged()
    {
        var monthStart = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var trialEnds = monthStart.AddDays(10);
        var business = new Tenant("Example Bloodstock");
        business.SetPlan(PlanSize.Small, BillingCycle.Monthly, 1_000, null, null);
        business.SubscriptionChanged("sub_1", SubscriptionStatus.Active, trialEnds, monthStart);

        // 3,000 emails and 40 texts during the trial, 2,500 emails and 10 texts after it, against 1,000 a month.
        var emails = Enumerable.Range(0, 3_000).Select(i => new UsageEvent(business.Id, monthStart.AddDays(1), UsageKind.Updates))
            .Concat(Enumerable.Range(0, 2_500).Select(i => new UsageEvent(business.Id, trialEnds.AddDays(1), UsageKind.Updates))).ToList();
        var texts = Enumerable.Repeat(monthStart.AddDays(2), 40).Concat(Enumerable.Repeat(trialEnds.AddHours(1), 10)).ToList();
        var usage = new TenantUsage(business.Id, 5, emails, texts, 0, 0, 0);

        Assert.Equal((2, 10), ExtrasBilling.Chargeable(business, usage, monthStart.AddMonths(1)));

        // A month that ended before the trial did: nothing.
        business.SubscriptionChanged("sub_1", SubscriptionStatus.Trialing, monthStart.AddMonths(2), monthStart);
        Assert.Equal((0, 0), ExtrasBilling.Chargeable(business, usage, monthStart.AddMonths(1)));
    }
}
