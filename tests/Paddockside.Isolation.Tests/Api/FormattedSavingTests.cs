using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Formatted text (David, 20 Dec 2026): what staff type with bold, lists and hidden links is kept, cleaned, beside the plain
/// words every limit, text message and search still uses. Whatever the browser sends is cleaned again here.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private const string Pasted = "<div><b>Great news</b> from <span style=\"color:red\">Randwick</span>.</div>"
        + "<div>Watch <a href=\"https://example.com/replay\" onclick=\"steal()\">the race replay</a>.</div><script>steal()</script>";

    private const string Clean = "<p><strong>Great news</strong> from Randwick.</p>"
        + "<p>Watch <a href=\"https://example.com/replay\" target=\"_blank\" rel=\"noopener noreferrer\">the race replay</a>.</p>";

    private const string Plain = "Great news from Randwick.\n\nWatch the race replay (https://example.com/replay).";

    private async Task<StreamItem> ItemAsync(Guid tenantId, Guid id)
    {
        await using var context = db.ContextFor(tenantId);
        return await context.StreamItems.AsNoTracking().SingleAsync(i => i.Id == id);
    }

    [Fact]
    public async Task A_formatted_update_saves_clean_html_and_plain()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var sent = await staff.PostApiAsync($"/api/horses/{seed.HorseId}/updates",
            new { key = Guid.NewGuid(), eventId = (Guid?)seed.EventId, scope = "Owners", body = "ignored when formatted", bodyHtml = Pasted });
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);

        var item = await ItemAsync(seed.TenantId, (await sent.Content.ReadFromJsonAsync<UpdateSent>())!.ItemId);
        Assert.Equal(Plain, item.Body);
        Assert.Equal(Clean, item.BodyHtml);
    }

    [Fact]
    public async Task An_update_without_bodyHtml_saves_as_before()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var sent = await staff.PostApiAsync($"/api/horses/{seed.HorseId}/updates",
            new { key = Guid.NewGuid(), eventId = (Guid?)seed.EventId, scope = "Owners", body = "She worked well <b>today</b>." });
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);

        var item = await ItemAsync(seed.TenantId, (await sent.Content.ReadFromJsonAsync<UpdateSent>())!.ItemId);
        Assert.Equal("She worked well <b>today</b>.", item.Body);
        Assert.Null(item.BodyHtml);
    }

    [Fact]
    public async Task A_formatted_update_over_4000_plain_characters_is_refused()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var path = $"/api/horses/{seed.HorseId}/updates";
        var words = new string('x', 4001);

        var formatted = await staff.PostApiAsync(path, new { key = Guid.NewGuid(), eventId = (Guid?)seed.EventId, scope = "Owners", bodyHtml = $"<p><strong>{words}</strong></p>" });
        var plain = await staff.PostApiAsync(path, new { key = Guid.NewGuid(), eventId = (Guid?)seed.EventId, scope = "Owners", body = words });

        Assert.Equal(HttpStatusCode.BadRequest, formatted.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
        Assert.Equal(await plain.Content.ReadAsStringAsync(), await formatted.Content.ReadAsStringAsync());

        // Bold and links don't count: 4,000 characters of words with formatting around them still goes.
        var fits = await staff.PostApiAsync(path, new { key = Guid.NewGuid(), eventId = (Guid?)seed.EventId, scope = "Owners", bodyHtml = $"<p><strong>{words[..4000]}</strong></p>" });
        Assert.Equal(HttpStatusCode.Created, fits.StatusCode);
    }

    [Fact]
    public async Task A_formatted_event_message_saves_clean_html_and_plain()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var sent = await staff.PostApiAsync($"/api/events/{seed.EventId}/items",
            new { audience = "Owners", scope = "Owners", channel = "Preferred", body = "", bodyHtml = Pasted });
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);

        await using var context = db.ContextFor(seed.TenantId);
        var item = await context.StreamItems.AsNoTracking().Where(i => i.EventId == seed.EventId).OrderByDescending(i => i.RecordedAt).FirstAsync();
        Assert.Equal(Plain, item.Body);
        Assert.Equal(Clean, item.BodyHtml);
    }

    [Fact]
    public async Task A_formatted_tickets_note_follows_each_owners_own_line()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        await staff.PutApiAsync($"/api/events/{seed.EventId}/tickets", new { available = 2, lines = new[] { new { partyId = seed.AnnId, given = 2 } } });
        var told = await staff.PostApiAsync($"/api/events/{seed.EventId}/tickets/confirm", new { note = "ignored", noteHtml = Pasted });
        Assert.Equal(HttpStatusCode.OK, told.StatusCode);

        await using var context = db.ContextFor(seed.TenantId);
        var message = await context.StreamItems.AsNoTracking().SingleAsync(i => i.EventId == seed.EventId && i.StepCode == "TICKETS_CONFIRM");
        Assert.StartsWith("<p>You have 2 owners tickets for ", message.BodyHtml);
        Assert.EndsWith("</p>" + Clean, message.BodyHtml);
        Assert.StartsWith("You have 2 owners tickets for ", message.Body);
        Assert.EndsWith(".\n\n" + Plain, message.Body);
    }

    private static List<string> BodyHtmls(string json)
    {
        var found = new List<string>();
        void Walk(System.Text.Json.JsonElement e)
        {
            if (e.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var p in e.EnumerateObject())
                    if (p.Name == "bodyHtml" && p.Value.ValueKind == System.Text.Json.JsonValueKind.String) found.Add(p.Value.GetString()!);
                    else Walk(p.Value);
            else if (e.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var item in e.EnumerateArray()) Walk(item);
        }
        Walk(System.Text.Json.JsonDocument.Parse(json).RootElement);
        return found;
    }

    [Fact]
    public async Task Owner_and_staff_views_return_cleaned_html()
    {
        var seed = await SeedAsync();
        await using (var context = db.ContextFor(seed.TenantId))
        {
            // Written straight to the database, past the cleaning: the screens clean it again.
            (await context.StreamItems.SingleAsync(i => i.Id == seed.MessageId)).SetFormatted("<p>Hi <strong>all</strong></p><script>steal()</script><img src=x onerror=steal()>");
            await context.SaveChangesAsync();
        }

        using var ann = await SignInAsync(seed.AnnEmail);
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var owners = await ann.GetStringAsync($"/api/my/events/{seed.EventId}");
        var staffs = await staff.GetStringAsync($"/api/events/{seed.EventId}");

        foreach (var page in new[] { owners, staffs })
        {
            Assert.Contains("<p>Hi <strong>all</strong></p>", BodyHtmls(page));
            Assert.DoesNotContain("steal", page);
        }
    }

    [Fact]
    public async Task A_formatted_mailout_saves_clean_html_and_plain()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var subject = $"Formatted {Guid.NewGuid():N}";
        var sent = await staff.PostApiAsync("/api/mailouts",
            new { subject, body = "", bodyHtml = Pasted, listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { seed.AnnId }, horseId = (Guid?)null });
        Assert.True(sent.IsSuccessStatusCode, await sent.Content.ReadAsStringAsync());

        await using var context = db.ContextFor(seed.TenantId);
        var mailout = await context.Mailouts.AsNoTracking().SingleAsync(m => m.Subject == subject);
        Assert.Equal(Plain, mailout.Body);
        Assert.Equal(Clean, mailout.BodyHtml);
    }

    private sealed record InvitationAgain(string Body, string? BodyHtml);

    [Fact]
    public async Task The_next_invitation_starts_from_the_last_ones_formatting()
    {
        // Final review: a proforma invitation sent with hidden links came back for the next round as plain words with addresses.
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var day = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var made = await (await staff.PostApiAsync("/api/social", new { title = "Formatted day", kind = "Golf", date = day })).Content.ReadFromJsonAsync<Made>();
        await staff.PostApiAsync($"/api/social/{made!.Id}/attendees", new { clientIds = new[] { seed.AnnId } });
        var sent = await staff.PostApiAsync($"/api/social/{made.Id}/invite", new
        {
            subject = "Come along", body = "x", signature = "", clientIds = new[] { seed.AnnId },
            bodyHtml = "<p>See <a href=\"https://r.test/day\">the day</a></p><script>x()</script>",
        });
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);

        var next = (await staff.GetFromJsonAsync<InvitationAgain>($"/api/social/{made.Id}/invitation"))!;
        Assert.Equal("See the day (https://r.test/day)", next.Body);
        Assert.Equal("<p>See <a href=\"https://r.test/day\" target=\"_blank\" rel=\"noopener noreferrer\">the day</a></p>", next.BodyHtml);
    }

    private sealed record Made(Guid Id);
}

public sealed partial class SupportInboxTests
{
    [Fact]
    public async Task A_formatted_support_reply_saves_clean_html_and_plain()
    {
        var from = $"sam-{Unique()}@customer.test";
        Api.SupportWriter.Answer = (_, _) => null;
        var c = await ReceiveAndSortAsync(Mail(from, "Links please"));
        var (ops, _) = await Api.SignedInOperatorAsync();

        var html = "<div>See <a href=\"https://paddockside.com.au/pricing\" onclick=\"x()\">our prices</a>.</div><img src=x onerror=alert(1)>";
        Assert.Equal(HttpStatusCode.NoContent, (await ops.PostApiAsync($"/api/ops/inbox/{c.Id}/send", new { text = "ignored", textHtml = html, seen = 1 })).StatusCode);

        var ours = (await LoadAsync(c.Id)).Messages.Single(m => m.Outgoing);
        Assert.Equal("See our prices (https://paddockside.com.au/pricing).", ours.Text);
        Assert.Equal("<p>See <a href=\"https://paddockside.com.au/pricing\" target=\"_blank\" rel=\"noopener noreferrer\">our prices</a>.</p>", ours.TextHtml);
    }
}
