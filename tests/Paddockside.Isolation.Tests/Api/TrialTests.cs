using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Api.Billing;
using Paddockside.Api.Operators;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The free trial and the move to paying (David, 30 Dec 2026): every new business starts with 30 days and no card; its admin or
/// an operator moves it to paying; the email's button needs no sign-in; reminders go once each; a week after the trial its
/// staff can only look; and nobody is ever charged twice or on another business's behalf.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record TrialSeen(string Status, string? TrialEnds, int? DaysLeft, bool HasCard, string? ViewOnlyFrom, bool ViewOnly, bool CanUpgrade);

    private sealed record CardSent(bool Sent, string? Problem, string? Link);

    private async Task SetTrialAsync(Guid tenantId, double days)
    {
        await using var context = db.ContextFor(tenantId);
        (await context.Tenants.SingleAsync()).SetTrial(DateTimeOffset.UtcNow.AddDays(days));
        await context.SaveChangesAsync();
    }

    private async Task<Tenant> TenantAsync(Guid id)
    {
        await using var context = db.ContextFor(id);
        return await context.Tenants.AsNoTracking().SingleAsync();
    }

    private static StripeNotice Completed(Guid tenant, string subscription, string? customer = null, string plan = "Medium", string billing = "Yearly") =>
        new($"evt_{Guid.NewGuid():N}", "checkout.session.completed", CheckoutId: $"cs_{Guid.NewGuid():N}", CustomerId: customer ?? $"cus_{Guid.NewGuid():N}", SubscriptionId: subscription,
            Metadata: new Dictionary<string, string> { ["tenant"] = tenant.ToString(), ["plan"] = plan, ["billing"] = billing });

    [Fact]
    public async Task An_operators_business_starts_on_a_trial_and_the_card_email_moves_it_to_paying_once()
    {
        var (ops, _) = await Api.SignedInOperatorAsync();
        using var _ops = ops;
        var made = await ops.PostApiAsync("/api/ops/tenants", new { name = "Hand Held", slug = $"t{Guid.NewGuid():N}"[..20], adminEmail = $"a-{Guid.NewGuid():N}@hand.test" });
        var id = (await made.Content.ReadFromJsonAsync<ClientCreated>())!.Id;
        var start = await TenantAsync(id);
        Assert.Equal(SubscriptionStatus.Trialing, start.Subscription);
        Assert.InRange((start.TrialEndsAt!.Value - DateTimeOffset.UtcNow).TotalDays, 29.9, 30);

        var payer = $"payer-{Guid.NewGuid():N}@hand.test";
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostApiAsync($"/api/ops/tenants/{id}/card", new { plan = "Medium", billing = "Yearly", email = "nope" })).StatusCode);
        var asked = (await (await ops.PostApiAsync($"/api/ops/tenants/{id}/card", new { plan = "Medium", billing = "Yearly", email = payer })).Content.ReadFromJsonAsync<CardSent>())!;
        Assert.True(asked.Sent);
        var email = Assert.Single(Api.Emails.Sent, e => e.Email.ToAddress == payer).Email;
        Assert.Contains(asked.Link!, email.TextBody);
        Assert.Contains("$890 a year plus GST, $979 in all", email.TextBody);
        Assert.Contains(BillingEndpoints.Day(start.TrialEndsAt.Value), email.TextBody);
        // Sent again, the first email's button still works.
        var again = (await (await ops.PostApiAsync($"/api/ops/tenants/{id}/card", new { plan = "Medium", billing = "Yearly", email = payer })).Content.ReadFromJsonAsync<CardSent>())!;
        Assert.Equal(asked.Link, again.Link);

        // The button: no sign-in, straight to Stripe, with the free days kept.
        using var visitor = Api.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var path = new Uri(asked.Link!).PathAndQuery;
        var gone = await visitor.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, gone.StatusCode);
        Assert.StartsWith("https://checkout.stripe.test/", gone.Headers.Location!.ToString());
        var checkout = Assert.Single(Api.Stripe.Checkouts, c => c.TenantId == id);
        Assert.Equal((PlanSize.Medium, BillingCycle.Yearly, payer, start.TrialEndsAt), (checkout.Plan, checkout.Billing, checkout.Email, checkout.TrialEndsAt));
        Assert.Equal("/card?state=used", (await visitor.GetAsync("/pay/" + new string('x', 43))).Headers.Location!.ToString());

        // Stripe says it's done, twice; then a second checkout finishes too, and is cancelled rather than charged.
        var sub = $"sub_{Guid.NewGuid():N}";
        Api.Stripe.Subscriptions[sub] = new StripeSubscription(sub, "trialing", start.TrialEndsAt, StripeGateway.PriceKey(PlanSize.Medium, BillingCycle.Yearly));
        var done = Completed(id, sub);
        Assert.Equal(HttpStatusCode.BadRequest, (await NoticeAsync(done, signature: "forged")).StatusCode);
        Assert.False((await TenantAsync(id)).HasLiveSubscription);
        await NoticeAsync(done);
        await NoticeAsync(done);
        var paying = await TenantAsync(id);
        Assert.Equal((SubscriptionStatus.Trialing, true, sub, PlanSize.Medium, (DateTimeOffset?)null), (paying.Subscription, paying.HasLiveSubscription, paying.StripeSubscriptionId, paying.Plan, paying.ViewOnlyFrom));
        Assert.DoesNotContain(sub, Api.Stripe.Cancelled);
        await NoticeAsync(Completed(id, "sub_second"));
        Assert.Contains("sub_second", Api.Stripe.Cancelled);
        Assert.Equal(sub, (await TenantAsync(id)).StripeSubscriptionId);

        Assert.Equal("/card?state=used", (await visitor.GetAsync(path)).Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostApiAsync($"/api/ops/tenants/{id}/card", new { plan = "Medium", billing = "Yearly", email = payer })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PutApiAsync($"/api/ops/tenants/{id}/trial", new { endsOn = DateTime.UtcNow.AddDays(60).ToString("yyyy-MM-dd") })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PutApiAsync($"/api/ops/tenants/{id}/plan", new { plan = "Large", billing = "Yearly" })).StatusCode); // changed at Stripe instead
    }

    [Fact]
    public async Task An_admin_upgrades_from_plan_and_usage_and_others_cannot()
    {
        var seed = await SeedAsync();
        await SetTrialAsync(seed.TenantId, 12);
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var manager = await Api.SignedInAsync(seed.TenantId, MemberRole.Manager);

        Assert.True((await admin.GetFromJsonAsync<TrialSeen>("/api/account/billing"))!.CanUpgrade);
        Assert.False((await manager.GetFromJsonAsync<TrialSeen>("/api/account/billing"))!.CanUpgrade);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostApiAsync("/api/account/billing/upgrade", new { plan = "Small", billing = "Monthly" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/card", new { plan = "Small", billing = "Monthly", email = "x@y.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostApiAsync("/api/account/billing/upgrade", new { plan = "Huge", billing = "Monthly" })).StatusCode);

        var started = await admin.PostApiAsync("/api/account/billing/upgrade", new { plan = "Small", billing = "Monthly" });
        Assert.StartsWith("https://checkout.stripe.test/", (await started.Content.ReadFromJsonAsync<Started>())!.Url);
        Assert.Equal(seed.TenantId, Api.Stripe.Checkouts.Last(c => c.TenantId == seed.TenantId).TenantId);
        Assert.False((await TenantAsync(seed.TenantId)).HasLiveSubscription); // only Stripe can say it's done
    }

    [Fact]
    public async Task Reminders_go_once_each_and_a_week_after_the_trial_staff_can_only_look()
    {
        var seed = await SeedAsync();
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var coordinator = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var payer = $"payer-{Guid.NewGuid():N}@trial.test";
        var (ops, _) = await Api.SignedInOperatorAsync();
        using var _ops = ops;
        await SetTrialAsync(seed.TenantId, 20);
        await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/card", new { plan = "Small", billing = "Monthly", email = payer });
        async Task<int> RunAsync()
        {
            using var scope = Api.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<TrialReminders>().RunAsync(CancellationToken.None);
            return Api.Emails.Sent.Count(e => e.Email.ToAddress == payer) - 1; // less the card email itself
        }

        async Task MoveAsync(double days) // time passing: the trial's end moves, what's been sent doesn't
        {
            await using var context = db.ContextFor(seed.TenantId);
            await context.Tenants.ExecuteUpdateAsync(s => s.SetProperty(t => t.TrialEndsAt, DateTimeOffset.UtcNow.AddDays(days)));
        }

        async Task<HttpResponseMessage> WriteAsync(HttpClient who) => await who.PostApiAsync("/api/clients", new { name = "New Person", email = $"n-{Guid.NewGuid():N}@trial.test", howWeKnowThem = "Test" });

        Assert.Equal(0, await RunAsync());
        await MoveAsync(6.5);
        Assert.Equal(1, await RunAsync());
        Assert.Equal(1, await RunAsync());
        await MoveAsync(-1);
        Assert.Equal(2, await RunAsync());
        Assert.True((await WriteAsync(coordinator)).IsSuccessStatusCode); // the week's grace

        await MoveAsync(-7.1);
        Assert.Equal(3, await RunAsync());
        Assert.Equal(3, await RunAsync());
        using (var scope = Api.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<OperatorAlerts>().CheckAsync(CancellationToken.None);
        await using (var context = db.ContextFor(seed.TenantId))
            Assert.Contains(await context.OperatorAlerts.ToListAsync(), a => a.Kind == OperatorAlertKind.TrialEnding && a.Title.Contains("view only") && a.ClearedAt == null);

        var refused = await WriteAsync(coordinator);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("free trial has ended", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await coordinator.GetAsync("/api/clients")).StatusCode);
        Assert.True((await coordinator.GetFromJsonAsync<TrialSeen>("/api/account/billing"))!.ViewOnly);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostApiAsync("/api/account/billing/upgrade", new { plan = "Small", billing = "Monthly" })).StatusCode);

        // An operator extends it: working again, and the reminders start over.
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/trial", new { endsOn = "2020-01-01" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/trial", new { endsOn = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd") })).StatusCode);
        Assert.True((await WriteAsync(coordinator)).IsSuccessStatusCode);
        Assert.Equal(TrialReminder.None, (await TenantAsync(seed.TenantId)).TrialReminder);

        // View only again; a card brings it straight back, charged from today.
        await MoveAsync(-30);
        Assert.False((await WriteAsync(coordinator)).IsSuccessStatusCode);
        await NoticeAsync(Completed(seed.TenantId, $"sub_{Guid.NewGuid():N}", plan: "Small", billing: "Monthly"));
        Assert.Equal(SubscriptionStatus.Active, (await TenantAsync(seed.TenantId)).Subscription);
        Assert.True((await WriteAsync(coordinator)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task A_business_invoiced_directly_or_quoted_is_never_view_only_or_asked_for_a_card()
    {
        var seed = await SeedAsync();
        var (ops, _) = await Api.SignedInOperatorAsync();
        using var _ops = ops;
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        Assert.False((await admin.GetFromJsonAsync<TrialSeen>("/api/account/billing"))!.CanUpgrade); // set up before trials: nothing changes
        await SetTrialAsync(seed.TenantId, -10);
        Assert.True((await admin.GetFromJsonAsync<TrialSeen>("/api/account/billing"))!.ViewOnly);
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/trial", new { direct = true })).StatusCode);
        Assert.Equal(("None", false), ((await admin.GetFromJsonAsync<TrialSeen>("/api/account/billing"))!.Status, (await admin.GetFromJsonAsync<TrialSeen>("/api/account/billing"))!.ViewOnly));

        await ops.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/plan", new { plan = "Small", billing = "Monthly", customMonthlyPrice = 200 });
        var refused = await ops.PostApiAsync($"/api/ops/tenants/{seed.TenantId}/card", new { plan = "Small", billing = "Monthly", email = "x@y.test" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("quoted price", await refused.Content.ReadAsStringAsync());
    }

    private async Task<(string Customer, string Subscription, string Admin)> PayingAsync(Guid tenantId)
    {
        var (customer, subscription, admin) = ($"cus_{Guid.NewGuid():N}", $"sub_{Guid.NewGuid():N}", $"payer-{Guid.NewGuid():N}@late.test");
        Api.Stripe.Subscriptions[subscription] = new StripeSubscription(subscription, "active", null, StripeGateway.PriceKey(PlanSize.Small, BillingCycle.Monthly));
        await using var context = db.ContextFor(tenantId);
        var t = await context.Tenants.SingleAsync();
        t.AskForCard(SignInTokenFor(), admin, DateTimeOffset.UtcNow);
        t.CardAdded($"cs_{Guid.NewGuid():N}", customer, subscription, SubscriptionStatus.Active, null, DateTimeOffset.UtcNow);
        await context.SaveChangesAsync();
        return (customer, subscription, admin);
    }

    private static string SignInTokenFor() => $"{Guid.NewGuid():N}{Guid.NewGuid():N}";

    /// <summary>Time passing since payment stopped.</summary>
    private async Task StoppedAsync(Guid tenantId, double daysAgo)
    {
        await using var context = db.ContextFor(tenantId);
        await context.Tenants.ExecuteUpdateAsync(s => s.SetProperty(t => t.PaymentStoppedAt, DateTimeOffset.UtcNow.AddDays(-daysAgo)));
    }

    private async Task<List<string>> RemindAsync(string payer)
    {
        using var scope = Api.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<TrialReminders>().RunAsync(CancellationToken.None);
        return Api.Emails.Sent.Where(e => e.Email.ToAddress == payer).Select(e => e.Email.TextBody).ToList();
    }

    private static Task<HttpResponseMessage> AddClientAsync(HttpClient who) =>
        who.PostApiAsync("/api/clients", new { name = "New Person", email = $"n-{Guid.NewGuid():N}@late.test", howWeKnowThem = "Test" });

    [Fact]
    public async Task Two_weeks_after_a_failed_payment_staff_can_only_look_and_a_new_card_pays_and_brings_it_back()
    {
        var seed = await SeedAsync();
        var (customer, subscription, payer) = await PayingAsync(seed.TenantId);
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var coordinator = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        Assert.Empty(await RemindAsync(payer));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostApiAsync("/api/account/billing/card", new { })).StatusCode); // nothing overdue

        void Stripe(string status) => Api.Stripe.Subscriptions[subscription] = Api.Stripe.Subscriptions[subscription] with { Status = status };
        Stripe("past_due");
        var failed = new StripeNotice($"evt_{Guid.NewGuid():N}", "invoice.payment_failed", CustomerId: customer, SubscriptionId: subscription, InvoiceId: $"in_{Guid.NewGuid():N}", AmountDue: 64.90m);
        await NoticeAsync(failed);
        var first = (await TenantAsync(seed.TenantId)).PaymentStoppedAt;
        await NoticeAsync(failed with { InvoiceId = $"in_{Guid.NewGuid():N}" }); // the next retry fails too: the two weeks still count from the first
        Assert.Equal(first, (await TenantAsync(seed.TenantId)).PaymentStoppedAt);

        var link = Assert.Single(await RemindAsync(payer)).Split("Update your card: ")[1].Split('\n')[0].Trim();
        Assert.Single(await RemindAsync(payer));
        Assert.True((await AddClientAsync(coordinator)).IsSuccessStatusCode);
        await StoppedAsync(seed.TenantId, 7.5);
        Assert.Equal(2, (await RemindAsync(payer)).Count);
        await StoppedAsync(seed.TenantId, 14.1);
        Assert.Equal(3, (await RemindAsync(payer)).Count);
        Assert.Equal(3, (await RemindAsync(payer)).Count);

        var refused = await AddClientAsync(coordinator);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("plan has stopped", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await coordinator.GetAsync("/api/clients")).StatusCode);
        Assert.Equal(("Stopped", true), ((await coordinator.GetFromJsonAsync<TrialSeen>("/api/account/billing"))! is var c ? (c.Status, c.ViewOnly) : default));

        // Only an admin can replace the card in the app; the email's button needs no sign-in.
        Assert.Equal(HttpStatusCode.Forbidden, (await coordinator.PostApiAsync("/api/account/billing/card", new { })).StatusCode);
        Assert.Equal($"https://card.stripe.test/{customer}", (await (await admin.PostApiAsync("/api/account/billing/card", new { })).Content.ReadFromJsonAsync<Started>())!.Url);
        using var visitor = Api.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var path = new Uri(link).PathAndQuery;
        Assert.Equal($"https://card.stripe.test/{customer}", (await visitor.GetAsync(path)).Headers.Location!.ToString());
        var back = new Uri(Api.Stripe.CardUpdates.Last(u => u.Customer == customer).DoneUrl).PathAndQuery;

        // The bank says no, then yes.
        Api.Stripe.Declined[customer] = true;
        Assert.Equal("/card?state=declined", (await visitor.GetAsync(back)).Headers.Location!.ToString());
        Assert.False((await AddClientAsync(coordinator)).IsSuccessStatusCode);
        Api.Stripe.Declined.TryRemove(customer, out _);
        Assert.Equal("/usage?card=paid", (await visitor.GetAsync(back + "?from=usage")).Headers.Location!.ToString());
        var paid = await TenantAsync(seed.TenantId);
        Assert.Equal((SubscriptionStatus.Active, null, TrialReminder.None), (paid.Subscription, paid.PaymentStoppedAt, paid.TrialReminder));
        Assert.True((await AddClientAsync(coordinator)).IsSuccessStatusCode);

        // Opened again, or by someone guessing: nothing is charged.
        var tries = Api.Stripe.Retried.Count(r => r == customer);
        Assert.Equal("/card?state=paid", (await visitor.GetAsync(back)).Headers.Location!.ToString());
        Assert.Equal("/card?state=used", (await visitor.GetAsync($"/pay/{new string('x', 43)}/retry")).Headers.Location!.ToString());
        Assert.Equal(tries, Api.Stripe.Retried.Count(r => r == customer));

        // A failure notice that turns up late, after it was paid, changes nothing; and a missed "it's paid" is found by asking.
        await NoticeAsync(failed);
        Assert.Equal(SubscriptionStatus.Active, (await TenantAsync(seed.TenantId)).Subscription);
        Stripe("past_due");
        await NoticeAsync(failed with { InvoiceId = $"in_{Guid.NewGuid():N}" });
        await StoppedAsync(seed.TenantId, 20);
        Stripe("active");
        Assert.Equal(3, (await RemindAsync(payer)).Count);
        Assert.Equal(SubscriptionStatus.Active, (await TenantAsync(seed.TenantId)).Subscription);
    }

    [Fact]
    public async Task A_cancelled_plan_has_two_weeks_then_view_only_and_can_be_started_again_or_given_longer()
    {
        var seed = await SeedAsync();
        var (customer, subscription, payer) = await PayingAsync(seed.TenantId);
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        await NoticeAsync(new StripeNotice($"evt_{Guid.NewGuid():N}", "customer.subscription.deleted", CustomerId: customer, SubscriptionId: subscription, Status: "canceled"));
        var email = Assert.Single(await RemindAsync(payer));
        Assert.Contains("plan has ended", email);
        Assert.Contains("Add your card: ", email);
        Assert.True((await AddClientAsync(admin)).IsSuccessStatusCode);
        Assert.True((await admin.GetFromJsonAsync<TrialSeen>("/api/account/billing"))!.CanUpgrade);

        await StoppedAsync(seed.TenantId, 14.1);
        Assert.Equal(HttpStatusCode.Forbidden, (await AddClientAsync(admin)).StatusCode);
        using (var scope = Api.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<OperatorAlerts>().CheckAsync(CancellationToken.None);
        await using (var context = db.ContextFor(seed.TenantId))
            Assert.Contains(await context.OperatorAlerts.ToListAsync(), a => a.Title == "Now view only: plan ended" && a.ClearedAt == null);

        // An operator gives them longer: a trial again, with no card, that ends like any other.
        var (ops, _) = await Api.SignedInOperatorAsync();
        using var _ops = ops;
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PutApiAsync($"/api/ops/tenants/{seed.TenantId}/trial", new { endsOn = DateTime.UtcNow.AddDays(20).ToString("yyyy-MM-dd") })).StatusCode);
        var longer = await TenantAsync(seed.TenantId);
        Assert.Equal((true, false, null), (longer.TrialWithoutCard, longer.HasLiveSubscription, longer.PaymentStoppedAt));
        Assert.True((await AddClientAsync(admin)).IsSuccessStatusCode);

        // Or they add a card and carry on.
        await NoticeAsync(Completed(seed.TenantId, $"sub_{Guid.NewGuid():N}", customer, "Small", "Monthly"));
        Assert.Null((await TenantAsync(seed.TenantId)).ViewOnlyFrom);
    }

    [Fact]
    public void A_plan_stripe_cancels_for_not_being_paid_does_not_start_another_two_weeks()
    {
        var day = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var business = new Tenant("Example Bloodstock");
        business.SubscriptionChanged("sub_1", SubscriptionStatus.PastDue, null, day);
        business.SubscriptionChanged("sub_1", SubscriptionStatus.Cancelled, null, day.AddDays(10));
        Assert.Equal(day.AddDays(14), business.ViewOnlyFrom);
        business.SubscriptionChanged("sub_1", SubscriptionStatus.Active, null, day.AddDays(11));
        Assert.Null(business.ViewOnlyFrom);
    }

    [Fact]
    public void Stripe_is_never_given_a_trial_end_it_would_refuse()
    {
        var now = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal((now.AddDays(10).UtcDateTime, null), StripeGateway.TrialTerms(now.AddDays(10), now));
        Assert.Equal((null, 2L), StripeGateway.TrialTerms(now.AddHours(30), now));
        Assert.Equal((null, 1L), StripeGateway.TrialTerms(now.AddMinutes(5), now));
        Assert.Equal((null, null), StripeGateway.TrialTerms(now, now));
        Assert.Equal((null, null), StripeGateway.TrialTerms(null, now));
    }
}
