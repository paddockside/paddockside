using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;

namespace Paddockside.Application.Messaging;

/// <summary>
/// A staff message with formatting (David, 20 Dec 2026: Word proformas with hidden links). <see cref="Html"/> is the cleaned,
/// allowed set only: paragraphs, line breaks, bold, italic, lists and links to web pages and email addresses. <see cref="Plain"/>
/// is the same words for everything that can't show formatting (texts, previews, search, the AI), links spelt out.
/// The browser is never trusted: whatever arrives goes through <see cref="Clean"/>.
/// </summary>
public sealed partial record FormattedText(string Html, string Plain)
{
    private static readonly string[] Schemes = ["https://", "http://", "mailto:"];

    /// <summary>Elements removed with everything inside them, not just unwrapped.</summary>
    private const string Dropped = "head, title, style, script, noscript, template, iframe, object, embed, svg, math, xml, img, video, audio, canvas, form, input, button, select, textarea";

    private static readonly HtmlSanitizer Sanitizer = new(new HtmlSanitizerOptions
    {
        AllowedTags = new HashSet<string>(["p", "br", "strong", "em", "ul", "ol", "li", "a"], StringComparer.OrdinalIgnoreCase),
        AllowedAttributes = new HashSet<string>(["href"], StringComparer.OrdinalIgnoreCase),
        UriAttributes = new HashSet<string>(["href"], StringComparer.OrdinalIgnoreCase),
        AllowedSchemes = new HashSet<string>(["http", "https", "mailto"], StringComparer.OrdinalIgnoreCase),
        AllowedCssProperties = new HashSet<string>(),
    })
    {
        KeepChildNodes = true,
    };

    private static readonly HtmlParser Parser = new();

    /// <summary>The allowed formatting and its plain words; null when nothing is left (blank, or only junk).</summary>
    public static FormattedText? Clean(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        // First pass: drop what must go with its contents, and give Word's and Trix's markup the names we allow.
        var first = Parser.ParseDocument(html);
        foreach (var gone in first.QuerySelectorAll(Dropped).ToList()) gone.Remove();
        foreach (var comment in first.Descendants<IComment>().ToList()) comment.RemoveFromParent();
        Rename(first, "b", "strong");
        Rename(first, "i", "em");
        Rename(first, "div", "p");
        // Pasted headings, quotes and preformatted text aren't allowed but are paragraphs of their own (Word's Heading 1 is h1).
        foreach (var pre in first.QuerySelectorAll("pre"))
            foreach (var text in pre.Descendants<IText>().Where(t => t.Data.Contains('\n')).ToList())
            {
                var lines = text.Data.Replace("\r\n", "\n").Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (i > 0) text.Parent!.InsertBefore(first.CreateElement("br"), text);
                    text.Parent!.InsertBefore(first.CreateTextNode(lines[i]), text);
                }
                text.RemoveFromParent();
            }
        foreach (var block in new[] { "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre" }) Rename(first, block, "p");
        var body = first.Body?.InnerHtml ?? "";

        // The allow-list, then tidy what it leaves.
        var document = Parser.ParseDocument($"<body>{Sanitizer.Sanitize(body)}</body>");
        var root = document.Body!;
        foreach (var link in root.QuerySelectorAll("a").ToList())
        {
            var href = link.GetAttribute("href")?.Trim() ?? "";
            if (!Schemes.Any(s => href.StartsWith(s, StringComparison.OrdinalIgnoreCase))) Unwrap(link);
            else
            {
                link.SetAttribute("target", "_blank");
                link.SetAttribute("rel", "noopener noreferrer");
            }
        }
        foreach (var text in root.Descendants<IText>().ToList())
            text.Data = Spaces().Replace(text.Data.Replace('\u00A0', ' '), " ");
        WrapLooseText(document, root);
        foreach (var paragraph in root.QuerySelectorAll("p").ToList()) SplitOnDoubleBreaks(document, paragraph);
        foreach (var paragraph in root.QuerySelectorAll("p, li").ToList()) Trim(paragraph);
        foreach (var empty in root.QuerySelectorAll("p, li, strong, em").Where(e => e.TextContent.Trim().Length == 0).ToList()) empty.Remove();
        foreach (var list in root.QuerySelectorAll("ul, ol").Where(l => l.Children.Length == 0).ToList()) list.Remove();
        foreach (var stray in root.ChildNodes.OfType<IText>().Where(t => t.Data.Trim().Length == 0).ToList()) stray.RemoveFromParent();
        foreach (var stray in root.Children.Where(e => e.LocalName == "br").ToList()) stray.Remove();

        var clean = root.InnerHtml.Trim();
        return clean.Length == 0 ? null : new FormattedText(clean, PlainOf(root));
    }

    /// <summary>Plain text as formatting: paragraphs on blank lines, line breaks kept, everything encoded.</summary>
    public static FormattedText FromPlain(string plain)
    {
        var paragraphs = BlankLines().Split(plain.Replace("\r\n", "\n").Trim()).Where(p => p.Trim().Length > 0)
            .Select(p => $"<p>{string.Join("<br>", p.Trim().Split('\n').Select(WebUtility.HtmlEncode))}</p>");
        var html = string.Concat(paragraphs);
        var root = Parser.ParseDocument($"<body>{html}</body>").Body!;
        return new FormattedText(html, PlainOf(root));
    }

    /// <summary>Cleaned formatting with an email's inline styles: paragraph spacing, list indents, links in the business's colour.</summary>
    public static string ForEmail(string html, string linkColour, string paragraphStyle, bool linkAddresses = false)
    {
        if (Clean(html) is not { } clean) return "";
        var document = Parser.ParseDocument($"<body>{clean.Html}</body>");
        var root = document.Body!;
        if (linkAddresses) LinkAddresses(document, root);
        foreach (var p in root.QuerySelectorAll("p")) p.SetAttribute("style", paragraphStyle);
        foreach (var list in root.QuerySelectorAll("ul, ol")) list.SetAttribute("style", "margin:0 0 16px;padding-left:24px;");
        foreach (var item in root.QuerySelectorAll("li")) item.SetAttribute("style", "margin:0 0 4px;");
        foreach (var link in root.QuerySelectorAll("a")) link.SetAttribute("style", $"color:{linkColour};text-decoration:underline;word-break:break-word;");
        return root.InnerHtml;
    }

    /// <summary>A web address typed or pasted as words (https://…) becomes a link, as plain mailouts have since 3 Dec 2026; a punctuation mark after it stays outside.</summary>
    private static void LinkAddresses(IDocument document, IElement root)
    {
        foreach (var text in root.Descendants<IText>().Where(t => t.ParentElement?.Closest("a") is null).ToList())
        {
            var matches = WebAddress().Matches(text.Data);
            if (matches.Count == 0) continue;
            var at = 0;
            foreach (System.Text.RegularExpressions.Match m in matches)
            {
                text.Parent!.InsertBefore(document.CreateTextNode(text.Data[at..m.Index]), text);
                var link = document.CreateElement("a");
                link.SetAttribute("href", m.Value);
                link.SetAttribute("target", "_blank");
                link.SetAttribute("rel", "noopener noreferrer");
                link.TextContent = m.Value;
                text.Parent!.InsertBefore(link, text);
                at = m.Index + m.Length;
            }
            text.Parent!.InsertBefore(document.CreateTextNode(text.Data[at..]), text);
            text.RemoveFromParent();
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"https?://[^\s<>""]+?(?=[.,;:!?)\]""']*(?:\s|$))", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex WebAddress();

    private static void Rename(IDocument document, string from, string to)
    {
        foreach (var old in document.QuerySelectorAll(from).ToList())
        {
            var renamed = document.CreateElement(to);
            while (old.FirstChild is { } child) renamed.AppendChild(child);
            old.Replace(renamed);
        }
    }

    private static void Unwrap(IElement element)
    {
        while (element.FirstChild is { } child) element.Parent!.InsertBefore(child, element);
        element.Remove();
    }

    /// <summary>Words and inline formatting sitting straight in the body go into paragraphs of their own.</summary>
    private static void WrapLooseText(IDocument document, IElement root)
    {
        IElement? open = null;
        foreach (var node in root.ChildNodes.ToList())
        {
            var block = node is IElement { LocalName: "p" or "ul" or "ol" };
            if (block) { open = null; continue; }
            if (node is IText { Data: var data } && data.Trim().Length == 0 && open is null) continue;
            if (open is null)
            {
                open = document.CreateElement("p");
                root.InsertBefore(open, node);
            }
            open.AppendChild(node);
        }
    }

    /// <summary>Trix and Word mark a new paragraph with two line breaks: make them paragraphs.</summary>
    private static void SplitOnDoubleBreaks(IDocument document, IElement paragraph)
    {
        var current = document.CreateElement("p");
        var parts = new List<IElement> { current };
        var nodes = paragraph.ChildNodes.ToList();
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is IElement { LocalName: "br" } && NextBreak(nodes, i) is { } next)
            {
                i = next;
                while (i + 1 < nodes.Count && (nodes[i + 1] is IElement { LocalName: "br" } || nodes[i + 1] is IText { Data: var d } && d.Trim().Length == 0)) i++;
                current = document.CreateElement("p");
                parts.Add(current);
                continue;
            }
            current.AppendChild(nodes[i]);
        }
        if (parts.Count == 1) { foreach (var node in current.ChildNodes.ToList()) paragraph.AppendChild(node); return; }
        foreach (var part in parts) paragraph.Parent!.InsertBefore(part, paragraph);
        paragraph.Remove();
    }

    private static int? NextBreak(List<INode> nodes, int at)
    {
        for (var j = at + 1; j < nodes.Count; j++)
        {
            if (nodes[j] is IElement { LocalName: "br" }) return j;
            if (nodes[j] is IText { Data: var d } && d.Trim().Length == 0) continue;
            return null;
        }
        return null;
    }

    /// <summary>No spaces or line breaks at the start or end of a paragraph or list item.</summary>
    private static void Trim(IElement block)
    {
        while (block.FirstChild is IElement { LocalName: "br" } or IText { Data.Length: 0 } || block.FirstChild is IText t && t.Data.Trim().Length == 0)
            block.FirstChild!.RemoveFromParent();
        while (block.LastChild is IElement { LocalName: "br" } || block.LastChild is IText l && l.Data.Trim().Length == 0)
            block.LastChild!.RemoveFromParent();
        if (block.FirstChild is IText first) first.Data = first.Data.TrimStart();
        if (block.LastChild is IText last) last.Data = last.Data.TrimEnd();
    }

    private static string PlainOf(IElement root)
    {
        var blocks = new List<string>();
        foreach (var node in root.ChildNodes)
        {
            switch (node)
            {
                case IElement { LocalName: "ul" or "ol" } list:
                    blocks.Add(ListText(list, ""));
                    break;
                case IElement element:
                    blocks.Add(Inline(element).Trim());
                    break;
                case IText text when text.Data.Trim().Length > 0:
                    blocks.Add(text.Data.Trim());
                    break;
            }
        }
        return string.Join("\n\n", blocks.Where(b => b.Length > 0));
    }

    private static string ListText(IElement list, string indent)
    {
        var lines = new List<string>();
        var number = 1;
        foreach (var item in list.Children.Where(c => c.LocalName == "li"))
        {
            var marker = list.LocalName == "ol" ? $"{number++}. " : "• ";
            var own = new StringBuilder();
            var nested = new List<string>();
            foreach (var child in item.ChildNodes)
                if (child is IElement { LocalName: "ul" or "ol" } inner) nested.Add(ListText(inner, indent + "  "));
                else own.Append(Inline(child));
            lines.Add(indent + marker + own.ToString().Trim());
            lines.AddRange(nested);
        }
        return string.Join("\n", lines);
    }

    private static string Inline(INode node) => node switch
    {
        IText text => text.Data,
        IElement { LocalName: "br" } => "\n",
        IElement { LocalName: "a" } link => LinkText(link),
        IElement { LocalName: "ul" or "ol" } list => "\n" + ListText(list, "  "),
        IElement element => string.Concat(element.ChildNodes.Select(Inline)),
        _ => "",
    };

    private static string LinkText(IElement link)
    {
        var words = string.Concat(link.ChildNodes.Select(Inline)).Trim();
        var href = link.GetAttribute("href") ?? "";
        var address = href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? href["mailto:".Length..] : href;
        if (words.Length == 0) return address;
        return string.Equals(words, address, StringComparison.OrdinalIgnoreCase) || string.Equals(words, href, StringComparison.OrdinalIgnoreCase)
            ? words : $"{words} ({address})";
    }

    [GeneratedRegex(@"[ \t\r\n]+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\n[ \t]*\n")]
    private static partial Regex BlankLines();
}
