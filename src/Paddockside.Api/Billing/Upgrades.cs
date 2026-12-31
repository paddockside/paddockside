using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Paddockside.Application.Messaging;
using Paddockside.Domain;
using Paddockside.Infrastructure.Email;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Billing;

/// <summary>
/// Moving a business from its free trial to paying (David, 30 Dec 2026). Its admin can do it on Plan and usage; or an operator
/// chooses the plan and we email one button that goes straight to Stripe's page for the card, for people who'd rather not find
/// their way around. Either way the first payment is when the trial ends, and Stripe tells us when it's done.
/// </summary>
public sealed class Upgrades(TenantScopedDb tenants, UsageReader reader, IStripeGateway stripe, IConfiguration configuration, IEmailSender email, OwnerEmailRenderer renderer,
    IOptions<EmailOptions> options, IOptions<Support.SupportOptions> support, TimeProvider clock, ILogger<Upgrades> logger)
{
    public const string Why = "You are receiving this because your business uses Paddockside.";

    /// <summary>The horses a business's plan counts now.</summary>
    public static async Task<int> HorsesAsync(UsageReader reader, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (from, to, _) = UsageEndpoints.MonthOf(now);
        return (await reader.ReadAsync(tenantId, from, to, cancellationToken))[tenantId].CountedHorses;
    }

    /// <summary>Why a business can't be moved to this plan by card; null when it can.</summary>
    private async Task<string?> ProblemAsync(Tenant tenant, PlanSize plan, bool checkFit, CancellationToken cancellationToken)
    {
        if (!stripe.IsConfigured) return "Paying by card isn't available right now. Try again later.";
        if (tenant.HasLiveSubscription) return "A card has already been added. Change the plan or card on the billing page.";
        if (tenant.CustomMonthlyPrice is not null) return "This business has a quoted price, which Paddockside invoices directly.";
        if (checkFit && Plans.Of(plan).HorseLimit is { } limit && await HorsesAsync(reader, tenant.Id, clock.GetUtcNow(), cancellationToken) is var horses && horses > limit)
            return $"That plan is for {Plans.Of(plan).Name.ToLowerInvariant()}, and there are {horses} under management. Choose {Plans.Of(Plans.For(horses)).Name.ToLowerInvariant()}.";
        return null;
    }

    /// <summary>Starts Stripe's checkout: its address, or why not.</summary>
    public async Task<(string? Url, string? Problem)> CheckoutAsync(Tenant tenant, PlanSize plan, BillingCycle billing, string address, string successUrl, string cancelUrl,
        CancellationToken cancellationToken, bool checkFit = true)
    {
        if (await ProblemAsync(tenant, plan, checkFit, cancellationToken) is { } problem) return (null, problem);
        try
        {
            return (await stripe.CheckoutAsync(new CheckoutRequest(tenant.Id, plan, billing, address, tenant.Name, tenant.StripeCustomerId, tenant.TrialEndsAt,
                Legal.LegalEndpoints.Ask(configuration), successUrl, cancelUrl), cancellationToken), null);
        }
        catch (Exception ex) when (ex is Stripe.StripeException or InvalidOperationException)
        {
            logger.LogError(ex, "Stripe's checkout for {Tenant} couldn't start.", tenant.Id);
            return (null, "Stripe's page didn't open. Try again in a minute.");
        }
    }

    /// <summary>
    /// Starts replacing the card of a business whose payment failed. A new card on its own pays nothing, so Stripe sends them back
    /// through <see cref="BillingEndpoints.RetryPath"/>, which takes the overdue payment.
    /// </summary>
    public async Task<(string? Url, string? Problem)> UpdateCardAsync(Tenant tenant, string app, bool fromUsage, CancellationToken cancellationToken)
    {
        if (!stripe.IsConfigured) return (null, "Paying by card isn't available right now. Try again later.");
        if (tenant is not { Subscription: SubscriptionStatus.PastDue, StripeCustomerId: { } customer, StripeSubscriptionId: not null, CardLinkToken: { } token })
            return (null, "There's no overdue payment. Change your card under Manage billing.");
        try
        {
            return (await stripe.UpdateCardAsync(customer, $"{app}/pay/{token}/{BillingEndpoints.RetryPath}{(fromUsage ? "?from=usage" : "")}", fromUsage ? $"{app}/usage" : $"{app}/card?state=stopped",
                cancellationToken), null);
        }
        catch (Exception ex) when (ex is Stripe.StripeException or InvalidOperationException)
        {
            logger.LogError(ex, "Stripe's page for {Tenant}'s new card couldn't open.", tenant.Id);
            return (null, "Stripe's page didn't open. Try again in a minute.");
        }
    }

    public sealed record Asked(bool Sent, string? Problem, string? Link);

    /// <summary>An operator chose the plan: emails the business the button for adding its card.</summary>
    public async Task<Asked> AskAsync(Guid tenantId, PlanSize plan, BillingCycle billing, string address, CancellationToken cancellationToken)
    {
        await using var db = tenants.For(tenantId);
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        if (await ProblemAsync(tenant, plan, true, cancellationToken) is { } problem) return new(false, problem, null);
        tenant.SetPlan(plan, billing, tenant.CustomEmailAllowance, tenant.CustomMonthlyPrice, tenant.PlanNote);
        var link = LinkFor(tenant, address);
        await db.SaveChangesAsync(cancellationToken);

        var before = $"Hello,\n\n{tenant.Name} is all set to carry on with Paddockside. The only thing left is to add a card, which takes about two minutes.\n\n{Terms(tenant)}";
        var error = await SendAsync(address, "Add your card to carry on with Paddockside", before, link, HowTo(tenant), "card-request", cancellationToken);
        return new(error is null, error is null ? null : $"The email didn't go: {error}", link);
    }

    /// <summary>The business's own payment link, the same in every email until a card is added.</summary>
    public string LinkFor(Tenant tenant, string? askedTo)
    {
        var token = tenant.CardLinkToken ?? SignInToken.NewLinkToken();
        tenant.AskForCard(token, askedTo ?? tenant.CardAskedTo, askedTo is null ? tenant.CardAskedAt : clock.GetUtcNow());
        return $"{options.Value.PortalBaseUrl?.TrimEnd('/')}/pay/{token}";
    }

    private static string Money(decimal amount) => amount.ToString(amount == Math.Truncate(amount) ? "$#,0" : "$#,0.00", CultureInfo.InvariantCulture);

    /// <summary>The plan, what it costs with GST, and when the first payment is.</summary>
    public string Terms(Tenant tenant)
    {
        var plan = Plans.Of(tenant.Plan);
        var yearly = tenant.Billing == BillingCycle.Yearly;
        var price = yearly ? plan.Yearly : plan.Monthly;
        var first = tenant.TrialEndsAt is { } end && end > clock.GetUtcNow()
            ? $"{BillingEndpoints.Day(end)}, when your free trial ends. Nothing is charged before then."
            : "today, when you add your card.";
        return $"Your plan: {plan.Name.ToLowerInvariant()}\nPrice: {Money(price)} a {(yearly ? "year" : "month")} plus GST, {Money(price * 1.1m)} in all\nFirst payment: {first}";
    }

    public static string HowTo(Tenant tenant) =>
        "What to do:\n1. Press the button. You don't need to sign in.\n2. Type your card details and billing address.\n3. Press the button at the bottom of that page. That's it.\n\n" +
        "The page is run by Stripe, the company that handles our payments. Paddockside never sees your card number.\n\n" +
        "Stuck, or want a different plan? Reply to this email and we'll help.";

    public const string HowToUpdate =
        "What to do:\n1. Press the button. You don't need to sign in.\n2. Type your new card details and save them.\n3. We take the overdue payment straight away, and tell you on the page whether it went through.\n\n" +
        "The page is run by Stripe, the company that handles our payments. Paddockside never sees your card number.\n\n" +
        "Stuck? Reply to this email and we'll help.";

    /// <summary>Sends an email with a button to someone at a business, answered at support@; the error, if it wasn't accepted.</summary>
    public async Task<string?> SendAsync(string to, string subject, string before, string link, string after, string purpose, CancellationToken cancellationToken, string label = "Add your card")
    {
        if (!email.IsConfigured) return "email isn't set up";
        var rendered = renderer.RenderAction(subject, before, label, link, after, Why);
        var result = await email.SendAsync(new OutboundEmail(options.Value.FromAddress, Senders.Product, to, string.Empty, support.Value.ReplyTo, rendered.Subject, rendered.Html,
            rendered.Text, new Dictionary<string, string> { ["purpose"] = purpose }, TrackOpens: false), cancellationToken);
        if (!result.Accepted) logger.LogError("A {Purpose} email wasn't accepted for sending: {Error}", purpose, result.Error);
        return result.Accepted ? null : result.Error ?? "the provider refused it";
    }
}

/// <summary>A new business from the website (30 Dec 2026): made at once, on a free trial, with its admin invited. No card.</summary>
public sealed class SignUps(TenantScopedDb tenants, PaddocksideIdentityDbContext identity, StaffInvitations invitations, OperatorNotices notices, Audit.AuditLog audit,
    Sales.SalesDesk desk, TimeProvider clock, ILogger<SignUps> logger)
{
    public async Task StartAsync(string business, string name, string address, PlanSize plan, BillingCycle billing, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        // The form sent twice, or the invitation lost: another invitation to the same business, never a second one.
        var waiting = await identity.StaffInvitations.AsNoTracking()
            .Where(i => i.TenantId != null && i.Email == address && i.InvitedByPersonId == Guid.Empty && i.Role == MemberRole.TenantAdmin && i.AcceptedAt == null && i.RevokedAt == null)
            .OrderByDescending(i => i.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (waiting is not null && !(await tenants.OpenTenantIdsAsync(cancellationToken)).Contains(waiting.TenantId!.Value)) waiting = null; // that one has been closed
        if (waiting is not null)
        {
            if (now - waiting.CreatedAt > TimeSpan.FromMinutes(1))
                await invitations.SendAsync(waiting.TenantId, waiting.TenantName, address, MemberRole.TenantAdmin, Guid.Empty, "Paddockside", cancellationToken, name: name);
            return;
        }

        var tenant = new Tenant(business, await BillingEndpoints.FreeSlugAsync(tenants, identity, business, cancellationToken));
        tenant.SetPlan(plan, billing, null, null, $"Signed up online {BillingEndpoints.Day(now)}");
        tenant.SetTrial(now.AddDays(Plans.TrialDays));
        await using (var db = tenants.For(tenant.Id))
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync(cancellationToken);
        }

        var sent = await invitations.SendAsync(tenant.Id, tenant.Name, address, MemberRole.TenantAdmin, Guid.Empty, "Paddockside", cancellationToken, name: name);
        await audit.RecordAsync(tenant.Id, "tenant.signed-up", $"{tenant.Name} signed up online for a {Plans.TrialDays}-day free trial; {address} invited as its admin",
            "Tenant", tenant.Id, actor: (null, "Website"), kind: AuditActorKind.System, cancellationToken: cancellationToken);
        logger.LogInformation("Signed up online: {Business} ({Slug}); invitation sent: {Sent}.", tenant.Name, tenant.Slug, sent.Sent);
        await notices.RaiseAsync(tenant, OperatorAlertKind.SignedUp, $"SignedUp:{tenant.Id:N}", "Signed up online",
            $"{tenant.Name} started a free trial, choosing {Plans.Of(plan).Name}. {name} <{address}> is invited as its admin." + (sent.Sent ? "" : $" The invitation didn't send: {sent.Problem}"),
            cancellationToken);
        try
        {
            await desk.SetUpAsync(tenant.Id, tenant.Name, name, address, null, LeadSource.SignUp, "the website", cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "{Business} signed up, but couldn't be added to Sales.", tenant.Name); // the sign-up itself stands
        }
    }
}

/// <summary>An operator warning straight away (not at the hourly check), emailed to Paddockside once.</summary>
public sealed class OperatorNotices(TenantScopedDb tenants, Operators.OperatorMail mail, TimeProvider clock)
{
    public async Task RaiseAsync(Tenant tenant, OperatorAlertKind kind, string key, string title, string detail, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var db = tenants.For(tenant.Id);
        if (await db.OperatorAlerts.AnyAsync(a => a.Key == key, cancellationToken)) return;
        var alert = new OperatorAlert(tenant.Id, kind, key, title, detail, now);
        db.OperatorAlerts.Add(alert);
        await db.SaveChangesAsync(cancellationToken);
        if (mail.CanSend && await mail.SendAsync($"Paddockside: {tenant.Name}, {title.ToLowerInvariant()}", $"{tenant.Name}: {title}\n{detail}", "operator-alert", null, null, cancellationToken))
        {
            alert.Emailed(now);
            await db.SaveChangesAsync(cancellationToken);
        }
    }
}
