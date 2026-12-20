using Paddockside.Domain;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Sms;

namespace Paddockside.Isolation.Tests.Formatting;

/// <summary>Formatted text in the emails (David, 20 Dec 2026): bold, lists and hidden links show; the text part and texts stay plain.</summary>
public sealed class FormattedEmailTests
{
    private const string Html = "<p>See <a href=\"https://r.test\">the replay</a></p>";
    private const string Plain = "See the replay (https://r.test)";

    private static readonly Tenant Tenant = Branded();

    private static Tenant Branded()
    {
        var tenant = new Tenant("Example Bloodstock", "exbs");
        tenant.SetEmailLook("#123456", null);
        return tenant;
    }
    private static readonly Party Owner = new(Tenant.Id, "Jordan Example");
    private static readonly OwnerEmailRenderer Renderer = new();

    private static Horse Horse()
    {
        var horse = new Horse(Tenant.Id, "Faultless Miss", HorseNameKind.Registered, DateTimeOffset.UtcNow.AddYears(-1));
        horse.OpenManagementPeriod(DateTimeOffset.UtcNow.AddYears(-1));
        return horse;
    }

    private static StreamItem Update(Horse horse, string body, string? html)
    {
        var item = StreamItem.Message(horse, null, null, body, StreamItemScope.Owners, DateTimeOffset.UtcNow, "Kate");
        item.SetFormatted(html);
        return item;
    }

    private static void AssertFormatted(RenderedEmail email, string linkColour)
    {
        Assert.Contains("<a href=\"https://r.test\"", email.Html);
        Assert.Contains($"color:{linkColour}", email.Html);
        Assert.Contains(Plain, email.Text);
        Assert.DoesNotContain("<", email.Text);
    }

    private static string LinkColour => EmailPalette.For(Tenant.BrandColour).Line;

    [Fact]
    public void An_update_email_shows_formatting_and_the_text_part_is_plain()
    {
        var horse = Horse();
        AssertFormatted(Renderer.Render(Tenant, horse, null, Update(horse, Plain, Html), Owner), LinkColour);
    }

    [Fact]
    public void An_old_plain_update_email_is_unchanged()
    {
        var horse = Horse();
        var plain = Update(horse, "One\n\nTwo <three>", null);
        var email = Renderer.Render(Tenant, horse, null, plain, Owner);
        Assert.Contains("<p style=\"margin:0 0 16px;\">One</p><p style=\"margin:0 0 16px;\">Two &lt;three&gt;</p>", email.Html);
    }

    [Fact]
    public void A_mailout_email_shows_formatting_and_the_text_part_is_plain()
    {
        var mailout = new Mailout(Tenant.Id, "News", Plain, "Everyone", "Kate", DateTimeOffset.UtcNow);
        mailout.SetFormatted(Html);
        AssertFormatted(Renderer.RenderMailout(Tenant, mailout, Owner, "https://app.test/unsubscribe"), LinkColour);
    }

    [Fact]
    public void An_old_plain_mailout_email_is_unchanged()
    {
        var mailout = new Mailout(Tenant.Id, "News", "Visit https://r.test today", "Everyone", "Kate", DateTimeOffset.UtcNow);
        var email = Renderer.RenderMailout(Tenant, mailout, Owner, "https://app.test/unsubscribe");
        Assert.Contains("<a href=\"https://r.test\"", email.Html); // plain addresses still become links, as before
        Assert.Contains("Visit https://r.test today", email.Text);
    }

    [Fact]
    public void A_web_address_typed_into_a_formatted_mailout_is_still_a_link()
    {
        // Final review: the editor doesn't link a typed address, and mailouts have linked them since 3 Dec 2026.
        var mailout = new Mailout(Tenant.Id, "News", "Sign up at https://r.test/form. Or see the replay (https://r.test/replay)", "Everyone", "Kate", DateTimeOffset.UtcNow);
        mailout.SetFormatted("<p><strong>Sign up</strong> at https://r.test/form. Or see <a href=\"https://r.test/replay\">the replay</a></p>");
        var email = Renderer.RenderMailout(Tenant, mailout, Owner, "https://app.test/unsubscribe");
        Assert.Contains(">https://r.test/form</a>.", email.Html);
        Assert.Contains("<a href=\"https://r.test/form\"", email.Html);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(email.Html, "href=\"https://r.test/replay\""));
        Assert.Contains("<strong>Sign up</strong>", email.Html);
    }

    [Fact]
    public void A_mailout_answer_email_shows_formatting_and_the_text_part_is_plain()
    {
        var mailout = new Mailout(Tenant.Id, "News", "Hello", "Everyone", "Kate", DateTimeOffset.UtcNow);
        var recipient = new MailoutRecipient(mailout, Owner, RoutingToken.New(), DateTimeOffset.UtcNow);
        var inbound = new InboundMessage(Tenant.Id, "Postmark", $"t-{Guid.NewGuid()}", DateTimeOffset.UtcNow, "jordan@example.test", "Jordan",
            "news@exbs.in.paddockside.com.au", "", "Re: News", "A question", null, "[]", "x/postmark.json");
        var reply = new MailoutReply(recipient, inbound, "A question");
        var answer = new MailoutAnswer(recipient, reply, Plain, "Kate", "Kate", DateTimeOffset.UtcNow);
        answer.SetFormatted(Html);
        AssertFormatted(Renderer.RenderMailoutAnswer(Tenant, mailout, "Re: News", answer, Owner), LinkColour);
    }

    [Fact]
    public void A_support_reply_email_shows_formatting_and_the_text_part_is_plain()
    {
        var email = Renderer.RenderSupportReply("Re: Prices", Plain, Html);
        Assert.Contains("<a href=\"https://r.test\"", email.Html);
        Assert.Contains(Plain, email.Text);
        Assert.DoesNotContain("<", email.Text);

        var plain = Renderer.RenderSupportReply("Re: Prices", "Hi\n\nThanks", null);
        Assert.Equal(Renderer.RenderNotice("Re: Prices", "Hi\n\nThanks", "You're receiving this because you wrote to Paddockside.").Html, plain.Html);
    }

    [Fact]
    public void A_formatted_update_by_text_has_no_tags()
    {
        var horse = Horse();
        var item = Update(horse, Plain, Html);
        var text = SmsText.ForUpdate(Tenant.Name, horse.Name, item.Title, item.Body, "https://app.test/i/1");
        Assert.Contains("the replay (https://r.test)", text);
        Assert.DoesNotContain("<", text);
    }
}
