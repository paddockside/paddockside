namespace Paddockside.Web.Services;

/// <summary>
/// Whether the signed-in person still has to accept Paddockside's terms (4 Dec 2026), asked once per sign-in and business.
/// The layouts send them to the terms until they do; the Api keeps the record.
/// </summary>
public sealed class TermsState
{
    /// <summary>Who the answer is for ("email|business"), so switching business or person asks again.</summary>
    public string? CheckedFor { get; private set; }

    public bool Needed { get; private set; }

    public void Set(string who, bool needed) => (CheckedFor, Needed) = (who, needed);

    public void Accepted() => Needed = false;

    /// <summary>A path inside the app to go back to; anything else goes to <paramref name="fallback"/>.</summary>
    public static string SafeReturn(string? path, string fallback) =>
        path is { Length: > 1 } p && p[0] == '/' && p[1] != '/' && p[1] != (char)92 ? p.TrimStart('/') : fallback;
}
