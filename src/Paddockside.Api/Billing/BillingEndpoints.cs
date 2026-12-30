using System.Globalization;
using System.Net.Mail;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Auth;
using Paddockside.Api.Operators;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Billing;

/// <summary>
/// Signing up and paying online (David, 4 Dec 2026). Anyone can sign up from the website: they choose a plan, Stripe's checkout
/// takes their card for a 30-day free trial, and when Stripe confirms it the business is made and its admin invited. Stripe
/// then tells us when the trial ends, payments succeed or fail, and subscriptions change or end. Admins manage their card,
/// invoices and plan on Stripe's billing page. Businesses set up by Paddockside (on a quote) aren't billed through Stripe.
/// </summary>
public static class BillingEndpoints
{
    public sealed record SignUpRequest(string? Business, string? Name, string? Email, string? Plan, string? Billing, string? Website);

    public sealed record SignUpStarted(string Url);

    /// <param name="Status">None (not billed online), Trialing, Active, PastDue or Cancelled.</param>
    /// <param name="TrialEnds">"4 Jan 2027", while trialing.</param>
    /// <param name="DaysLeft">Days of the trial left, while trialing.</param>
    public sealed record BillingView(string Status, string? TrialEnds, int? DaysLeft, decimal MonthlyPrice, bool CanManage);

    public sealed record PortalStarted(string Url);

    public const string WebhookPath = "/api/webhooks/stripe";

    /// <summary>The trial's last week: admins are reminded the card is about to be charged.</summary>
    public const int RemindDays = 7;

    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");

    public static void MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/signup/open", (IConfiguration configuration) => Results.Ok(new { open = Opening(configuration) == "true" })).AllowAnonymous();
        app.MapPost("/api/signup", SignUp).AllowAnonymous().RequireRateLimiting(AuthEndpoints.RateLimitPolicy);
        app.MapPost(WebhookPath, Webhook).AllowAnonymous().DisableAntiforgery();

        var account = app.MapGroup("/api/account/billing").RequireAuthorization(StaffPolicy.Name);
        account.MapGet("/", Get);
        account.MapPost("/portal", Portal);

        var ops = app.MapGroup("/api/ops/billing").RequireAuthorization(OperatorPolicy.Name);
        ops.MapPost("/setup", SetUp);
        ops.MapPost("/extras", async (ExtrasBilling extras, CancellationToken cancellationToken) => Results.Ok(new { billed = await extras.RunAsync(cancellationToken) }));
    }

    /// <summary>
    /// Signup:Open: "true" shows Start your free trial on the website; "test" lets /start work without showing it (for trying
    /// Stripe in test mode); anything else, signing up online is closed.
    /// </summary>
    public static string Opening(IConfiguration configuration) => configuration["Signup:Open"]?.Trim().ToLowerInvariant() ?? "false";

    /// <summary>The website's address: Site:BaseUrl, or the live one.</summary>
    public static string SiteUrl(IConfiguration configuration) => (configuration["Site:BaseUrl"] is { Length: > 0 } url ? url : "https://www.paddockside.com.au").TrimEnd('/');

    private static string? Clean(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length > max ? s.Trim()[..max] : s.Trim();

    private static async Task<IResult> SignUp(SignUpRequest request, IStripeGateway stripe, IConfiguration configuration, ILogger<SignUpRequest> logger,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(request.Website)) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Something went wrong. Try again.");
        var business = Clean(request.Business, Tenant.NameLength);
        var name = Clean(request.Name, 100);
        var email = Clean(request.Email, 200);
        if (business is null || business.Length < 2 || business.Any(c => char.IsControl(c) || c is '<' or '>' or '"' or '@') || !business.Any(char.IsLetterOrDigit))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Type your business's name.");
        if (name is null) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Type your name.");
        if (email is null || !MailAddress.TryCreate(email, out _)) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Type an email address we can send your invitation to.");
        if (!Enum.TryParse<PlanSize>(request.Plan, true, out var plan) || !Enum.IsDefined(plan)) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Choose how many horses you manage.");
        if (!Enum.TryParse<BillingCycle>(request.Billing, true, out var billing) || !Enum.IsDefined(billing)) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Choose monthly or yearly.");

        if (!stripe.IsConfigured || Opening(configuration) is not ("true" or "test"))
        {
            logger.LogWarning("A sign-up from {Business} couldn't start: signing up online is closed or Stripe isn't set up.", business);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Signing up online isn't open yet. Use the enquiry form and we'll set you up.");
        }

        var site = SiteUrl(configuration);
        try
        {
            var url = await stripe.CheckoutAsync(new CheckoutRequest(plan, billing, email, business, name, Legal.LegalEndpoints.Ask(configuration),
                $"{site}/welcome", $"{site}/start?plan={plan.ToString().ToLowerInvariant()}"), cancellationToken);
            logger.LogInformation("Sign-up started for {Business} on {Plan} {Billing}.", business, plan, billing);
            return Results.Ok(new SignUpStarted(url));
        }
        catch (Exception ex) when (ex is Stripe.StripeException or InvalidOperationException)
        {
            logger.LogError(ex, "A sign-up from {Business} couldn't start at Stripe.", business);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Signing up didn't start. Try again in a minute.");
        }
    }

    private static async Task<IResult> Webhook(HttpContext http, IStripeGateway stripe, StripeNotices notices, CancellationToken cancellationToken)
    {
        if (!stripe.IsConfigured) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
        var json = await reader.ReadToEndAsync(cancellationToken);
        if (stripe.Read(json, http.Request.Headers["Stripe-Signature"].ToString()) is not { } notice) return Results.BadRequest();
        await notices.HandleAsync(notice, cancellationToken);
        return Results.Ok();
    }

    public static BillingView View(Tenant tenant, DateTimeOffset now, bool canManage)
    {
        int? daysLeft = tenant.Subscription == SubscriptionStatus.Trialing && tenant.TrialEndsAt is { } end ? Math.Max(0, (int)Math.Ceiling((end - now).TotalDays)) : null;
        var trialEnds = tenant.Subscription == SubscriptionStatus.Trialing && tenant.TrialEndsAt is { } at
            ? TimeZoneInfo.ConvertTime(at, Sydney).ToString("d MMM yyyy", CultureInfo.InvariantCulture) : null;
        return new BillingView(tenant.Subscription.ToString(), trialEnds, daysLeft, tenant.MonthlyPrice, canManage && tenant.StripeCustomerId is not null);
    }

    private static bool IsAdmin(ClaimsPrincipal user) => user.FindFirstValue(SessionClaims.Role) == nameof(MemberRole.TenantAdmin);

    private static async Task<IResult> Get(ClaimsPrincipal user, PaddocksideDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (user.FindFirstValue(SessionClaims.Role) is not (nameof(MemberRole.TenantAdmin) or nameof(MemberRole.Manager))) return Results.Forbid();
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return tenant is null ? Results.Forbid() : Results.Ok(View(tenant, clock.GetUtcNow(), IsAdmin(user) && !user.HasClaim(c => c.Type == SessionClaims.SupportSession)));
    }

    private static async Task<IResult> Portal(HttpContext http, PaddocksideDbContext db, IStripeGateway stripe, IConfiguration configuration, AuditLog audit,
        ILogger<BillingView> logger, CancellationToken cancellationToken)
    {
        if (!IsAdmin(http.User) || http.User.HasClaim(c => c.Type == SessionClaims.SupportSession)) return Results.Forbid();
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (tenant?.StripeCustomerId is not { } customer)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Your plan is billed by Paddockside directly. Contact us to change it.");
        if (!stripe.IsConfigured) return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Billing isn't available right now. Try again later.");
        try
        {
            var returnUrl = $"{http.Request.Scheme}://{http.Request.Host}/usage";
            var url = await stripe.PortalAsync(customer, returnUrl, cancellationToken);
            await audit.RecordAsync(tenant.Id, "billing.opened", "Opened the billing page (card, invoices, plan)", cancellationToken: cancellationToken);
            return Results.Ok(new PortalStarted(url));
        }
        catch (Exception ex) when (ex is Stripe.StripeException or InvalidOperationException)
        {
            logger.LogError(ex, "The billing page for {Tenant} couldn't open.", tenant.Id);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The billing page didn't open. Try again in a minute.");
        }
    }

    private static async Task<IResult> SetUp(IStripeGateway stripe, IConfiguration configuration, ILogger<BillingView> logger, CancellationToken cancellationToken)
    {
        if (!stripe.IsConfigured) return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Stripe's keys aren't set (Stripe--SecretKey and Stripe--WebhookSecret in Key Vault).");
        try
        {
            return Results.Ok(new { done = await stripe.SetUpAsync(SiteUrl(configuration), cancellationToken) });
        }
        catch (Stripe.StripeException ex)
        {
            logger.LogError(ex, "Setting up Stripe failed.");
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: $"Stripe said: {ex.Message}");
        }
    }

    /// <summary>A short name for a new business's email addresses, from its name, that no other business has.</summary>
    public static async Task<string> FreeSlugAsync(TenantScopedDb tenants, string name, CancellationToken cancellationToken)
    {
        var letters = new string(name.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9').ToArray());
        if (letters.Length == 0) letters = "business";
        if (letters.Length > 26) letters = letters[..26];
        if (!Tenant.IsReservedSlug(letters) && await tenants.TenantIdForSlugAsync(letters, cancellationToken) is null) return letters;
        for (var n = 2; n < 1000; n++)
            if (await tenants.TenantIdForSlugAsync($"{letters}{n}", cancellationToken) is null) return $"{letters}{n}";
        return $"{letters[..Math.Min(20, letters.Length)]}{Guid.NewGuid():N}"[..30];
    }
}

/// <summary>What Paddockside does with each notice from Stripe. Every notice can arrive twice, or out of order.</summary>
public sealed class StripeNotices(TenantScopedDb tenants, IStripeGateway stripe, StaffInvitations invitations, OperatorMail mail, AuditLog audit,
    Sales.SalesDesk desk, TimeProvider clock, ILogger<StripeNotices> logger)
{
    public async Task HandleAsync(StripeNotice notice, CancellationToken cancellationToken)
    {
        switch (notice.Type)
        {
            case "checkout.session.completed":
                await SignedUpAsync(notice, cancellationToken);
                break;
            case "customer.subscription.created" or "customer.subscription.updated" or "customer.subscription.deleted":
                await SubscriptionAsync(notice, cancellationToken);
                break;
            case "invoice.payment_failed":
                await PaymentFailedAsync(notice, cancellationToken);
                break;
            default:
                logger.LogInformation("Stripe notice {Type} ({Id}) needs nothing doing.", notice.Type, notice.Id);
                break;
        }
    }

    public static SubscriptionStatus StatusFrom(string? stripeStatus) => stripeStatus switch
    {
        "trialing" => SubscriptionStatus.Trialing,
        "active" => SubscriptionStatus.Active,
        "past_due" or "unpaid" or "incomplete" => SubscriptionStatus.PastDue,
        "canceled" or "incomplete_expired" => SubscriptionStatus.Cancelled,
        _ => SubscriptionStatus.PastDue,
    };

    private async Task SignedUpAsync(StripeNotice notice, CancellationToken cancellationToken)
    {
        if (notice.CheckoutId is not { } checkoutId || notice.CustomerId is not { } customerId || notice.Metadata is not { } meta
            || meta.GetValueOrDefault("business") is not { Length: > 0 } business || meta.GetValueOrDefault("email") is not { Length: > 0 } email)
        {
            logger.LogWarning("A Stripe checkout ({Id}) isn't one of Paddockside's sign-ups; ignored.", notice.CheckoutId);
            return;
        }

        if (await tenants.TenantIdForStripeAsync(checkoutId: checkoutId, customerId: null, cancellationToken) is not null) return; // already made

        var tenant = new Tenant(business, await BillingEndpoints.FreeSlugAsync(tenants, business, cancellationToken));
        var plan = Enum.TryParse<PlanSize>(meta.GetValueOrDefault("plan"), out var p) ? p : PlanSize.Small;
        var billing = Enum.TryParse<BillingCycle>(meta.GetValueOrDefault("billing"), out var b) ? b : BillingCycle.Monthly;
        tenant.SetPlan(plan, billing, null, null, $"Signed up online {clock.GetUtcNow():d MMM yyyy}");
        tenant.SignedUp(checkoutId, customerId, notice.SubscriptionId);
        var subscription = notice.SubscriptionId is { } subscriptionId ? await stripe.SubscriptionAsync(subscriptionId, cancellationToken) : null;
        tenant.SubscriptionChanged(notice.SubscriptionId, subscription is null ? SubscriptionStatus.Trialing : StatusFrom(subscription.Status),
            subscription?.TrialEnd ?? clock.GetUtcNow().AddDays(Plans.TrialDays));

        await using (var db = tenants.For(tenant.Id))
        {
            db.Tenants.Add(tenant);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                if (await tenants.TenantIdForStripeAsync(checkoutId, null, cancellationToken) is not null) return; // the same notice, handled at the same moment
                throw;
            }
        }

        var admin = meta.GetValueOrDefault("admin");
        var sent = await invitations.SendAsync(tenant.Id, tenant.Name, email, MemberRole.TenantAdmin, Guid.Empty, "Paddockside", cancellationToken, name: admin);
        await audit.RecordAsync(tenant.Id, "tenant.signed-up",
            $"{tenant.Name} signed up online for {Plans.Of(plan).Name}, {billing.ToString().ToLowerInvariant()}, with a {Plans.TrialDays}-day free trial; {email} invited as its admin",
            "Tenant", tenant.Id, actor: (null, "Stripe"), kind: AuditActorKind.System, cancellationToken: cancellationToken);
        logger.LogInformation("Signed up online: {Business} ({Slug}); invitation sent: {Sent}.", tenant.Name, tenant.Slug, sent.Sent);

        await RaiseAsync(tenant, OperatorAlertKind.SignedUp, $"SignedUp:{checkoutId}", "Signed up online",
            $"{tenant.Name} signed up for {Plans.Of(plan).Name} ({billing.ToString().ToLowerInvariant()}). {admin} <{email}> is invited as its admin." +
            (sent.Sent ? "" : $" The invitation didn't send: {sent.Problem}"), cancellationToken);

        try
        {
            await desk.SetUpAsync(tenant.Id, tenant.Name, admin, email, null, LeadSource.SignUp, "Stripe", cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "{Business} signed up, but couldn't be added to Sales.", tenant.Name); // the sign-up itself stands
        }
    }

    private async Task SubscriptionAsync(StripeNotice notice, CancellationToken cancellationToken)
    {
        if (notice.CustomerId is null || await tenants.TenantIdForStripeAsync(null, notice.CustomerId, cancellationToken) is not { } tenantId)
        {
            logger.LogInformation("Stripe notice {Type} for customer {Customer}, not (yet) a business here.", notice.Type, notice.CustomerId);
            return;
        }

        await using var db = tenants.For(tenantId);
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        if (tenant.StripeSubscriptionId is { } current && notice.SubscriptionId is { } incoming && current != incoming && notice.Type != "customer.subscription.created")
            return; // an older subscription of theirs
        var before = tenant.Subscription;
        var status = notice.Type == "customer.subscription.deleted" ? SubscriptionStatus.Cancelled : StatusFrom(notice.Status);
        tenant.SubscriptionChanged(notice.SubscriptionId, status, notice.TrialEnd);
        if (StripeGateway.FromPriceKey(notice.PriceKey) is { } chosen && (chosen.Plan != tenant.Plan || chosen.Billing != tenant.Billing))
            tenant.SetPlan(chosen.Plan, chosen.Billing, tenant.CustomEmailAllowance, tenant.CustomMonthlyPrice, tenant.PlanNote);
        await db.SaveChangesAsync(cancellationToken);

        if (before != status)
        {
            await audit.RecordAsync(tenant.Id, "billing.status", $"Subscription is now {Words(status)} (was {Words(before)})", "Tenant", tenant.Id,
                actor: (null, "Stripe"), kind: AuditActorKind.System, cancellationToken: cancellationToken);
            if (status == SubscriptionStatus.Cancelled)
                await RaiseAsync(tenant, OperatorAlertKind.Cancelled, $"Cancelled:{notice.SubscriptionId}", "Cancelled their subscription",
                    $"{tenant.Name}'s subscription has ended. They still have access until you decide otherwise.", cancellationToken);
        }
    }

    private async Task PaymentFailedAsync(StripeNotice notice, CancellationToken cancellationToken)
    {
        if (notice.CustomerId is null || await tenants.TenantIdForStripeAsync(null, notice.CustomerId, cancellationToken) is not { } tenantId) return;
        await using var db = tenants.For(tenantId);
        var tenant = await db.Tenants.SingleAsync(cancellationToken);
        if (tenant.Subscription is not (SubscriptionStatus.Cancelled or SubscriptionStatus.PastDue))
        {
            tenant.SubscriptionChanged(null, SubscriptionStatus.PastDue, null);
            await db.SaveChangesAsync(cancellationToken);
        }

        await RaiseAsync(tenant, OperatorAlertKind.PaymentFailed, $"PaymentFailed:{notice.InvoiceId}", "A card payment failed",
            $"{tenant.Name}'s payment of ${notice.AmountDue:0.00} didn't go through. Stripe will try again, and their admins see a notice to update their card.",
            cancellationToken);
    }

    private static string Words(SubscriptionStatus status) => status switch
    {
        SubscriptionStatus.Trialing => "on its free trial",
        SubscriptionStatus.Active => "active",
        SubscriptionStatus.PastDue => "waiting on a failed payment",
        SubscriptionStatus.Cancelled => "cancelled",
        _ => "not billed online",
    };

    /// <summary>An operator warning straight away (not at the hourly check), emailed to Paddockside once.</summary>
    private async Task RaiseAsync(Tenant tenant, OperatorAlertKind kind, string key, string title, string detail, CancellationToken cancellationToken)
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
