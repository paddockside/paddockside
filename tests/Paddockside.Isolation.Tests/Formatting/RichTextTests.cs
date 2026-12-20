using Paddockside.Application.Messaging;
using Paddockside.Web.Components;

namespace Paddockside.Isolation.Tests.Formatting;

/// <summary>The app turns plain wording (a saved draft, the AI's reply) into formatting by the same rule as the server.</summary>
public sealed class RichTextTests
{
    [Theory]
    [InlineData("Hi <all>\n\nLine one\nLine two")]
    [InlineData("  One  \r\n\r\n\r\nTwo & three  ")]
    [InlineData("Single")]
    public void Plain_wording_becomes_the_same_paragraphs_as_on_the_server(string plain) =>
        Assert.Equal(FormattedText.FromPlain(plain).Html, RichText.FromPlain(plain));

    [Fact]
    public void Nothing_becomes_nothing() => Assert.Null(RichText.FromPlain("  \n "));
}
