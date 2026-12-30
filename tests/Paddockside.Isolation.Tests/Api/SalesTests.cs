using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Api.Billing;
using Paddockside.Api.Sales;
using Paddockside.Api.Support;
using Paddockside.Api.Webhooks;
using Paddockside.Domain;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Sales leads and onboarding (David, 30 Dec 2026): every website enquiry becomes a lead and is texted to the operator, whatever
/// the AI makes of it; a text that fails is tried again, a flood goes as one text, and a business being set up shows how far it has got.
/// </summary>
[Collection(IsolationCollection.Name)]
public sealed class SalesTests(IsolationDatabase db, ApiFactoryFixture api) : IClassFixture<ApiFactoryFixture>, IAsyncLifetime
{
    private const string Mobile = "+61400111222", Inbox = "david@operator.test";

    private ApiFactory Api => api.For(db);

    /// <summary>Other tests' enquiries, and the last test's texts, don't count here.</summary>
    public Task InitializeAsync() => IdentityAsync(async identity =>
    {
        await identity.SupportConversations.ExecuteDeleteAsync();
        await identity.SalesLeads.ExecuteDeleteAsync();
        await identity.PlatformSettings.Where(s => s.Key.StartsWith("Sales.")).ExecuteDeleteAsync();
        return true;
    });

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<T> IdentityAsync<T>(Func<PaddocksideIdentityDbContext, Task<T>> read)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>());
    }

    private async Task RunAsync()
    {
        await using var scope = Api.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SalesAlerts>().RunAsync(CancellationToken.None);
    }

    private Task<SalesLead> LeadAsync(string email) => IdentityAsync(i => i.SalesLeads.AsNoTracking().Include(l => l.Notes).SingleAsync(l => l.Email == email));

    private static string Someone() => $"sam-{Guid.NewGuid():N}@customer.test";

    private async Task EnquireAsync(string email, string message = "Can we have a walkthrough?")
    {
        using var www = Api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://www.paddockside.test") });
        var sent = await www.PostApiAsync("/api/enquiry", new { name = "Sam Example", business = "Example Bloodstock", email, phone = "0400 000 000", size = "10 to 30", message });
        Assert.Equal(HttpStatusCode.NoContent, sent.StatusCode);
    }

    private async Task<HttpClient> OperatorAsync(bool alerts = true)
    {
        var (ops, _) = await Api.SignedInOperatorAsync();
        if (alerts) (await ops.PutApiAsync("/api/ops/leads/alerts", new { mobile = "0400 111 222", email = Inbox })).EnsureSuccessStatusCode();
        return ops;
    }

    private List<(string To, string Body, string Id, string? StatusCallback)> Texts(int from) => Api.Texts.Sent.Skip(from).Where(t => t.To == Mobile).ToList();

    [Fact]
    public async Task A_website_enquiry_is_texted_and_emailed_once_even_when_the_ai_calls_it_spam()
    {
        using var ops = await OperatorAsync();
        var (texts, emails, email) = (Api.Texts.Sent.Count, Api.Emails.Sent.Count, Someone());
        var before = Api.SupportWriter.Answer;
        Api.SupportWriter.Answer = (_, _) => new SupportSort(SupportKind.Spam, false, "Junk", false, "Looks like junk", null);
        try { await EnquireAsync(email); }
        finally { Api.SupportWriter.Answer = before; }

        await RunAsync();
        await RunAsync();

        var lead = await LeadAsync(email);
        var text = Assert.Single(Texts(texts));
        Assert.StartsWith("New Paddockside enquiry: Sam Example, Example Bloodstock, 10 to 30 horses. 0400 000 000. \"Can we have a walkthrough?\"", text.Body);
        Assert.EndsWith($"Open: {ApiFactory.PortalBaseUrl}/ops/leads/{lead.Id}", text.Body);
        var mail = Assert.Single(Api.Emails.Sent.Skip(emails)).Email;
        Assert.Equal((Inbox, email), (mail.ToAddress, mail.ReplyTo));

        Assert.Equal(1, (await ops.GetFromJsonAsync<Counted>("/api/ops/leads/count"))!.Fresh);
        var row = Assert.Single((await ops.GetFromJsonAsync<SalesEndpoints.LeadsPage>("/api/ops/leads"))!.Rows);
        Assert.Equal(("New", "0400 000 000", "Can we have a walkthrough?"), (row.Stage, row.Phone, row.Message));
    }

    [Fact]
    public async Task An_enquiry_before_a_mobile_is_set_is_texted_once_there_is_one()
    {
        var texts = Api.Texts.Sent.Count;
        await EnquireAsync(Someone());
        await RunAsync();
        Assert.Empty(Texts(texts));

        using var ops = await OperatorAsync();
        await RunAsync();
        Assert.Single(Texts(texts));
    }

    [Fact]
    public async Task A_text_twilio_cannot_deliver_is_shown_and_tried_again()
    {
        using var ops = await OperatorAsync();
        var (texts, email) = (Api.Texts.Sent.Count, Someone());
        await EnquireAsync(email);
        await RunAsync();
        var first = Assert.Single(Texts(texts));
        Assert.Equal($"{ApiFactory.PortalBaseUrl}{TwilioWebhooks.StatusPath}", first.StatusCallback);

        var form = new Dictionary<string, string> { ["MessageSid"] = first.Id, ["MessageStatus"] = "undelivered", ["ErrorCode"] = "30003" };
        using (var twilio = Api.Browser())
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TwilioWebhooks.StatusPath) { Content = new FormUrlEncodedContent(form) };
            request.Headers.Add("X-Twilio-Signature", TwilioSignature.Compute(ApiFactory.TwilioAuthToken, $"{ApiFactory.PortalBaseUrl}{TwilioWebhooks.StatusPath}", form));
            Assert.Equal(HttpStatusCode.OK, (await twilio.SendAsync(request)).StatusCode);
        }

        var row = Assert.Single((await ops.GetFromJsonAsync<SalesEndpoints.LeadsPage>("/api/ops/leads"))!.Rows);
        Assert.Contains("30003", row.AlertProblem);

        await RunAsync();
        Assert.Single(Texts(texts)); // not straight away: a minute later
        await IdentityAsync(i => i.SalesLeads.ExecuteUpdateAsync(s => s.SetProperty(l => l.TextNextTry, DateTimeOffset.UtcNow.AddSeconds(-1))));
        await RunAsync();
        Assert.Equal(2, Texts(texts).Count);
        Assert.Null((await LeadAsync(email)).TextProblem);
    }

    [Fact]
    public async Task A_flood_goes_as_one_text_and_the_hourly_limit_holds_the_rest()
    {
        using var ops = await OperatorAsync();
        var texts = Api.Texts.Sent.Count;
        for (var i = 0; i < 5; i++) await EnquireAsync(Someone());
        await RunAsync();
        Assert.StartsWith("Paddockside: 5 new enquiries.", Assert.Single(Texts(texts)).Body);

        for (var i = 1; i < SalesAlerts.AnHour; i++)
        {
            await EnquireAsync(Someone());
            await RunAsync();
        }

        Assert.Equal(SalesAlerts.AnHour, Texts(texts).Count);
        var held = Someone();
        await EnquireAsync(held);
        await RunAsync();
        Assert.Equal(SalesAlerts.AnHour, Texts(texts).Count);
        Assert.True((await LeadAsync(held)).TextOwed); // waits; not lost
    }

    [Fact]
    public async Task Asking_again_joins_the_same_lead_brings_it_back_and_is_texted()
    {
        using var ops = await OperatorAsync();
        var (texts, email) = (Api.Texts.Sent.Count, Someone());
        await EnquireAsync(email);
        await RunAsync();
        var id = (await LeadAsync(email)).Id;
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"/api/ops/leads/{id}/stage", new { stage = "Lost", reason = "Went quiet" })).StatusCode);

        await EnquireAsync(email, "Still keen");
        await RunAsync();
        var lead = await LeadAsync(email);
        Assert.Equal((id, LeadStage.New), (lead.Id, lead.Stage));
        Assert.Contains(lead.Notes, n => n.Text == "Asked again: Still keen");
        Assert.Equal(2, Texts(texts).Count);
    }

    [Fact]
    public async Task Emails_sorted_as_sales_become_leads_and_old_website_enquiries_are_listed_without_a_text()
    {
        using var ops = await OperatorAsync();
        var texts = Api.Texts.Sent.Count;
        var (sales, howTo, old, answered, now) = (Someone(), Someone(), Someone(), Someone(), DateTimeOffset.UtcNow);
        await IdentityAsync(async i =>
        {
            SupportConversation Filed(SupportSource source, string email, DateTimeOffset at, SupportKind? kind = null)
            {
                var c = new SupportConversation(source, "Paddockside", "Sam Example", email, at);
                c.Add(new SupportMessage(false, "Sam Example", email, "How much is it?", at));
                if (kind is { } k) c.Sorted(k, false, "One line", "Because", null, at);
                i.SupportConversations.Add(c);
                return c;
            }

            Filed(SupportSource.Email, sales, now, SupportKind.Sales);
            Filed(SupportSource.Email, howTo, now, SupportKind.HowTo);
            Filed(SupportSource.Website, old, now.AddDays(-3), SupportKind.Sales).SetDetails("Business: Old Stables\nPhone: 0400 999 999\nHorses: Under 10");
            Filed(SupportSource.Website, answered, now.AddDays(-9), SupportKind.Sales).Close(now.AddDays(-8));
            return await i.SaveChangesAsync();
        });

        await RunAsync();
        await RunAsync();

        Assert.Equal(LeadSource.Email, (await LeadAsync(sales)).Source);
        var waiting = await LeadAsync(old);
        Assert.Equal((LeadStage.New, "Old Stables", "0400 999 999", "How much is it?"), (waiting.Stage, waiting.Business, waiting.Phone, waiting.Message));
        Assert.Equal(LeadStage.Contacted, (await LeadAsync(answered)).Stage);
        Assert.Equal(3, await IdentityAsync(i => i.SalesLeads.CountAsync()));
        Assert.Single(Texts(texts)); // only today's
        Assert.True((await ops.GetFromJsonAsync<SalesEndpoints.LeadsPage>("/api/ops/leads"))!.Rows.Single(r => r.Email == old).Late);
    }

    [Fact]
    public async Task Replying_from_the_support_inbox_moves_a_new_lead_to_contacted()
    {
        using var ops = await OperatorAsync();
        var email = Someone();
        await EnquireAsync(email);
        var conversation = await IdentityAsync(i => i.SupportConversations.Where(c => c.FromEmail == email).Select(c => c.Id).SingleAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"/api/ops/inbox/{conversation}/send", new { text = "Happy to show you." })).StatusCode);
        Assert.Equal(LeadStage.Contacted, (await LeadAsync(email)).Stage);
    }

    [Fact]
    public async Task Setting_up_a_leads_business_starts_onboarding_and_shows_what_it_has_done()
    {
        using var ops = await OperatorAsync();
        var email = Someone();
        await EnquireAsync(email);
        var id = (await LeadAsync(email)).Id;
        // Invited under another address than they enquired with: the lead is the one named.
        var made = await ops.PostApiAsync("/api/ops/tenants", new { name = "Example Bloodstock", slug = $"ex{Guid.NewGuid():N}"[..12], adminEmail = $"admin-{Guid.NewGuid():N}@customer.test", leadId = id });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);

        var view = (await ops.GetFromJsonAsync<SalesEndpoints.LeadView>($"/api/ops/leads/{id}"))!;
        Assert.Equal(("Onboarding", "Example Bloodstock"), (view.Lead.Stage, view.TenantName));
        Assert.Equal(["Business set up"], view.Lead.Onboarding!.Where(s => s.Done).Select(s => s.Name));
        Assert.Contains("invited, not joined yet", view.Lead.Onboarding!.Single(s => s.Name == "Admin joined").Detail);

        // A business with horses and people in it.
        await IdentityAsync(i => i.SalesLeads.ExecuteUpdateAsync(s => s.SetProperty(l => l.TenantId, db.A.TenantId)));
        using var staff = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);
        view = (await ops.GetFromJsonAsync<SalesEndpoints.LeadView>($"/api/ops/leads/{id}"))!;
        Assert.True(view.Lead.Onboarding!.Single(s => s.Name == "Admin joined").Done);
        Assert.True(view.Lead.Onboarding!.Single(s => s.Name == "Horses added").Done);
    }

    [Fact]
    public async Task Signing_up_online_is_texted_and_goes_straight_to_onboarding()
    {
        using var ops = await OperatorAsync();
        var (texts, email) = (Api.Texts.Sent.Count, Someone());
        await using (var scope = Api.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<StripeNotices>().HandleAsync(new StripeNotice($"evt_{Guid.NewGuid():N}", "checkout.session.completed",
                CheckoutId: $"cs_{Guid.NewGuid():N}", CustomerId: $"cus_{Guid.NewGuid():N}", Metadata: new Dictionary<string, string>
                { ["business"] = "Signed Up Stables", ["admin"] = "Pat Example", ["email"] = email, ["plan"] = "Small", ["billing"] = "Monthly" }), CancellationToken.None);
        await RunAsync();

        Assert.Equal((LeadStage.Onboarding, LeadSource.SignUp, "Pat Example"), ((await LeadAsync(email)) is var l ? (l.Stage, l.Source, l.Name) : default));
        Assert.StartsWith("New Paddockside sign-up: Pat Example, Signed Up Stables.", Assert.Single(Texts(texts)).Body);
    }

    [Fact]
    public async Task Leads_are_added_planned_and_noted_by_hand_and_only_by_operators()
    {
        using var ops = await OperatorAsync(alerts: false);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PutApiAsync("/api/ops/leads/alerts", new { mobile = "12" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ops.PostApiAsync("/api/ops/leads/alerts/test", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ops.PostApiAsync("/api/ops/leads", new { name = " " })).StatusCode);

        var added = await ops.PostApiAsync("/api/ops/leads", new { name = "Lee Example", phone = "0400 123 123" });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var path = added.Headers.Location!.OriginalString;
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PutApiAsync($"{path}/next-step", new { text = "Walkthrough at 10 am", on = "2020-01-02" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"{path}/stage", new { stage = "Walkthrough" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"{path}/notes", new { text = "Met at the sales" })).StatusCode);
        var view = (await ops.GetFromJsonAsync<SalesEndpoints.LeadView>(path))!;
        Assert.Equal(("Walkthrough", "Walkthrough at 10 am", true), (view.Lead.Stage, view.Lead.NextStep, view.Lead.NextStepDue));
        Assert.Contains(view.Notes, n => n.Text == "Met at the sales");

        using var staff = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/ops/leads")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync(path)).StatusCode);
        using var nobody = Api.Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.GetAsync("/api/ops/leads")).StatusCode);
    }

    private sealed record Counted(int Fresh);
}
