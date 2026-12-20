using System.Net;
using System.Text.RegularExpressions;

namespace Paddockside.Web.Components;

/// <summary>
/// Plain wording shown in a formatted box (a saved draft, the AI's support reply, last time's invitation): paragraphs on blank
/// lines, line breaks kept, everything encoded. The same rule as the server's FormattedText.FromPlain, which the tests hold it to.
/// </summary>
public static partial class RichText
{
    public static string? FromPlain(string? plain)
    {
        if (string.IsNullOrWhiteSpace(plain)) return null;
        var paragraphs = BlankLines().Split(plain.Replace("\r\n", "\n").Trim()).Where(p => p.Trim().Length > 0)
            .Select(p => $"<p>{string.Join("<br>", p.Trim().Split('\n').Select(WebUtility.HtmlEncode))}</p>");
        return string.Concat(paragraphs);
    }

    [GeneratedRegex(@"\n[ \t]*\n")]
    private static partial Regex BlankLines();
}
