using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Formatting;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Health;

/// <summary>
/// The operator console's Health tab (David, 7 Dec 2026), part 1: people and security. A status strip across the services
/// (the others come in the next builds), who's online and active, every business's state, and the sign-in log with
/// unlock and sign-out-everywhere. Counts, names of businesses and the email addresses people sign in with; nothing a
/// business has written.
/// </summary>
public static class HealthEndpoints
{
    public sealed record StatusItem(string Name, string Level, string Reason);

    public sealed record OnlineCounts(int Total, int Staff, int Owners, int Operators);

    public sealed record BusinessRow(Guid Id, string Name, string Status, string? TrialEnds, int Staff, int Owners, int OnlineNow, string? LastActive);

    public sealed record PeoplePanel(OnlineCounts Online, int ActiveToday, int ActiveWeek, int StaffTotal, int OwnersTotal,
        IReadOnlyList<BusinessRow> Businesses, IReadOnlyList<string> TrialsEnding);

    public sealed record AttemptRow(Guid? PersonId, string When, string Who, string Kind, string Method, string Outcome, bool Succeeded, string? IpAddress, string? Browser);

    public sealed record LockedRow(Guid PersonId, string Email, string Until);

    public sealed record AddressRow(string IpAddress, int Failures, int Accounts);

    public sealed record SecurityPanel(int SignedIn24h, int Failed24h, int LockedOut24h, IReadOnlyList<LockedRow> LockedNow,
        IReadOnlyList<AddressRow> FailingAddresses, IReadOnlyList<AttemptRow> Recent, IReadOnlyList<string> Warnings);

    public sealed record SettingsView(int PostmarkPlanEmails, decimal PostmarkPlanUsd, decimal PostmarkOverPer1000Usd, int TwilioWarnDays, decimal AzureBudgetAud);

    public sealed record ReactivateRequest(string Email, string Stream);

    public sealed record HealthPage(string Checked, IReadOnlyList<StatusItem> Status, PeoplePanel People, SecurityPanel Security,
        IReadOnlyList<ServicePanel> Services, SettingsView Settings);

    public static void MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        var health = app.MapGroup("/api/ops/health").RequireAuthorization(OperatorPolicy.Name);
        health.MapGet("/", Read);
        health.MapPost("/people/{id:guid}/unlock", Unlock);
        health.MapPost("/people/{id:guid}/sign-out-everywhere", SignOutEverywhere);
        health.MapPost("/refresh", Refresh);
        health.MapPut("/settings", SaveSettings);
        health.MapPost("/postmark/reactivate", Reactivate);
    }

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    private static async Task<IResult> Read(TenantScopedDb tenants, PaddocksideIdentityDbContext identity, Presence presence, TimeProvider clock,
        ServiceMeters meters, ServiceCollector collector, IPostmarkAccount postmark, ITwilioAccount twilio, Billing.IStripeGateway stripe, Operators.OperatorMail mail,
        IAzureAccount azure, SoftwareReport software, Support.ISupportMailbox supportMailbox,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(now, Sydney).Date;
        var startOfToday = new DateTimeOffset(local, Sydney.GetUtcOffset(local));

        // People.
        var online = presence.Online(now);
        var businesses = (await tenants.AllTenantsAsync(cancellationToken)).Where(t => !t.IsClosed).ToList();
        var members = await identity.Memberships.AsNoTracking()
            .Where(m => m.Status == MembershipStatus.Active)
            .Join(identity.Users, m => m.PersonId, p => p.Id, (m, p) => new { m.TenantId, m.Role, m.PersonId, p.LastActiveAt })
            .ToListAsync(cancellationToken);
        static bool IsStaff(MemberRole role) => MemberRoles.ClassOf(role) == AudienceClass.Staff;
        var active = await identity.Users.AsNoTracking().Where(p => p.LastActiveAt != null).Select(p => p.LastActiveAt!.Value).ToListAsync(cancellationToken);

        var rows = businesses.Select(b =>
            {
                var here = members.Where(m => m.TenantId == b.Id).ToList();
                var last = here.Max(m => m.LastActiveAt);
                return new BusinessRow(b.Id, b.Name, b.IsViewOnly(now) ? "View only" : StatusOf(b), b.TrialEndsAt is { } t && b.Subscription == SubscriptionStatus.Trialing ? Words.Day(t, now) : null,
                    here.Count(m => IsStaff(m.Role)), here.Count(m => !IsStaff(m.Role)), online.Count(o => o.TenantId == b.Id),
                    last is { } l ? Words.Recently(l, now) : null);
            })
            .OrderBy(r => r.Name)
            .ToList();
        var trialsEnding = businesses
            .Where(b => b.Subscription == SubscriptionStatus.Trialing && b.TrialEndsAt is { } t && t > now && t <= now.AddDays(7))
            .Select(b => $"{b.Name}: trial ends {Words.Day(b.TrialEndsAt!.Value, now)}").ToList();
        var people = new PeoplePanel(
            new OnlineCounts(online.Count, online.Count(o => o.Kind == SignInKind.Staff), online.Count(o => o.Kind == SignInKind.Owner), online.Count(o => o.Kind == SignInKind.Operator)),
            active.Count(a => a >= startOfToday), active.Count(a => a >= now.AddDays(-7)),
            members.Where(m => IsStaff(m.Role)).Select(m => m.PersonId).Distinct().Count(),
            members.Where(m => !IsStaff(m.Role)).Select(m => m.PersonId).Distinct().Count(),
            rows, trialsEnding);

        // Security.
        var day = await identity.SignInAttempts.AsNoTracking().Where(a => a.At >= now.AddDays(-1)).ToListAsync(cancellationToken);
        var recent = await identity.SignInAttempts.AsNoTracking().OrderByDescending(a => a.At).Take(40).ToListAsync(cancellationToken);
        var lockedNow = await identity.Users.AsNoTracking().Where(p => p.LockoutEnd != null && p.LockoutEnd > now)
            .Select(p => new { p.Id, p.Email, p.LockoutEnd }).ToListAsync(cancellationToken);
        var failing = day.Where(a => !a.Succeeded && a.IpAddress != null).GroupBy(a => a.IpAddress!)
            .Select(g => new AddressRow(g.Key, g.Count(), g.Select(a => a.Email ?? "").Where(e => e != "").Distinct().Count()))
            .OrderByDescending(r => r.Failures).Take(10).ToList();
        var warnings = await identity.PlatformAlerts.AsNoTracking().Where(a => a.ClearedAt == null && a.DismissedAt == null && (a.Kind == "LockedOut" || a.Kind == "PasswordSpray" || a.Kind == "OperatorNewPlace"))
            .OrderByDescending(a => a.RaisedAt).Select(a => new { a.Kind, a.Title }).ToListAsync(cancellationToken);
        var security = new SecurityPanel(
            day.Count(a => a.Succeeded), day.Count(a => !a.Succeeded), day.Count(a => a.Outcome == SignInOutcome.LockedOut),
            lockedNow.Select(l => new LockedRow(l.Id, l.Email ?? "Unknown", Words.Time(l.LockoutEnd!.Value))).ToList(),
            failing,
            recent.Select(a => new AttemptRow(a.PersonId, Words.Recently(a.At, now), a.Email ?? "(no address)", PlatformChecks.Label(a.Kind), MethodLabel(a.Method),
                OutcomeLabel(a.Outcome), a.Succeeded, a.IpAddress, a.UserAgent is { } ua ? RememberedDevice.LabelFor(ua) : null)).ToList(),
            warnings.Select(w => w.Title).ToList());

        // Services: from the latest readings (the collector runs every 15 minutes; the first visit after a restart reads them now).
        if (meters.CollectedAt is null) await collector.CollectAsync(cancellationToken);
        var plan = await HealthSettings.ReadAsync(identity, cancellationToken);
        var month = ServicePanels.MonthOf(now);
        var since = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Sydney).DateTime).AddDays(-30);
        var history = await identity.ServiceSnapshots.AsNoTracking().Where(s => s.Day > since).OrderBy(s => s.Day).ToListAsync(cancellationToken);
        var services = new List<ServicePanel>
        {
            ServicePanels.Postmark(meters.Postmark, postmark.IsConfigured, plan, mail.Address, month).Panel,
            ServicePanels.Twilio(meters.Twilio, twilio.IsConfigured, twilio.HasNumber, plan, history.Where(h => h.Service == "Twilio").ToList(), month).Panel,
            ServicePanels.Stripe(meters.Stripe, stripe.IsConfigured, history.Where(h => h.Service == "Stripe").ToList(), month),
            ServicePanels.Azure(meters.AzureCost, meters.AzureHealth, azure.IsConfigured, plan, month).Panel,
            ServicePanels.Software(software.Runtime, software.Report, month).Panel,
        };

        var status = new List<StatusItem>
        {
            PeopleStatus(people, businesses),
            SecurityStatus(security, warnings.Select(w => w.Kind).ToList()),
        };
        status.AddRange(services.Select(s => new StatusItem(s.Name, s.Level, s.Reason)));
        status.Add(await Support.SupportEndpoints.StatusAsync(identity, supportMailbox, now, cancellationToken));
        status.Add(await Sales.SalesAlerts.StatusAsync(identity, now, cancellationToken));

        return Results.Ok(new HealthPage(Words.Recently(now, now), status, people, security, services,
            new SettingsView(plan.PostmarkPlanEmails, plan.PostmarkPlanUsd, plan.PostmarkOverPer1000Usd, plan.TwilioWarnDays, plan.AzureBudgetAud)));
    }

    /// <summary>Reads the services now instead of waiting for the next 15 minutes.</summary>
    private static async Task<IResult> Refresh(ServiceCollector collector, CancellationToken cancellationToken)
    {
        await collector.CollectAsync(cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> SaveSettings(SettingsView body, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, ServiceCollector collector,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var settings = new HealthSettings(body.PostmarkPlanEmails, body.PostmarkPlanUsd, body.PostmarkOverPer1000Usd, body.TwilioWarnDays, body.AzureBudgetAud);
        if (settings.Problem() is { } problem) return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
        await settings.SaveAsync(identity, user.FindFirstValue(ClaimTypes.Email) ?? "operator", clock.GetUtcNow(), cancellationToken);
        await collector.CollectAsync(cancellationToken); // the warnings follow the new numbers at once
        return Results.NoContent();
    }

    /// <summary>Asks Postmark to send to a suppressed address again (not a spam complaint: Postmark won't).</summary>
    private static async Task<IResult> Reactivate(ReactivateRequest body, ClaimsPrincipal user, IPostmarkAccount postmark, ServiceCollector collector,
        ILoggerFactory logs, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(body.Email) || string.IsNullOrWhiteSpace(body.Stream))
            return Results.Problem("Say which address and stream.", statusCode: StatusCodes.Status400BadRequest);
        var (done, why) = await postmark.ReactivateAsync(body.Stream, body.Email.Trim(), cancellationToken);
        if (!done) return Results.Problem(why ?? "Postmark wouldn't reactivate it.", statusCode: StatusCodes.Status409Conflict);
        logs.CreateLogger("Paddockside.Health").LogInformation("{Operator} reactivated {Email} in Postmark ({Stream}).", user.FindFirstValue(ClaimTypes.Email), body.Email, body.Stream);
        await collector.CollectAsync(cancellationToken);
        return Results.NoContent();
    }

    private static StatusItem PeopleStatus(PeoplePanel people, IReadOnlyList<Tenant> businesses)
    {
        var failed = businesses.Count(b => b.Subscription == SubscriptionStatus.PastDue);
        var summary = $"{people.Online.Total} online, {people.ActiveToday} active today";
        return failed > 0
            ? new("People", "amber", $"{failed} business{(failed == 1 ? "'s" : "es'")} payment failed; {summary}")
            : new("People", "green", summary);
    }

    private static StatusItem SecurityStatus(SecurityPanel security, IReadOnlyList<string> standing)
    {
        if (standing.Any(k => k is "PasswordSpray" or "OperatorNewPlace"))
            return new("Security", "red", standing.Contains("OperatorNewPlace") ? "An operator signed in from a new address" : "Someone is guessing sign-ins");
        if (security.LockedNow.Count > 0 || standing.Contains("LockedOut"))
            return new("Security", "amber", security.LockedNow.Count > 0 ? $"{security.LockedNow.Count} locked out now" : "Someone was locked out");
        if (security.Failed24h >= 20) return new("Security", "amber", $"{security.Failed24h} failed sign-ins in 24 hours");
        return new("Security", "green", $"{security.SignedIn24h} sign-ins, {security.Failed24h} failed, in 24 hours");
    }

    private static string StatusOf(Tenant b) => b.Subscription switch
    {
        SubscriptionStatus.Trialing => "Free trial",
        SubscriptionStatus.Active => "Paying",
        SubscriptionStatus.PastDue => "Payment failed",
        SubscriptionStatus.Cancelled => "Cancelled",
        _ => "Set up by Paddockside",
    };

    private static string MethodLabel(SignInMethod method) => method switch
    {
        SignInMethod.Password => "Password",
        SignInMethod.Authenticator => "Authenticator code",
        SignInMethod.RecoveryCode => "Recovery code",
        SignInMethod.Enrolment => "Setting up authenticator",
        SignInMethod.OwnerCode => "Code",
        SignInMethod.OwnerLink => "Emailed link",
        _ => method.ToString(),
    };

    private static string OutcomeLabel(SignInOutcome outcome) => outcome switch
    {
        SignInOutcome.SignedIn => "Signed in",
        SignInOutcome.WrongPassword => "Wrong password",
        SignInOutcome.WrongCode => "Wrong code",
        SignInOutcome.UnknownEmail => "No such account",
        SignInOutcome.LockedOut => "Locked out",
        SignInOutcome.NotStaff => "No longer staff",
        SignInOutcome.Refused => "Link or code no good",
        _ => outcome.ToString(),
    };

    /// <summary>Lets a locked-out person try again now.</summary>
    private static async Task<IResult> Unlock(Guid id, ClaimsPrincipal user, UserManager<Person> users, ILoggerFactory logs)
    {
        if (await users.FindByIdAsync(id.ToString()) is not { } person) return Results.NotFound();
        await users.SetLockoutEndDateAsync(person, null);
        await users.ResetAccessFailedCountAsync(person);
        logs.CreateLogger("Paddockside.Health").LogInformation("{Operator} unlocked {Person}.", user.FindFirstValue(ClaimTypes.Email), person.Email);
        return Results.NoContent();
    }

    /// <summary>
    /// Ends every session the person has (a new security stamp: each signed-in browser is turned away at its next check),
    /// and forgets their kept phones and remembered devices, so the next sign-in asks for everything.
    /// </summary>
    private static async Task<IResult> SignOutEverywhere(Guid id, ClaimsPrincipal user, UserManager<Person> users, PaddocksideIdentityDbContext identity,
        TimeProvider clock, ILoggerFactory logs, CancellationToken cancellationToken)
    {
        if (await users.FindByIdAsync(id.ToString()) is not { } person) return Results.NotFound();
        var now = clock.GetUtcNow();
        await users.UpdateSecurityStampAsync(person);
        await identity.StaffDevices.Where(d => d.PersonId == id && d.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, now), cancellationToken);
        await identity.RememberedDevices.Where(d => d.PersonId == id && d.ForgottenAt == null).ExecuteUpdateAsync(s => s.SetProperty(d => d.ForgottenAt, now), cancellationToken);
        logs.CreateLogger("Paddockside.Health").LogInformation("{Operator} signed {Person} out everywhere.", user.FindFirstValue(ClaimTypes.Email), person.Email);
        return Results.NoContent();
    }
}
