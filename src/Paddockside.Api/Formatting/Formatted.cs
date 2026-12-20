using Paddockside.Application.Messaging;

namespace Paddockside.Api.Formatting;

/// <summary>
/// What a staff box sent (David, 20 Dec 2026: formatted text): when it sent formatting, the cleaned formatting and the plain words
/// made from it; otherwise the plain words as sent, as before (an older app, or an update saved offline before this build).
/// Every limit and check then runs on the plain words.
/// </summary>
public static class Formatted
{
    public static (string Plain, string? Html) Read(string? plain, string? html) =>
        FormattedText.Clean(html) is { } formatted ? (formatted.Plain, formatted.Html) : (plain ?? "", null);

    /// <summary>A stored formatted copy, cleaned again on its way to a screen: what is stored is never trusted as safe.</summary>
    public static string? Show(string? html) => FormattedText.Clean(html)?.Html;
}
