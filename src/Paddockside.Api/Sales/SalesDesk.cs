using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Support;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Sales;

/// <summary>What an enquiry says about the person, from the website's form.</summary>
public sealed record EnquiryFacts(string? Business, string? Phone, string? Horses);

/// <summary>
/// Turns enquiries into sales leads (David, 30 Dec 2026, after one sat unseen in the support inbox). A website enquiry becomes
/// a lead as it arrives, before the AI sorts anything and whatever the AI makes of it; an email to support@ becomes one when
/// it is sorted as a sales enquiry. The same person asking again joins the lead they already have. Every one owes an alert.
/// </summary>
public sealed class SalesDesk(PaddocksideIdentityDbContext identity, SalesAlertSignal signal, TimeProvider clock)
{
    /// <summary>Older than this and an enquiry found late is listed but not announced.</summary>
    public static readonly TimeSpan News = TimeSpan.FromHours(24);

    /// <summary>A website enquiry's lead is saved just after its conversation: give the request time to do it itself.</summary>
    private static readonly TimeSpan InHand = TimeSpan.FromMinutes(2);

    public async Task<SalesLead> EnquiredAsync(SupportConversation conversation, EnquiryFacts facts, string? message, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var at = conversation.Created;
        var lead = await ForEmailAsync(conversation.FromEmail, cancellationToken);
        if (lead is null)
        {
            lead = new SalesLead(conversation.Source == SupportSource.Website ? LeadSource.Website : LeadSource.Email,
                conversation.FromName, facts.Business, conversation.FromEmail, facts.Phone, facts.Horses, message, at);
            identity.SalesLeads.Add(lead);
        }
        else
        {
            lead.AskedAgain(facts.Business, facts.Phone, facts.Horses, at);
            identity.SalesNotes.Add(lead.Note(string.IsNullOrWhiteSpace(message) ? "Asked again." : $"Asked again: {message}", conversation.FromName, at));
        }

        conversation.ForLead(lead.Id);
        if (now - at < News) lead.OweAlerts();
        await identity.SaveChangesAsync(cancellationToken);
        signal.Notify();
        return lead;
    }

    /// <summary>
    /// Finds enquiries with no lead: emails just sorted as sales, website enquiries from before leads existed, and any whose
    /// lead failed to save. Returns how many it made.
    /// </summary>
    public async Task<int> CatchUpAsync(CancellationToken cancellationToken)
    {
        var settled = clock.GetUtcNow() - InHand;
        var missing = await identity.SupportConversations.Include(c => c.Messages)
            .Where(c => c.LeadId == null && c.Status != SupportStatus.Spam && c.Status != SupportStatus.Notice
                        && ((c.Source == SupportSource.Website && c.Created < settled)
                            || (c.Source == SupportSource.Email && c.Kind == SupportKind.Sales && c.TenantId == null)))
            .OrderBy(c => c.Created).Take(100).ToListAsync(cancellationToken);
        foreach (var c in missing)
        {
            var lead = await EnquiredAsync(c, FactsFrom(c.Details), c.Messages.Where(m => !m.Outgoing).OrderBy(m => m.At).FirstOrDefault()?.Text, cancellationToken);
            // Answered or closed already in the support inbox: not waiting on anyone.
            if (lead.Stage == LeadStage.New && (c.Status == SupportStatus.Closed || c.Messages.Any(m => m.Outgoing)))
            {
                lead.Move(LeadStage.Contacted, null, c.StatusSince);
                lead.DropText();
                lead.DropEmail();
                await identity.SaveChangesAsync(cancellationToken);
            }
        }

        return missing.Count;
    }

    /// <summary>
    /// A business now exists for a lead: the one named, else the one with its admin's email address, else a new lead, so every
    /// business from here on shows under Onboarding until it is up and running.
    /// </summary>
    public async Task<SalesLead> SetUpAsync(Guid tenantId, string business, string? name, string email, Guid? leadId, LeadSource source, string by, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var lead = leadId is { } id ? await identity.SalesLeads.SingleOrDefaultAsync(l => l.Id == id, cancellationToken) : null;
        lead ??= await ForEmailAsync(email, cancellationToken);
        if (lead is null || lead.TenantId is not null && lead.TenantId != tenantId)
        {
            lead = new SalesLead(source, string.IsNullOrWhiteSpace(name) ? email : name, business, email, null, null, null, now);
            identity.SalesLeads.Add(lead);
        }

        if (source == LeadSource.SignUp) lead.AskedAgain(business, null, null, now); // news again, however long ago they first asked
        lead.SetUp(tenantId, now);
        identity.SalesNotes.Add(lead.Note(source == LeadSource.SignUp ? $"Signed up on the website as {business}." : $"{business} set up, and {email} invited as its admin.", by, now));
        if (source == LeadSource.SignUp) lead.OweAlerts();
        await identity.SaveChangesAsync(cancellationToken);
        signal.Notify();
        return lead;
    }

    /// <summary>An operator answered one of a lead's conversations: it isn't new any more.</summary>
    public async Task AnsweredAsync(Guid leadId, string by, CancellationToken cancellationToken)
    {
        if (await identity.SalesLeads.SingleOrDefaultAsync(l => l.Id == leadId && l.Stage == LeadStage.New, cancellationToken) is not { } lead) return;
        var now = clock.GetUtcNow();
        lead.Move(LeadStage.Contacted, null, now);
        identity.SalesNotes.Add(lead.Note("Replied by email. Moved to Contacted.", by, now));
        await identity.SaveChangesAsync(cancellationToken);
    }

    private async Task<SalesLead?> ForEmailAsync(string email, CancellationToken cancellationToken)
    {
        var address = email.Trim();
        return address.Length == 0 ? null
            : await identity.SalesLeads.Where(l => l.Email == address).OrderByDescending(l => l.CreatedAt).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>The form's answers back out of a conversation's details ("Business: ...", one a line).</summary>
    private static EnquiryFacts FactsFrom(string? details)
    {
        var lines = (details ?? "").Split('\n').Select(l => l.Split(": ", 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        return new EnquiryFacts(lines.GetValueOrDefault("Business"), lines.GetValueOrDefault("Phone"), lines.GetValueOrDefault("Horses"));
    }
}
