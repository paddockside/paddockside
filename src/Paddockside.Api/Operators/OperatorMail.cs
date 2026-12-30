using Microsoft.Extensions.Options;
using Paddockside.Application.Messaging;
using Paddockside.Infrastructure.Email;

namespace Paddockside.Api.Operators;

/// <summary>
/// Emails Paddockside itself (David, 4 Dec 2026): a business asking for more emails, and the operator warnings. They go to
/// the app setting Ops:AlertTo, or the website's enquiry address (Site:EnquiryTo) until that is set.
/// </summary>
public sealed class OperatorMail(IEmailSender sender, OwnerEmailRenderer renderer, IOptions<EmailOptions> options, IConfiguration configuration, ILogger<OperatorMail> logger)
{
    public string? Address => Clean(configuration["Ops:AlertTo"]) ?? Clean(configuration["Site:EnquiryTo"]);

    public bool CanSend => Address is not null && sender.IsConfigured;

    /// <summary>Sends it; false (and logged) when there's nowhere to send it or the provider refused it.</summary>
    /// <param name="sendTo">Somewhere other than <see cref="Address"/>.</param>
    public async Task<bool> SendAsync(string subject, string body, string purpose, string? replyTo, string? replyToName, CancellationToken cancellationToken,
        string? sendTo = null)
    {
        if ((sendTo ?? Address) is not { } to || !sender.IsConfigured)
        {
            logger.LogError("An operator email ({Purpose}) could not be sent: Ops:AlertTo (or Site:EnquiryTo) or email is not set up. Subject: {Subject}", purpose, subject);
            return false;
        }

        var rendered = renderer.RenderNotice(subject, body, "You are receiving this because you run Paddockside.");
        var result = await sender.SendAsync(new OutboundEmail(options.Value.FromAddress, Senders.Product, to, "Paddockside", replyTo ?? options.Value.FromAddress,
            rendered.Subject, rendered.Html, rendered.Text, new Dictionary<string, string> { ["purpose"] = purpose }, TrackOpens: false, ReplyToName: replyToName), cancellationToken);
        if (!result.Accepted) logger.LogError("An operator email ({Purpose}) was not accepted for sending: {Error}", purpose, result.Error);
        return result.Accepted;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
