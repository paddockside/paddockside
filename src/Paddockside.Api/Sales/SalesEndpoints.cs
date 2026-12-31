using System.Net.Mail;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Sales;

/// <summary>
/// Sales leads and onboarding in the operator console (David, 30 Dec 2026): everyone who has enquired, how far each has got,
/// and for those being set up, what their business has done so far. Onboarding is read from the business's account (counts
/// only, as everywhere in the console), never ticked by hand.
/// </summary>
public static class SalesEndpoints
{
    public sealed record AlertsView(string? Mobile, string? Email, bool TextsReady, string SuggestedEmail);

    public sealed record OnboardingStep(string Name, bool Done, string Detail);

    public sealed record LeadRow(Guid Id, string Name, string? Business, string? Email, string? Phone, string? Horses, string? Message, string Stage, string Arrived, bool Late,
        string? NextStep, string? NextStepOn, bool NextStepDue, bool WaitingReply, string? LostReason, string? AlertProblem, IReadOnlyList<OnboardingStep>? Onboarding);

    public sealed record LeadsPage(AlertsView Alerts, IReadOnlyList<LeadRow> Rows);

    public sealed record NoteView(string Text, string By, string At);

    public sealed record LeadConversation(Guid Id, int Number, string Subject, string Status, string Last);

    public sealed record LeadView(LeadRow Lead, string Source, string StageSince, DateOnly? NextStepDate, string? Announced, string? TenantName,
        IReadOnlyList<LeadConversation> Conversations, IReadOnlyList<NoteView> Notes);

    public sealed record LeadRequest(string? Name, string? Business, string? Email, string? Phone, string? Horses, string? Message = null);

    public sealed record NextStepRequest(string? Text, DateOnly? On);

    public sealed record StageRequest(string? Stage, string? Reason);

    public sealed record NoteRequest(string? Text);

    public sealed record AlertsRequest(string? Mobile, string? Email);

    public static void MapSalesEndpoints(this IEndpointRouteBuilder app)
    {
        var leads = app.MapGroup("/api/ops/leads").RequireAuthorization(OperatorPolicy.Name);
        leads.MapGet("/", List);
        leads.MapGet("/count", async (PaddocksideIdentityDbContext identity, CancellationToken ct) =>
            Results.Ok(new { fresh = await identity.SalesLeads.CountAsync(l => l.Stage == LeadStage.New, ct) }));
        leads.MapPost("/", Add);
        leads.MapPut("/alerts", SaveAlerts);
        leads.MapPost("/alerts/test", async (SalesAlerts alerts, CancellationToken ct) =>
            await alerts.TestAsync(ct) is { } problem ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: problem) : Results.NoContent());
        leads.MapGet("/{id:guid}", Read);
        leads.MapPut("/{id:guid}", Change);
        leads.MapPut("/{id:guid}/next-step", NextStep);
        leads.MapPost("/{id:guid}/stage", Move);
        leads.MapPost("/{id:guid}/notes", AddNote);
    }

    private static string By(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Email) ?? "an operator";

    /// <summary>"today, 9:40 am", inside a sentence.</summary>
    private static string Inline(string when) => when.StartsWith("Today", StringComparison.Ordinal) || when.StartsWith("Yesterday", StringComparison.Ordinal)
        ? char.ToLowerInvariant(when[0]) + when[1..] : when;

    private static IResult Bad(string title) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);

    private static async Task<IResult> List(ClaimsPrincipal user, PaddocksideIdentityDbContext identity, TenantScopedDb tenants, IConfiguration configuration, ISmsSender texts,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        // Everyone still in play, and the latest hundred who aren't.
        var open = await identity.SalesLeads.AsNoTracking().Where(l => l.Stage != LeadStage.Live && l.Stage != LeadStage.Lost).ToListAsync(cancellationToken);
        var past = await identity.SalesLeads.AsNoTracking().Where(l => l.Stage == LeadStage.Live || l.Stage == LeadStage.Lost)
            .OrderByDescending(l => l.StageSince).Take(100).ToListAsync(cancellationToken);
        var settings = await SalesAlertSettings.ReadAsync(identity, cancellationToken);
        return Results.Ok(new LeadsPage(new AlertsView(settings.Mobile, settings.Email, texts.IsConfigured, By(user)),
            await RowsAsync([.. open.OrderBy(l => l.Stage).ThenBy(l => l.NextStepOn ?? DateOnly.MaxValue).ThenBy(l => l.LastEnquiryAt), .. past], identity, tenants, configuration, now, cancellationToken)));
    }

    private static async Task<List<LeadRow>> RowsAsync(IReadOnlyList<SalesLead> leads, PaddocksideIdentityDbContext identity, TenantScopedDb tenants, IConfiguration configuration,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ids = leads.Select(l => l.Id).ToList();
        var waiting = (await identity.SupportConversations.AsNoTracking()
            .Where(c => c.LeadId != null && ids.Contains(c.LeadId.Value) && (c.Status == SupportStatus.NeedsYou || c.Status == SupportStatus.DraftReady))
            .Select(c => c.LeadId!.Value).ToListAsync(cancellationToken)).ToHashSet();
        var onboarding = await OnboardingAsync(leads.Where(l => l.Stage == LeadStage.Onboarding && l.TenantId != null).Select(l => l.TenantId!.Value).ToList(),
            identity, tenants, configuration, now, cancellationToken);
        var today = DateOnly.FromDateTime(Words.Local(now).DateTime);
        return leads.Select(l => new LeadRow(l.Id, l.Name, l.Business, l.Email, l.Phone, l.Horses, l.Message, l.Stage.ToString(), Words.Recently(l.LastEnquiryAt, now),
            l.Stage == LeadStage.New && now - l.LastEnquiryAt > SalesDesk.News, l.NextStep,
            l.NextStepOn is { } on ? on == today ? "Today" : on == today.AddDays(1) ? "Tomorrow" : Words.Day(Words.FromLocal(on.ToDateTime(new TimeOnly(12, 0))), now) : null,
            l.NextStepOn <= today && l.Stage is not (LeadStage.Live or LeadStage.Lost), l.Stage != LeadStage.New && waiting.Contains(l.Id), l.LostReason,
            l.Stage == LeadStage.New ? l.TextProblem : null, l.TenantId is { } t ? onboarding.GetValueOrDefault(t) : null)).ToList();
    }

    /// <summary>Where each business is up to, from its own account: joined, terms, horses, first emails, first owner in.</summary>
    private static async Task<Dictionary<Guid, IReadOnlyList<OnboardingStep>>> OnboardingAsync(IReadOnlyList<Guid> ids, PaddocksideIdentityDbContext identity, TenantScopedDb tenants,
        IConfiguration configuration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        var overviews = (await tenants.TenantOverviewsAsync(DateTimeOffset.UnixEpoch, cancellationToken)).ToDictionary(t => t.Id);
        var accounts = (await tenants.AllTenantsAsync(cancellationToken)).ToDictionary(t => t.Id);
        var members = await identity.Memberships.AsNoTracking().Where(m => ids.Contains(m.TenantId) && m.Status == MembershipStatus.Active)
            .Select(m => new { m.TenantId, m.Role }).ToListAsync(cancellationToken);
        var invitations = await identity.StaffInvitations.AsNoTracking()
            .Where(i => i.TenantId != null && ids.Contains(i.TenantId.Value) && i.Role == MemberRole.TenantAdmin && i.AcceptedAt == null && i.RevokedAt == null)
            .OrderByDescending(i => i.CreatedAt).ToListAsync(cancellationToken);
        var askTerms = Legal.LegalEndpoints.Ask(configuration);

        var result = new Dictionary<Guid, IReadOnlyList<OnboardingStep>>();
        foreach (var id in ids.Distinct())
        {
            if (!overviews.TryGetValue(id, out var t) || accounts[id].IsClosed) continue; // the business has left
            var admin = members.Any(m => m.TenantId == id && m.Role == MemberRole.TenantAdmin);
            var owners = members.Count(m => m.TenantId == id && m.Role is MemberRole.Owner or MemberRole.OwnerDelegate);
            var invited = invitations.FirstOrDefault(i => i.TenantId == id);
            var steps = new List<OnboardingStep>
            {
                new("Business set up", true, t.Name),
                new("Admin joined", admin, admin ? "Signed in" : invited is null ? "No invitation open: invite them again" : invited.IsOpen(now)
                    ? $"{invited.Email} invited, not joined yet" : $"{invited.Email}'s invitation ran out: invite them again"),
            };
            if (askTerms) steps.Add(new("Terms accepted", accounts[id].TermsVersion is not null, accounts[id].TermsVersion is null ? "Asked when their admin signs in" : "Accepted"));
            steps.Add(new("Horses added", t.Horses > 0, t.Horses switch { 0 => "None yet", 1 => "1 horse", var n => $"{n:N0} horses" }));
            steps.Add(new("First email to owners", t.EmailsSent > 0, t.EmailsSent switch { 0 => "None sent yet", 1 => "1 sent", var n => $"{n:N0} sent" }));
            steps.Add(new("First owner signed in", owners > 0, owners switch { 0 => accounts[id].InviteOwnersOnFirstInterest ? "None yet" : "Invitations on hold", 1 => "1 owner", var n => $"{n:N0} owners" }));
            if (accounts[id] is { Subscription: not SubscriptionStatus.None } account)
                steps.Add(new("Card added", account.HasLiveSubscription, account.HasLiveSubscription ? "Paying by card" : account.Subscription == SubscriptionStatus.Cancelled ? "Cancelled"
                    : account.IsViewOnly(now) ? "Trial over: view only" : $"Free trial {(account.TrialEndsAt > now ? "until" : "ended")} {Billing.BillingEndpoints.Day(account.TrialEndsAt!.Value)}"
                        + (account.CardAskedAt is { } asked ? $"; asked {Billing.BillingEndpoints.Day(asked)}" : "")));
            result[id] = steps;
        }

        return result;
    }

    private static async Task<IResult> Read(Guid id, PaddocksideIdentityDbContext identity, TenantScopedDb tenants, IConfiguration configuration, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (await identity.SalesLeads.AsNoTracking().Include(l => l.Notes).SingleOrDefaultAsync(l => l.Id == id, cancellationToken) is not { } lead) return Results.NotFound();
        var row = (await RowsAsync([lead], identity, tenants, configuration, now, cancellationToken))[0];
        var conversations = await identity.SupportConversations.AsNoTracking().Where(c => c.LeadId == id).OrderByDescending(c => c.LastMessageAt).ToListAsync(cancellationToken);
        var tenant = lead.TenantId is { } t ? (await tenants.AllTenantsAsync(cancellationToken)).FirstOrDefault(x => x.Id == t)?.Name : null;
        var announced = new[]
        {
            lead.TextedAt is { } texted ? $"Texted to you {Inline(Words.Recently(texted, now))}" : lead.TextOwed && lead.TextProblem is null ? "Text waiting to go" : null,
            lead.EmailedAt is { } emailed ? $"Emailed to you {Inline(Words.Recently(emailed, now))}" : null,
        }.Where(a => a is not null).ToList();
        return Results.Ok(new LeadView(row, lead.Source.ToString(), Words.Recently(lead.StageSince, now), lead.NextStepOn,
            announced.Count == 0 ? null : string.Join(". ", announced), tenant,
            conversations.Select(c => new LeadConversation(c.Id, c.Number, c.Subject, c.Status.ToString(), Words.Recently(c.LastMessageAt, now))).ToList(),
            lead.Notes.OrderByDescending(n => n.At).Select(n => new NoteView(n.Text, n.By, Words.Recently(n.At, now))).ToList()));
    }

    private static string? Problem(LeadRequest r) =>
        string.IsNullOrWhiteSpace(r.Name) ? "Add their name."
        : !string.IsNullOrWhiteSpace(r.Email) && !MailAddress.TryCreate(r.Email.Trim(), out _) ? "That email address doesn't look right."
        : null;

    private static async Task<IResult> Add(LeadRequest request, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (Problem(request) is { } problem) return Bad(problem);
        var now = clock.GetUtcNow();
        var lead = new SalesLead(LeadSource.Added, request.Name!, request.Business, request.Email, request.Phone, request.Horses, request.Message, now);
        identity.SalesLeads.Add(lead);
        identity.SalesNotes.Add(lead.Note("Added by hand.", By(user), now));
        await identity.SaveChangesAsync(cancellationToken);
        return Results.Created($"/api/ops/leads/{lead.Id}", new { lead.Id });
    }

    private static async Task<IResult> Change(Guid id, LeadRequest request, PaddocksideIdentityDbContext identity, CancellationToken cancellationToken)
    {
        if (Problem(request) is { } problem) return Bad(problem);
        if (await identity.SalesLeads.SingleOrDefaultAsync(l => l.Id == id, cancellationToken) is not { } lead) return Results.NotFound();
        lead.Change(request.Name!, request.Business, request.Email, request.Phone, request.Horses);
        await identity.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> NextStep(Guid id, NextStepRequest request, PaddocksideIdentityDbContext identity, CancellationToken cancellationToken)
    {
        if (await identity.SalesLeads.SingleOrDefaultAsync(l => l.Id == id, cancellationToken) is not { } lead) return Results.NotFound();
        if (string.IsNullOrWhiteSpace(request.Text) && request.On is not null) return Bad("Say what happens on that day.");
        lead.Plan(request.Text, request.On);
        await identity.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    public static string StageWords(LeadStage stage) => stage switch
    {
        LeadStage.Walkthrough => "Walkthrough", LeadStage.Live => "Up and running", LeadStage.Lost => "Not going ahead", _ => stage.ToString(),
    };

    private static async Task<IResult> Move(Guid id, StageRequest request, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<LeadStage>(request.Stage, out var stage) || !Enum.IsDefined(stage)) return Bad("Choose a stage.");
        if (await identity.SalesLeads.SingleOrDefaultAsync(l => l.Id == id, cancellationToken) is not { } lead) return Results.NotFound();
        if (lead.Stage == stage) return Results.NoContent();
        var now = clock.GetUtcNow();
        lead.Move(stage, request.Reason, now);
        identity.SalesNotes.Add(lead.Note($"Moved to {StageWords(stage)}.{(lead.LostReason is { } why ? $" {why}" : "")}", By(user), now));
        await identity.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> AddNote(Guid id, NoteRequest request, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        var text = request.Text?.Trim() ?? "";
        if (text.Length == 0) return Bad("Write the note first.");
        if (text.Length > SalesNote.TextLength) return Bad("Keep the note under 2,000 characters.");
        if (!await identity.SalesLeads.AnyAsync(l => l.Id == id, cancellationToken)) return Results.NotFound();
        identity.SalesNotes.Add(new SalesNote(id, text, By(user), clock.GetUtcNow()));
        await identity.SaveChangesAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> SaveAlerts(AlertsRequest request, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, SalesAlertSignal signal, TimeProvider clock, CancellationToken cancellationToken)
    {
        string? mobile = null, email = null;
        if (!string.IsNullOrWhiteSpace(request.Mobile) && (mobile = PhoneNumbers.Normalise(request.Mobile)) is null) return Bad("That mobile number doesn't look right.");
        if (!string.IsNullOrWhiteSpace(request.Email) && (!MailAddress.TryCreate(email = request.Email.Trim(), out _) || email.Length > PlatformSetting.ValueLength))
            return Bad("That email address doesn't look right.");
        await new SalesAlertSettings(mobile, email).SaveAsync(identity, By(user), clock.GetUtcNow(), cancellationToken);
        // Enquiries the last number couldn't be told about go to this one.
        foreach (var lead in await identity.SalesLeads.Where(l => l.Stage == LeadStage.New && l.TextProblem != null).ToListAsync(cancellationToken)) lead.OweText();
        await identity.SaveChangesAsync(cancellationToken);
        signal.Notify();
        return Results.NoContent();
    }
}
