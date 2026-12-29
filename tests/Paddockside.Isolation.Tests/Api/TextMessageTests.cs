using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Api.Webhooks;
using Paddockside.Domain;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Sms;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Texts out and in (messaging-channels.md §4): a short text with a sign-in link per owner, Twilio's delivery
/// reports, replies threaded under the message they answer, STOP and START, and webhooks refused unless Twilio
/// signed them. Shares the sign-in tests' seed: Bel Esprit, owned by Ann (who has a mobile) and Bob (who has not).
/// </summary>
public sealed partial class OwnerSignInTests
{
    [Fact]
    public async Task An_owner_who_wants_results_by_text_gets_one_and_can_reply_to_it()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var posted = await (await staff.PostApiAsync($"/api/events/{seed.EventId}/items",
            new { audience = "Owners", scope = "Owners", step = "Result", channel = "Preferred", namedParties = (Guid[]?)null, body = "Second, beaten a nose. Rode her well." })).Content.ReadFromJsonAsync<Sent>();
        Assert.Equal(3, posted!.Recipients); // Ann by email and text (results default to both), Bob by email

        await DispatchTextsAsync();
        var text = Api.Texts.Sent.Last(t => t.To == Mobile(seed));
        Assert.StartsWith($"{seed.TenantName}: Bel Esprit.", text.Body);
        Assert.Contains("Second, beaten a nose.", text.Body);
        Assert.Matches(@"Open: https://portal\.test/my/link#[A-Za-z0-9_-]{40,} or reply to this text\.$", text.Body);
        Assert.Equal($"{ApiFactory.PortalBaseUrl}/api/webhooks/twilio/status", text.StatusCallback);

        // Twilio reports it delivered.
        Assert.Equal(HttpStatusCode.OK, (await TwilioAsync(TwilioWebhooks.StatusPath, new() { ["MessageSid"] = text.Id, ["MessageStatus"] = "delivered" })).StatusCode);
        Assert.Contains("\"Delivered\"", await staff.GetStringAsync($"/api/events/{seed.EventId}"));

        // Ann texts back: it threads under the result, from her, by SMS.
        var reply = await TwilioAsync(TwilioWebhooks.IncomingPath, new() { ["From"] = Mobile(seed), ["To"] = "+61400000000", ["Body"] = "Great run! Is she ok?", ["MessageSid"] = $"SM{Guid.NewGuid():N}" });
        Assert.Equal("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response/>", await reply.Content.ReadAsStringAsync());
        var page = await staff.GetStringAsync($"/api/events/{seed.EventId}");
        Assert.Contains("Great run! Is she ok?", page);
        Assert.Contains("\"SMS\"", page);

        // The link in the text signs her in by her mobile and opens the result.
        using var phone = Api.Browser();
        var token = Regex.Match(text.Body, "#(?<t>[A-Za-z0-9_-]{40,})").Groups["t"].Value;
        var redeemed = await phone.PostApiAsync("/api/client-auth/link", new { token });
        Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
        Assert.Equal(Mobile(seed), (await phone.GetFromJsonAsync<Session>("/api/my/session"))!.Mobile);
    }

    private Task<HttpResponseMessage> TextInAsync(Seed seed, string body) =>
        TwilioAsync(TwilioWebhooks.IncomingPath, new() { ["From"] = Mobile(seed), ["To"] = "+61400000000", ["Body"] = body, ["MessageSid"] = $"SM{Guid.NewGuid():N}" });

    private static async Task<Sent> PostResultAsync(HttpClient staff, Seed seed, string channel = "Preferred") =>
        (await (await staff.PostApiAsync($"/api/events/{seed.EventId}/items",
            new { audience = "Owners", scope = "Owners", step = "Result", channel, namedParties = (Guid[]?)null, body = "Won by two." })).Content.ReadFromJsonAsync<Sent>())!;

    private async Task<List<Delivery>> AnnsAsync(Seed seed, Guid itemId)
    {
        await using var context = db.ContextFor(seed.TenantId);
        return await context.Deliveries.Where(d => d.StreamItemId == itemId && d.PartyId == seed.AnnId).ToListAsync();
    }

    [Fact]
    public async Task Stop_ends_every_text_and_start_brings_them_back()
    {
        var seed = await SeedAsync();
        var stop = await (await TextInAsync(seed, "stop")).Content.ReadAsStringAsync();
        Assert.Contains("get any more texts", stop);
        Assert.DoesNotContain("still come", stop);

        using var ann = await SignInAsync(seed.AnnEmail);
        var page = (await ann.GetFromJsonAsync<Choices>("/api/my/notifications"))!;
        Assert.All(page.Categories, c => Assert.Equal("unavailable", c.Text));
        Assert.True(page.TextsStopped);

        Assert.Contains("back on", await (await TextInAsync(seed, "START")).Content.ReadAsStringAsync());
        page = (await ann.GetFromJsonAsync<Choices>("/api/my/notifications"))!;
        Assert.False(page.TextsStopped);
        Assert.Equal("on", page.Categories.Single(c => c.Code == "results").Text);
    }

    [Fact]
    public async Task After_stop_a_result_comes_by_email_even_to_an_owner_who_chose_texts_only()
    {
        var seed = await SeedAsync();
        using var ann = await SignInAsync(seed.AnnEmail);
        Assert.Equal(HttpStatusCode.NoContent, (await ann.PutApiAsync("/api/my/notifications", new { category = "results", channel = "Email", enabled = false })).StatusCode);
        await TextInAsync(seed, "STOP");

        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var posted = await PostResultAsync(staff, seed);
        Assert.Equal(DeliveryChannel.Email, Assert.Single(await AnnsAsync(seed, posted.Id)).Channel);
    }

    [Fact]
    public async Task A_result_queued_as_a_text_before_stop_goes_by_email_instead()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var posted = await PostResultAsync(staff, seed, "Sms");
        await TextInAsync(seed, "STOP");
        await DispatchTextsAsync();

        Assert.DoesNotContain(Api.Texts.Sent, t => t.To == Mobile(seed));
        var anns = await AnnsAsync(seed, posted.Id);
        Assert.Equal(DeliveryStatus.Suppressed, anns.Single(d => d.Channel == DeliveryChannel.Sms).Status);
        Assert.NotNull(anns.Single(d => d.Channel == DeliveryChannel.Email).RoutingAddressId);
    }

    [Fact]
    public async Task A_text_Twilio_refuses_because_they_stopped_goes_by_email_instead()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var posted = await PostResultAsync(staff, seed, "Sms");
        Api.Texts.Stopped.Add(Mobile(seed));
        await DispatchTextsAsync();

        var anns = await AnnsAsync(seed, posted.Id);
        Assert.Equal(DeliveryStatus.Suppressed, anns.Single(d => d.Channel == DeliveryChannel.Sms).Status);
        Assert.Single(anns, d => d.Channel == DeliveryChannel.Email);
    }

    [Fact]
    public async Task A_text_Twilio_later_reports_blocked_goes_by_email_and_no_more_texts_are_tried()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var posted = await PostResultAsync(staff, seed, "Sms");
        await DispatchTextsAsync();
        var text = Api.Texts.Sent.Last(t => t.To == Mobile(seed));
        for (var i = 0; i < 2; i++) // Twilio can report twice: still one email
            await TwilioAsync(TwilioWebhooks.StatusPath, new() { ["MessageSid"] = text.Id, ["MessageStatus"] = "failed", ["ErrorCode"] = "21610" });

        Assert.Single(await AnnsAsync(seed, posted.Id), d => d.Channel == DeliveryChannel.Email);
        var next = await PostResultAsync(staff, seed);
        Assert.Equal(DeliveryChannel.Email, Assert.Single(await AnnsAsync(seed, next.Id)).Channel);
    }

    private sealed class TwilioRefuses(int code) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent($$"""{"code":{{code}},"message":"Refused","status":400}""") });
    }

    [Theory]
    [InlineData(21610, true)] // texted STOP
    [InlineData(21211, false)] // not a valid number
    public async Task Twilio_refusing_a_stopped_number_is_told_apart_from_other_refusals(int code, bool stopped)
    {
        using var http = new HttpClient(new TwilioRefuses(code)) { BaseAddress = new Uri("https://twilio.test/") };
        var options = Microsoft.Extensions.Options.Options.Create(new Paddockside.Application.Messaging.TwilioOptions { AccountSid = "ACtest", AuthToken = "test", FromNumber = "+61400000000" });
        var sender = new TwilioSmsSender(http, options, Microsoft.Extensions.Logging.Abstractions.NullLogger<TwilioSmsSender>.Instance);

        var result = await sender.SendAsync("+61491570110", "Hello", CancellationToken.None);
        Assert.Equal((false, stopped), (result.Accepted, result.Stopped));
    }

    [Fact]
    public async Task After_stop_email_stays_on_for_important_news_and_texts_need_start()
    {
        var seed = await SeedAsync();
        await TextInAsync(seed, "STOP");
        using var ann = await SignInAsync(seed.AnnEmail);
        Assert.Equal(HttpStatusCode.Conflict, (await ann.PutApiAsync("/api/my/notifications", new { category = "results", channel = "Email", enabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.PutApiAsync("/api/my/notifications", new { category = "entries", channel = "Text", enabled = true })).StatusCode);
    }

    [Fact]
    public async Task A_text_with_nothing_recent_to_answer_waits_in_the_pending_queue()
    {
        var seed = await SeedAsync();
        await TwilioAsync(TwilioWebhooks.IncomingPath, new() { ["From"] = Mobile(seed), ["To"] = "+61400000000", ["Body"] = "Any news on the mare?", ["MessageSid"] = $"SM{Guid.NewGuid():N}" });

        await using var context = db.ContextFor(seed.TenantId);
        var pending = await context.InboundMessages.SingleAsync(m => m.Provider == "Twilio" && m.TextBody == "Any news on the mare?");
        Assert.Equal((InboundState.Pending, "Sms", seed.AnnId), (pending.State, pending.Channel, pending.PartyId));
    }

    [Fact]
    public async Task Twilio_webhooks_must_be_signed()
    {
        using var anyone = Api.Browser();
        var forged = new FormUrlEncodedContent(new Dictionary<string, string> { ["From"] = "+61491570110", ["Body"] = "STOP", ["MessageSid"] = "SMforged" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await anyone.PostAsync(TwilioWebhooks.IncomingPath, forged)).StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Post, TwilioWebhooks.StatusPath)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["MessageSid"] = "SMx", ["MessageStatus"] = "delivered" }),
        };
        request.Headers.Add("X-Twilio-Signature", "not-the-signature");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anyone.SendAsync(request)).StatusCode);
    }

    [Fact]
    public void Texts_stay_within_three_segments_and_keep_the_link()
    {
        const string link = "https://app.paddockside.com.au/my/link#abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";
        var longBody = string.Join(' ', Enumerable.Repeat("She worked beautifully on the grass this morning and pulled up well.", 20));
        var text = SmsText.ForUpdate("Laurel Oak Bloodstock", "Faultless Miss", "Trackwork", longBody, link);
        Assert.True(SmsText.Segments(text) <= SmsText.MaxSegments, $"{SmsText.Segments(text)} segments");
        Assert.EndsWith($"Open: {link} or reply to this text.", text);
        Assert.Contains("...", text);

        // Curly quotes from a word processor are made plain, so the text stays in the cheaper GSM alphabet.
        var plain = SmsText.ForUpdate("Laurel Oak", "Faultless Miss", null, "She’s “ready” – we think.", link);
        Assert.Contains("She's \"ready\" - we think.", plain);
        Assert.Equal(1, SmsText.Segments("short"));
    }

    [Theory]
    [InlineData("2026-10-14T10:30:00+11:00", false)] // mid-morning
    [InlineData("2026-10-14T21:30:00+11:00", true)]  // after nine at night
    [InlineData("2026-10-14T06:59:00+11:00", true)]  // before seven
    public void Quiet_hours_are_nine_to_seven_Sydney_time(string at, bool quiet)
    {
        Assert.Equal(quiet, SmsDispatcher.IsQuiet(DateTimeOffset.Parse(at)));
        if (quiet) Assert.Equal(7, TimeZoneInfo.ConvertTime(SmsDispatcher.QuietEnds(DateTimeOffset.Parse(at)), SmsDispatcher.Sydney).Hour);
    }

    private sealed record TallyOwner(Guid PartyId, string Name, string? Answer, string? How);

    private sealed record Tally(string Question, string Summary, List<TallyOwner> Owners);

    private sealed record StaffItem(Guid Id, string Body, List<Reply> Replies, Tally? Prompt);

    private sealed record StaffPage(List<StaffItem> Items, Dictionary<string, PromptAsk> StepPrompts);

    private sealed record PromptAsk(string Kind, string Question, int? Max);

    private sealed record OwnerQuestion(string Question, List<string> Answers, string? Mine);

    private sealed record QuestionItem(Guid Id, string Body, List<Reply> Replies, OwnerQuestion? Prompt);

    private sealed record QuestionPage(List<QuestionItem> Items);

    [Fact]
    public async Task Owners_answer_a_question_with_buttons_and_staff_see_the_tally()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);

        // The tickets step suggests its own question.
        var suggested = (await staff.GetFromJsonAsync<StaffPage>($"/api/events/{seed.EventId}"))!.StepPrompts["Owners tickets"];
        Assert.Equal(("Count", 10), (suggested.Kind, suggested.Max));

        var posted = (await (await staff.PostApiAsync($"/api/events/{seed.EventId}/items", new
        {
            audience = "Owners", scope = "Owners", step = "Owners tickets", channel = "Preferred", namedParties = (Guid[]?)null,
            body = "The club has given us 8 owners tickets.", prompt = new { kind = "Count", question = "How many owners tickets would you like?", max = 6 },
        })).Content.ReadFromJsonAsync<Sent>())!;
        await DispatchAsync();
        var email = Api.Emails.Sent.Last(e => e.Email.ToAddress == seed.AnnEmail && e.Email.Metadata.ContainsKey("deliveryId")).Email;
        Assert.Contains("How many owners tickets would you like?", email.TextBody);
        Assert.Contains("Reply with a number from 0 to 6", email.TextBody);

        // Ann taps 2, then changes her mind to 3: her answer is the latest, and both show as her replies.
        using var ann = await SignInAsync(seed.AnnEmail);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.PostApiAsync($"/api/my/items/{posted.Id}/answer", new { value = "7" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.PostApiAsync($"/api/my/items/{seed.NoteId}/answer", new { value = "1" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ann.PostApiAsync($"/api/my/items/{posted.Id}/answer", new { value = "2" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ann.PostApiAsync($"/api/my/items/{posted.Id}/answer", new { value = "3" })).StatusCode);
        var mine = (await ann.GetFromJsonAsync<QuestionPage>($"/api/my/events/{seed.EventId}"))!.Items.Single(i => i.Id == posted.Id);
        Assert.Equal(("3", 7), (mine.Prompt!.Mine, mine.Prompt.Answers.Count));
        Assert.Equal(["My answer: 2", "Changed my answer to 3"], mine.Replies.Select(r => r.Body));

        // Bob rang instead: staff set his answer.
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PostApiAsync($"/api/events/{seed.EventId}/items/{posted.Id}/answers", new { partyId = seed.BobId, value = "1" })).StatusCode);

        var staffItem = (await staff.GetFromJsonAsync<StaffPage>($"/api/events/{seed.EventId}"))!.Items.Single(i => i.Id == posted.Id);
        Assert.All(staffItem.Replies.Where(r => r.Author == "Ann Owner"), r => Assert.Equal("Answered 3 tickets", r.Answer)); // her latest answer, under her replies
        var tally = staffItem.Prompt!;
        Assert.Equal("4 asked for by 2 owners · everyone has answered", tally.Summary);
        Assert.Contains(tally.Owners, o => o.Name == "Ann Owner" && o.Answer == "3" && o.How == "in the portal");
        Assert.Contains(tally.Owners, o => o.Name == "Bob Owner" && o.Answer == "1" && o.How!.StartsWith("set by", StringComparison.Ordinal));

        // A viewer can't change answers.
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostApiAsync($"/api/events/{seed.EventId}/items/{posted.Id}/answers", new { partyId = seed.BobId, value = "2" })).StatusCode);
    }

    [Fact]
    public async Task A_text_reply_in_words_is_counted_as_the_answer()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var posted = (await (await staff.PostApiAsync($"/api/events/{seed.EventId}/items", new
        {
            audience = "Owners", scope = "Owners", step = "Result", channel = "Preferred", namedParties = (Guid[]?)null,
            body = "", prompt = new { kind = "YesNo", question = "Will you come to the presentation?" }, // the question alone is the message
        })).Content.ReadFromJsonAsync<Sent>())!;
        await DispatchTextsAsync();
        Assert.Contains("Will you come to the presentation? Reply with your answer", Api.Texts.Sent.Last(t => t.To == Mobile(seed)).Body);

        await TwilioAsync(TwilioWebhooks.IncomingPath, new() { ["From"] = Mobile(seed), ["To"] = "+61400000000", ["Body"] = "Yes, count me in!", ["MessageSid"] = $"SM{Guid.NewGuid():N}" });

        var tally = (await staff.GetFromJsonAsync<StaffPage>($"/api/events/{seed.EventId}"))!.Items.Single(i => i.Id == posted.Id).Prompt!;
        Assert.Contains(tally.Owners, o => o.Name == "Ann Owner" && o.Answer == "Yes" && o.How == "read from their reply");
        Assert.StartsWith("Yes 1 · No 0 · 1 not answered yet", tally.Summary);
    }

    private sealed record TicketLine(Guid PartyId, string Name, bool IsHouse, int? Asked, int Given, int? Confirmed);

    private sealed record TicketsView(int? Available, List<TicketLine> Lines, string Summary, int ToTell);

    private sealed record TicketsTold(int Told);

    private sealed record EventTickets(string? Tickets);

    [Fact]
    public async Task Owners_tickets_are_allocated_and_each_owner_is_told_their_number()
    {
        var seed = await SeedAsync();
        Guid houseId;
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var tenant = await context.Tenants.SingleAsync();
            var horse = await context.Horses.Include(h => h.ManagementPeriods).Include(h => h.Interests).SingleAsync();
            var house = new Party(tenant.Id, "House share", PartyKind.Organisation);
            context.Add(house);
            // The house takes a tenth of the horse from Bob's half: a horse is never more than 100%.
            var bob = await context.Parties.SingleAsync(p => p.Id == seed.BobId);
            var bobs = horse.Interests.Single(i => i.PartyId == seed.BobId && i.IsActive);
            horse.TransferInterest(bobs.Id, DateTimeOffset.UtcNow.AddDays(-1), [(bob, 400), (house, 100)]);
            tenant.SetHouseParty(house);
            await context.SaveChangesAsync();
            houseId = house.Id;
        }

        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var question = (await (await staff.PostApiAsync($"/api/events/{seed.EventId}/items", new
        {
            audience = "Owners", scope = "Owners", step = "Owners tickets", channel = "Preferred", namedParties = (Guid[]?)null,
            body = "The club has given us 4 owners tickets.", prompt = new { kind = "Count", question = "How many owners tickets would you like?", max = 6 },
        })).Content.ReadFromJsonAsync<Sent>())!;
        Assert.Equal(2, question.Recipients); // Ann and Bob by email; never the house share

        using var ann = await SignInAsync(seed.AnnEmail);
        await ann.PostApiAsync($"/api/my/items/{question.Id}/answer", new { value = "2" });
        await staff.PostApiAsync($"/api/events/{seed.EventId}/items/{question.Id}/answers", new { partyId = seed.BobId, value = "3" });

        var view = (await staff.GetFromJsonAsync<TicketsView>($"/api/events/{seed.EventId}/tickets"))!;
        Assert.Equal([("Ann Owner", (int?)2), ("Bob Owner", 3), ("House share", null)], view.Lines.Select(l => (l.Name, l.Asked)));
        Assert.True(view.Lines.Single(l => l.Name == "House share").IsHouse);

        // Ann 2, Bob 1, the house 1: all four given; the two owners are told.
        var saved = await staff.PutApiAsync($"/api/events/{seed.EventId}/tickets", new
        {
            available = 4,
            lines = new[] { new { partyId = seed.AnnId, given = 2 }, new { partyId = seed.BobId, given = 1 }, new { partyId = houseId, given = 1 } },
        });
        Assert.Equal("4 available · 5 asked for · 4 given · all given", (await saved.Content.ReadFromJsonAsync<TicketsView>())!.Summary);
        Assert.Equal(2, (await (await staff.PostApiAsync($"/api/events/{seed.EventId}/tickets/confirm", new { note = "Gate 3 by 12:30." })).Content.ReadFromJsonAsync<TicketsTold>())!.Told);

        // Each sees only their own message.
        var annPage = await ann.GetStringAsync($"/api/my/events/{seed.EventId}");
        Assert.Contains("You have 2 owners tickets for Caulfield, Saturday", annPage);
        Assert.Contains("Gate 3 by 12:30.", annPage);
        Assert.DoesNotContain("You have 1 owners ticket", annPage);
        Assert.Equal("4 available · 5 asked for · 4 given · all given", (await staff.GetFromJsonAsync<EventTickets>($"/api/events/{seed.EventId}"))!.Tickets);

        // Nothing changed: nobody to tell. Too many given: refused.
        Assert.Equal(0, (await (await staff.PostApiAsync($"/api/events/{seed.EventId}/tickets/confirm", new { note = (string?)null })).Content.ReadFromJsonAsync<TicketsTold>())!.Told);
        await staff.PutApiAsync($"/api/events/{seed.EventId}/tickets", new
        {
            available = 3,
            lines = new[] { new { partyId = seed.AnnId, given = 2 }, new { partyId = seed.BobId, given = 2 }, new { partyId = houseId, given = 1 } },
        });
        Assert.Equal(HttpStatusCode.Conflict, (await staff.PostApiAsync($"/api/events/{seed.EventId}/tickets/confirm", new { note = (string?)null })).StatusCode);

        // Viewers look but don't change.
        using var viewer = await Api.SignedInAsync(seed.TenantId, MemberRole.Viewer);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/events/{seed.EventId}/tickets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostApiAsync($"/api/events/{seed.EventId}/tickets/confirm", new { note = (string?)null })).StatusCode);
    }

    private async Task DispatchTextsAsync()
    {
        await using var scope = Api.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SmsDispatcher>().DispatchAsync(CancellationToken.None);
    }

    /// <summary>Calls a Twilio webhook the way Twilio does: a form, signed with the account's auth token.</summary>
    private async Task<HttpResponseMessage> TwilioAsync(string path, Dictionary<string, string> form)
    {
        using var client = Api.Browser();
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Twilio-Signature", TwilioSignature.Compute(ApiFactory.TwilioAuthToken, $"{ApiFactory.PortalBaseUrl}{path}", form));
        return await client.SendAsync(request);
    }
}
