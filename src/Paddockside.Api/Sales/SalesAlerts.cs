using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Api.Operators;
using Paddockside.Application.Messaging;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Sms;

namespace Paddockside.Api.Sales;

/// <summary>Where new enquiries are announced, set by an operator on the Sales page.</summary>
public sealed record SalesAlertSettings(string? Mobile, string? Email)
{
    public const string MobileKey = "Sales.AlertMobile", EmailKey = "Sales.AlertEmail";

    public static async Task<SalesAlertSettings> ReadAsync(PaddocksideIdentityDbContext identity, CancellationToken cancellationToken)
    {
        var rows = await identity.PlatformSettings.AsNoTracking().Where(s => s.Key == MobileKey || s.Key == EmailKey).ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken);
        string? Of(string key) => rows.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
        return new(Of(MobileKey), Of(EmailKey));
    }

    public async Task SaveAsync(PaddocksideIdentityDbContext identity, string by, DateTimeOffset at, CancellationToken cancellationToken)
    {
        foreach (var (key, value) in new[] { (MobileKey, Mobile ?? ""), (EmailKey, Email ?? "") })
        {
            if (await identity.PlatformSettings.SingleOrDefaultAsync(s => s.Key == key, cancellationToken) is { } row) row.Set(value, by, at);
            else identity.PlatformSettings.Add(new PlatformSetting(key, value, by, at));
        }

        await identity.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Wakes the alerts the moment an enquiry arrives.</summary>
public sealed class SalesAlertSignal
{
    private readonly SemaphoreSlim _woken = new(0, 1);

    public void Notify()
    {
        try { _woken.Release(); }
        catch (SemaphoreFullException) { } // already about to run
    }

    public Task WaitAsync(TimeSpan atMost, CancellationToken cancellationToken) => _woken.WaitAsync(atMost, cancellationToken);
}

/// <summary>
/// Texts (and emails) the operator about each new enquiry, any hour of the day (David, 30 Dec 2026). What is owed is on the lead,
/// so a failure is tried again and a restart loses nothing. The website's form is open to anyone and every text costs money:
/// more than a few at once go as one text, and there's a limit an hour and a day, past which they wait and are then sent together.
/// </summary>
public sealed class SalesAlerts(PaddocksideIdentityDbContext identity, SalesDesk desk, ISmsSender texts, OperatorMail mail, IOptions<EmailOptions> email,
    IOptions<TwilioOptions> twilio, TimeProvider clock, ILogger<SalesAlerts> logger)
{
    public const int OneByOne = 3, AnHour = 10, ADay = 40;

    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    private string Link(string path) => $"{(email.Value.PortalBaseUrl ?? "").TrimEnd('/')}/{path}";

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await OneAtATime.WaitAsync(cancellationToken);
        try
        {
            await desk.CatchUpAsync(cancellationToken);
            var settings = await SalesAlertSettings.ReadAsync(identity, cancellationToken);
            await TextAsync(settings.Mobile, cancellationToken);
            await EmailAsync(settings.Email, cancellationToken);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private async Task TextAsync(string? mobile, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var owed = await identity.SalesLeads.Where(l => l.TextOwed).OrderBy(l => l.LastEnquiryAt).Take(200).ToListAsync(cancellationToken);
        foreach (var old in owed.Where(l => now - l.LastEnquiryAt > SalesDesk.News)) old.DropText();
        await identity.SaveChangesAsync(cancellationToken);
        var due = owed.Where(l => l.TextOwed && (l.TextNextTry is null || l.TextNextTry <= now)).ToList();
        if (due.Count == 0 || mobile is null || !texts.IsConfigured) return;

        var dayAgo = now.AddDays(-1);
        var sent = (await identity.SalesLeads.Where(l => l.TextedAt > dayAgo && l.TextSid != null).Select(l => new { l.TextSid, At = l.TextedAt!.Value }).ToListAsync(cancellationToken))
            .GroupBy(t => t.TextSid).Select(g => g.Max(t => t.At)).ToList();
        var room = Math.Min(AnHour - sent.Count(t => t > now.AddHours(-1)), ADay - sent.Count);
        if (room <= 0)
        {
            logger.LogWarning("{Count} new enquiries wait to be texted: the limit on texts was reached.", due.Count);
            return;
        }

        var batches = due.Count <= Math.Min(OneByOne, room) ? due.Select(l => new List<SalesLead> { l }).ToList() : [due];
        foreach (var batch in batches)
        {
            var body = batch is [var one] ? Words(one) : $"Paddockside: {batch.Count} new enquiries. Open: {Link("ops/leads")}";
            var result = await texts.SendAsync(mobile, body, cancellationToken, email.Value.PortalBaseUrl is { Length: > 0 } ? Link("api/webhooks/twilio/status") : null);
            foreach (var lead in batch)
            {
                if (result.Accepted) lead.Texted(result.ProviderMessageId!, now);
                else lead.TextFailed(Problem(result), now);
            }

            await identity.SaveChangesAsync(CancellationToken.None); // it has gone: record it even while shutting down
            if (!result.Accepted) logger.LogError("A new enquiry couldn't be texted to the operator: {Error}", result.Error);
        }
    }

    private string Words(SalesLead lead) => SmsText.ForEnquiry(
        lead.Source == LeadSource.SignUp ? "New Paddockside sign-up" : "New Paddockside enquiry",
        string.Join(", ", new[] { lead.Name, lead.Business, lead.Horses is { } h ? $"{h} horses" : null }.Where(x => x is not null)),
        lead.Phone ?? lead.Email, lead.Message, Link($"ops/leads/{lead.Id}"));

    private string Problem(SmsSendResult result) => result.Stopped
        ? $"This mobile has texted STOP. Text START to {twilio.Value.FromNumber ?? "Paddockside's number"} to get texts again."
        : result.Error ?? "The text wasn't accepted.";

    private async Task EmailAsync(string? to, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var owed = await identity.SalesLeads.Where(l => l.EmailOwed).OrderBy(l => l.LastEnquiryAt).Take(200).ToListAsync(cancellationToken);
        foreach (var old in owed.Where(l => now - l.LastEnquiryAt > SalesDesk.News)) old.DropEmail();
        await identity.SaveChangesAsync(cancellationToken);
        if (to is null) return;

        foreach (var lead in owed.Where(l => l.EmailOwed && (l.EmailNextTry is null || l.EmailNextTry <= now)).Take(20))
        {
            var lines = new[]
            {
                $"Name: {lead.Name}", lead.Business is null ? null : $"Business: {lead.Business}", lead.Email is null ? null : $"Email: {lead.Email}",
                lead.Phone is null ? null : $"Phone: {lead.Phone}", lead.Horses is null ? null : $"Horses: {lead.Horses}",
                lead.Message is null ? null : $"\n{lead.Message}", $"\nOpen it: {Link($"ops/leads/{lead.Id}")}",
            }.Where(l => l is not null);
            var who = lead.Business is null ? lead.Name : $"{lead.Name}, {lead.Business}";
            if (await mail.SendAsync($"{(lead.Source == LeadSource.SignUp ? "New sign-up" : "New enquiry")}: {who}", string.Join("\n", lines), "sales-lead", lead.Email, lead.Name, cancellationToken, to))
                lead.Emailed(now);
            else lead.EmailFailed(now);
            await identity.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>A text to check the number with, straight away. What went wrong, or null.</summary>
    public async Task<string?> TestAsync(CancellationToken cancellationToken)
    {
        if ((await SalesAlertSettings.ReadAsync(identity, cancellationToken)).Mobile is not { } mobile) return "Save a mobile number first.";
        if (!texts.IsConfigured) return "Text messages aren't set up (Twilio's keys in Key Vault).";
        var result = await texts.SendAsync(mobile, "Paddockside: this is a test. New enquiries will be texted to this mobile.", cancellationToken);
        return result.Accepted ? null : Problem(result);
    }

    /// <summary>Twilio took the text but couldn't deliver it: it is owed again. True when the text was one of these.</summary>
    public static async Task<bool> NotDeliveredAsync(PaddocksideIdentityDbContext identity, string sid, string? code, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var leads = await identity.SalesLeads.Where(l => l.TextSid == sid).ToListAsync(cancellationToken);
        foreach (var lead in leads) lead.TextFailed($"The text wasn't delivered (Twilio error {code ?? "unknown"}).", now);
        await identity.SaveChangesAsync(cancellationToken);
        return leads.Count > 0;
    }

    /// <summary>The Sales line on the Health board.</summary>
    public static async Task<Health.HealthEndpoints.StatusItem> StatusAsync(PaddocksideIdentityDbContext identity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var dayAgo = now - SalesDesk.News;
        var fresh = await identity.SalesLeads.AsNoTracking().Where(l => l.Stage == LeadStage.New).Select(l => new { l.LastEnquiryAt, l.TextProblem }).ToListAsync(cancellationToken);
        var late = fresh.Count(l => l.LastEnquiryAt < dayAgo);
        if (late > 0) return new("Sales", "red", $"{late} new {(late == 1 ? "enquiry" : "enquiries")} unanswered for over a day");
        if (fresh.Any(l => l.TextProblem is not null)) return new("Sales", "red", "A new enquiry couldn't be texted to you");
        if ((await SalesAlertSettings.ReadAsync(identity, cancellationToken)).Mobile is null) return new("Sales", "amber", "No mobile set for new enquiries");
        return new("Sales", "green", fresh.Count == 0 ? "No enquiries waiting" : $"{fresh.Count} new, waiting on you");
    }
}

/// <summary>Sends what is owed the moment an enquiry arrives, and looks every 2 minutes for tries due and emails just sorted as sales.</summary>
public sealed class SalesAlertService(IServiceScopeFactory scopes, SalesAlertSignal signal, IOptions<EmailOptions> options, ILogger<SalesAlertService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SalesAlerts>().RunAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Announcing new enquiries failed; it tries again in 2 minutes.");
            }

            await signal.WaitAsync(TimeSpan.FromMinutes(2), stoppingToken);
        }
    }
}
