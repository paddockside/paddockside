using static Paddockside.Domain.Tests.Stable;

namespace Paddockside.Domain.Tests;

/// <summary>Formatted text (David, 20 Dec 2026): messages keep their plain words and may carry a cleaned formatted copy beside them.</summary>
public sealed class FormattedFieldTests
{
    [Fact]
    public void A_stream_item_stores_its_formatted_copy_and_blank_clears_it()
    {
        var s = new Stable();
        var message = StreamItem.Message(s.Horse, null, null, "See the replay (https://r.test)", StreamItemScope.Owners, On(2026, 12, 20), "Kate");
        Assert.Null(message.BodyHtml);

        message.SetFormatted("<p>See <a href=\"https://r.test\">the replay</a></p>");
        Assert.Equal("<p>See <a href=\"https://r.test\">the replay</a></p>", message.BodyHtml);

        message.SetFormatted(" ");
        Assert.Null(message.BodyHtml);
    }

    [Fact]
    public void A_mailout_stores_its_formatted_copy_within_the_limit()
    {
        var s = new Stable();
        var mailout = new Mailout(s.Tenant.Id, "Christmas", "Merry Christmas", "Everyone", "Kate", On(2026, 12, 20));

        mailout.SetFormatted("<p><strong>Merry</strong> Christmas</p>");
        Assert.Equal("<p><strong>Merry</strong> Christmas</p>", mailout.BodyHtml);

        Assert.Throws<DomainException>(() => mailout.SetFormatted("<p>" + new string('x', Mailout.HtmlLength) + "</p>"));
    }
}
