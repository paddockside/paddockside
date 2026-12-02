using Paddockside.Domain;
using Paddockside.Infrastructure.Email;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>A web address in a mailout's words is a link in the email (David, 3 Dec 2026: a Google Doc for a list).</summary>
public sealed class MailoutLinkTests
{
    [Fact]
    public void A_web_address_in_a_mailout_becomes_a_link_and_nothing_else_does()
    {
        var tenant = new Tenant("Example Bloodstock", "exbs");
        var owner = new Party(tenant.Id, "Jordan Example");
        var mailout = new Mailout(tenant.Id, "Syndicate papers",
            "Please read the papers here: https://docs.google.com/document/d/abc123/edit?usp=sharing.\n" +
            "Not a link: javascript:alert(1) or <b>bold</b>, and \"https://x.test/\"onclick=bad\". Also (https://y.test/page) and \"https://z.test/a\".", "Everyone", "kate@example.test", DateTimeOffset.UtcNow);

        var email = new OwnerEmailRenderer().RenderMailout(tenant, mailout, owner, "https://app.example.test/unsubscribe");
        Assert.Contains("<a href=\"https://docs.google.com/document/d/abc123/edit?usp=sharing\"", email.Html);
        Assert.Contains("edit?usp=sharing</a>.", email.Html); // the full stop stays outside the link
        Assert.DoesNotContain("href=\"javascript", email.Html);
        Assert.Contains("&lt;b&gt;bold&lt;/b&gt;", email.Html);
        Assert.DoesNotContain(" onclick=", email.Html);
        Assert.DoesNotContain("href=\"https://x.test", email.Html); // hard against other words: left as text
        Assert.Contains("<a href=\"https://y.test/page\"", email.Html);
        Assert.Contains("https://z.test/a</a>&quot;.", email.Html);
        Assert.Contains("https://docs.google.com/document/d/abc123/edit?usp=sharing", email.Text);
    }
}
