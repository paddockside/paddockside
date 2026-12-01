namespace Paddockside.Infrastructure.Email;

/// <summary>One thing in a summary email: what it is, a line of detail, and where it's dealt with.</summary>
public sealed record DigestLine(string Title, string Detail, string? Link);

public sealed record DigestSection(string Heading, IReadOnlyList<DigestLine> Lines);

/// <summary>A summary email to staff, ready to render (OwnerEmailRenderer.RenderDigest).</summary>
/// <param name="Band">The coloured band ("Since 9 am"); <paramref name="BandSub"/> under it.</param>
/// <param name="Footer">A closing line, like the total still waiting, with a button to <paramref name="FooterLink"/>.</param>
public sealed record DigestEmail(string Subject, string Band, string? BandSub, string Lead, IReadOnlyList<DigestSection> Sections, string? Footer, string? FooterLink,
    string? FooterButton, string Why, string? SettingsLink);
