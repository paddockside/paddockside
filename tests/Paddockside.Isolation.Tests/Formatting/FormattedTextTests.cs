using Paddockside.Application.Messaging;

namespace Paddockside.Isolation.Tests.Formatting;

/// <summary>
/// Formatted text (David, 20 Dec 2026): staff paste proformas from Word. Bold, italic, lists, paragraphs and hidden links
/// survive; everything else Word or anyone else sends is dropped. Texts and previews get plain text with links spelt out.
/// </summary>
public sealed class FormattedTextTests
{
    /// <summary>What Word puts on the clipboard for a short proforma (trimmed from a real paste).</summary>
    private const string WordPaste = """
        <html xmlns:o="urn:schemas-microsoft-com:office:office"><head><style>p.MsoNormal{margin:0cm;font-family:"Calibri"}</style></head>
        <body lang=EN-AU><!--StartFragment-->
        <p class=MsoNormal style='margin-bottom:0cm;line-height:normal'><span style='font-size:11.0pt;font-family:"Calibri",sans-serif;mso-fareast-language:EN-AU'>Great news from <b>Randwick</b> today.<o:p></o:p></span></p>
        <p class=MsoNormal><o:p>&nbsp;</o:p></p>
        <p class=MsoListParagraphCxSpFirst style='text-indent:-18.0pt;mso-list:l0 level1 lfo1'><span style='font-family:Symbol'><span style='mso-list:Ignore'>·<span style='font:7.0pt "Times New Roman"'>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp; </span></span></span>Barrier 4<o:p></o:p></p>
        <p class=MsoListParagraphCxSpLast style='text-indent:-18.0pt;mso-list:l0 level1 lfo1'><span style='font-family:Symbol'><span style='mso-list:Ignore'>·<span style='font:7.0pt "Times New Roman"'>&nbsp;&nbsp;&nbsp;&nbsp;&nbsp; </span></span></span>Jockey booked<o:p></o:p></p>
        <p class=MsoNormal>&nbsp;</p>
        <p class=MsoNormal>Watch <a href="https://example.com/replay"><span style='color:#0563C1'>the race replay</span></a> tonight.<o:p></o:p></p>
        <!--EndFragment--></body></html>
        """;

    [Fact]
    public void Word_paste_keeps_bold_lists_and_hidden_links()
    {
        var text = FormattedText.Clean(WordPaste)!;

        Assert.Contains("<strong>Randwick</strong>", text.Html);
        Assert.Contains("<a href=\"https://example.com/replay\" target=\"_blank\" rel=\"noopener noreferrer\">the race replay</a>", text.Html);
        foreach (var junk in new[] { "style=", "class=", "o:p", "&nbsp;", "<span", "<!--", "Calibri" }) Assert.DoesNotContain(junk, text.Html);
        Assert.True(text.Html.IndexOf("Barrier 4", StringComparison.Ordinal) < text.Html.IndexOf("Jockey booked", StringComparison.Ordinal));
        Assert.Contains("the race replay (https://example.com/replay)", text.Plain);
        Assert.Equal("Great news from Randwick today.", text.Plain.Split("\n\n")[0]);
    }

    [Fact]
    public void Hostile_markup_is_removed_and_words_kept()
    {
        var text = FormattedText.Clean("""
            <p><a href="javascript:alert(1)">click</a> <a href="data:text/html,x">d</a></p><p onclick="x">hi</p>
            <img src=x onerror=alert(1)><style>p{}</style><iframe src="https://evil.test"></iframe><script>alert(2)</script>
            """)!;

        foreach (var bad in new[] { "javascript", "data:", "onclick", "<img", "<style", "<iframe", "<script", "alert" }) Assert.DoesNotContain(bad, text.Html);
        Assert.Contains("click", text.Html);
        Assert.Contains("<p>hi</p>", text.Html);
    }

    [Fact]
    public void Plain_text_follows_the_rules()
    {
        var text = FormattedText.Clean("""<p>One</p><p>Two<br>Three</p><ul><li>a</li><li>b</li></ul><ol><li>x</li><li>y</li></ol><p><a href="https://a.test">https://a.test</a> <a href="mailto:x@y.test">mail us</a></p>""")!;

        Assert.Equal("One\n\nTwo\nThree\n\n• a\n• b\n\n1. x\n2. y\n\nhttps://a.test mail us (x@y.test)", text.Plain);
    }

    [Fact]
    public void The_editors_blank_lines_become_paragraphs_and_single_breaks_stay()
    {
        // Exactly what the editor gave in the preview check: paragraphs as blank lines inside its blocks.
        var trix = "<div>Hi everyone,<br><br></div><div>She <strong>won</strong> at Randwick.<br><br>Watch the "
            + "<a href=\"https://example.com/replay\">race replay</a> now.<br>Gate 3.</div>";
        var clean = FormattedText.Clean(trix)!;
        Assert.Equal("<p>Hi everyone,</p><p>She <strong>won</strong> at Randwick.</p><p>Watch the "
            + "<a href=\"https://example.com/replay\" target=\"_blank\" rel=\"noopener noreferrer\">race replay</a> now.<br>Gate 3.</p>", clean.Html);
        Assert.Equal("Hi everyone,\n\nShe won at Randwick.\n\nWatch the race replay (https://example.com/replay) now.\nGate 3.", clean.Plain);
    }

    [Fact]
    public void Pasted_headings_quotes_and_preformatted_text_stay_separate_paragraphs()
    {
        // Final review: Word's Heading 1 arrives as h1, which isn't allowed, and ran into the next line.
        var clean = FormattedText.Clean("<h1>Race day</h1><h2>Randwick</h2><blockquote>Gates open 11</blockquote><pre>Barrier 4\nJockey booked</pre>")!;
        Assert.Equal("<p>Race day</p><p>Randwick</p><p>Gates open 11</p><p>Barrier 4<br>Jockey booked</p>", clean.Html);
        Assert.Equal("Race day\n\nRandwick\n\nGates open 11\n\nBarrier 4\nJockey booked", clean.Plain);
    }

    [Fact]
    public void Divs_and_b_i_become_paragraphs_strong_em()
    {
        var text = FormattedText.Clean("<div><b>Bold</b> and <i>it</i></div><div>Next</div>")!;

        Assert.Equal("<p><strong>Bold</strong> and <em>it</em></p><p>Next</p>", text.Html);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("<p>&nbsp;</p><div><br></div><script>x</script>")]
    public void Blank_or_empty_markup_gives_null(string? html) => Assert.Null(FormattedText.Clean(html));

    [Fact]
    public void Plain_text_becomes_paragraphs()
    {
        var text = FormattedText.FromPlain("Hi <all>\n\nLine one\nLine two");

        Assert.Equal("<p>Hi &lt;all&gt;</p><p>Line one<br>Line two</p>", text.Html);
        Assert.Equal("Hi <all>\n\nLine one\nLine two", text.Plain);
    }

    [Fact]
    public void For_email_styles_links_and_lists()
    {
        var html = FormattedText.ForEmail("<p><a href=\"https://a.test\">x</a></p><ul><li>y</li></ul>", "#123456", "margin:0 0 16px;");

        Assert.Contains("color:#123456", html);
        Assert.Contains("padding-left:24px", html);
        Assert.Contains("<p style=\"margin:0 0 16px;\">", html);
        Assert.Contains("href=\"https://a.test\"", html);
    }
}
