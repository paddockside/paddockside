namespace Paddockside.Api.Support;

/// <summary>
/// The support inbox's settings (section "Support"). The mailbox is its own Titan mailbox, read by IMAP (David, 8 Dec 2026);
/// its password is in Key Vault as Support--ImapPassword, put there by David. No password: collecting is off.
/// </summary>
public sealed class SupportOptions
{
    public string Mailbox { get; set; } = "support@paddockside.com.au";

    public string ImapHost { get; set; } = "imap.titan.email";

    public int ImapPort { get; set; } = 993;

    public string? ImapPassword { get; set; }

    /// <summary>Replies go from here (Postmark's verified sending domain)...</summary>
    public string ReplyFrom { get; set; } = "support@mail.paddockside.com.au";

    public string ReplyFromName { get; set; } = "Paddockside Support";

    /// <summary>...and answers come back here, to the mailbox.</summary>
    public string ReplyTo { get; set; } = "support@paddockside.com.au";

    /// <summary>Mail from these domains is Paddockside's own (warnings and notices): filed as a Notice, never sorted or answered.</summary>
    public string[] OwnDomains { get; set; } = ["mail.paddockside.com.au"];

    public bool CanCollect => !string.IsNullOrWhiteSpace(ImapPassword) && !string.IsNullOrWhiteSpace(Mailbox);
}
