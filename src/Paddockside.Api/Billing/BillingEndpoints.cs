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
/// Signing up and paying online (David, 4 and 30 Dec 2026). Every new business, from the website or set up by an operator, starts
/// on a 30-day free trial with no card. It moves to paying when its admin adds a card on Plan and usage, or from the link an
/// operator emails them (<see cref="Upgrades"/>); the first payment is when the trial ends. Stripe then tells us when payments
/// succeed or fail and subscriptions change or end. Admins manage their card, invoices and plan on Stripe's billing page.
/// </summary>
public static class BillingEndpoints
{
    public sealed record SignUpRequest(string? Business, string? Name, string? Email, string? Plan, string? Billing, string? Website);

    /// <param name="Status">None (not billed online), Trialing, Active, PastDue or Cancelled.</param>
    /// <param name="TrialEnds">"4 Jan 2027", while trialing.</param>
    /// <param name="DaysLeft">Days of the trial left, while trialing.</param>
    /// <param name="HasCard">A card has been added at Stripe.</param>
    /// <param name="ViewOnlyFrom">"11 Jan 2027": when staff can only look, if no card is added.</param>
    /// <param name="CanUpgrade">This person can add a card now.</param>
    /// <param name="Plans">What they can choose, when they can upgrade.</param>
    public sealed record BillingView(string Status, string? TrialEnds, int? DaysLeft, decimal MonthlyPrice, bool CanManage,
        bool HasCard = false, string? ViewOnlyFrom = null, bool ViewOnly = false, bool CanUpgrade = false, IReadOnlyList<PlanChoice>? Plans = null);

    /// <param name="Fits">It includes as many horses as they manage now.</param>
    public sealed record PlanChoice(string Plan, string Name, decimal Monthly, decimal Yearly, bool Fits);

    public sealed record UpgradeRequest(string? Plan, string? Billing);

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
        account.MapPost("/upgrade", Upgrade);
        app.MapGet("/pay/{token}", Pay).AllowAnonymous().RequireRateLimiting(AuthEndpoints.RateLimitPolicy);

        var ops = app.MapGroup("/api/ops/billing").RequireAuthorization(OperatorPolicy.Name);
        ops.MapPost("/setup", SetUp);
        ops.MapPost("/extras", async (ExtrasBilling extras, CancellationToken cancellationToken) => Results.Ok(new { billed = await extras.RunAsync(cancellationToken) }));
    }

    /// <summary>
    /// Signup:Open: "true" shows Start your free trial on the website; "test" lets /start work without showing it; anything else, signing up online is closed.
    /// </summary>
    public static string Opening(IConfiguration configuration) => configuration["Signup:Open"]?.Trim().ToLowerInvariant() ?? "false";

    /// <summary>The website's address: Site:BaseUrl, or the live one.</summary>
    public static string SiteUrl(IConfiguration configuration) => (configuration["Site:BaseUrl"] is { Length: > 0 } url ? url : "https://www.paddockside.com.au").TrimEnd('/');

    private static string? Clean(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length > max ? s.Trim()[..max] : s.Trim();

    /// <summary>Makes the business on a free trial and invites its admin. Nothing is asked about paying.</summary>
    private static async Task<IResult> SignUp(SignUpRequest request, SignUps signUps, IConfiguration configuration, ILogger<SignUpRequest> logger,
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

        if (Opening(configuration) is not ("true" or "test"))
        {
            logger.LogWarning("A sign-up from {Business} couldn't start: signing up online is closed.", business);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Signing up online isn't open yet. Use the enquiry form and we'll set you up.");
        }

        await signUps.StartAsync(business, name, email, plan, billing, cancellationToken);
        return Results.NoContent();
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

    public static BillingView View(Tenant tenant, DateTimeOffset now, bool canManage, int? horses = null)
    {
        int? daysLeft = tenant.Subscription == SubscriptionStatus.Trialing && tenant.TrialEndsAt is { } end ? Math.Max(0, (int)Math.Ceiling((end - now).TotalDays)) : null;
        var canUpgrade = canManage && !tenant.HasLiveSubscription && tenant.CustomMonthlyPrice is null && horses is not null && tenant.Subscription != SubscriptionStatus.None;
        return new BillingView(tenant.Subscription.ToString(), tenant.Subscription == SubscriptionStatus.Trialing && tenant.TrialEndsAt is { } at ? Day(at) : null, daysLeft,
            tenant.MonthlyPrice, canManage && tenant.StripeCustomerId is not null, tenant.HasLiveSubscription,
            tenant.ViewOnlyFrom is { } from ? Day(from) : null, tenant.IsViewOnly(now), canUpgrade,
            canUpgrade ? Plans.All.Select(p => new PlanChoice(p.Size.ToString(), p.Name, p.Monthly, p.Yearly, p.HorseLimit is null || horses <= p.HorseLimit)).ToList() : null);
    }

    /// <summary>"4 Jan 2027", in Sydney.</summary>
    public static string Day(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, Sydney).ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    private static bool IsAdmin(ClaimsPrincipal user) => user.FindFirstValue(SessionClaims.Role) == nameof(MemberRole.TenantAdmin);

    private static async Task<IResult> Get(ClaimsPrincipal user, PaddocksideDbContext db, UsageReader reader, TimeProvider clock, CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (tenant is null) return Results.Forbid();
        var now = clock.GetUtcNow();
        if (user.FindFirstValue(SessionClaims.Role) is not (nameof(MemberRole.TenantAdmin) or nameof(MemberRole.Manager))) // only whether they can work
            return tenant.IsViewOnly(now) ? Results.Ok(new BillingView("Trialing", null, null, 0, false, ViewOnly: true)) : Results.Forbid();
        var admin = IsAdmin(user) && !user.HasClaim(c => c.Type == SessionClaims.SupportSession);
        return Results.Ok(View(tenant, now, admin, admin && !tenant.HasLiveSubscription ? await Upgrades.HorsesAsync(reader, tenant.Id, now, cancellationToken) : null));
    }

    /// <summary>An admin chooses a plan and goes to Stripe's page to add their card.</summary>
    private static async Task<IResult> Upgrade(UpgradeRequest request, HttpContext http, PaddocksideDbContext db, Upgrades upgrades, AuditLog audit, CancellationToken cancellationToken)
    {
        if (!IsAdmin(http.User) || http.User.HasClaim(c => c.Type == SessionClaims.SupportSession)) return Results.Forbid();
        if (!Enum.TryParse<PlanSize>(request.Plan, true, out var plan) || !Enum.IsDefined(plan) || !Enum.TryParse<BillingCycle>(request.Billing, true, out var billing) || !Enum.IsDefined(billing))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Choose a plan, and monthly or yearly.");
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        var app = $"{http.Request.Scheme}://{http.Request.Host}";
        var (url, problem) = await upgrades.CheckoutAsync(tenant, plan, billing, http.User.FindFirstValue(ClaimTypes.Email)!, $"{app}/usage?card=added", $"{app}/usage", cancellationToken);
        if (url is null) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: problem);
        await audit.RecordAsync(tenant.Id, "billing.upgrade-started", $"Went to add a card for {Plans.Of(plan).Name}, {billing.ToString().ToLowerInvariant()}", "Tenant", tenant.Id, cancellationToken: cancellationToken);
        return Results.Ok(new PortalStarted(url));
    }

    /// <summary>
    /// The button in the "add your card" email: straight on to Stripe's page, with no signing in. The token can only do this;
    /// a used or unknown one goes to a page that says so.
    /// </summary>
    private static async Task<IResult> Pay(string token, HttpContext http, TenantScopedDb tenants, Upgrades upgrades, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (token.Length is < 20 or > 100 || await tenants.TenantIdForCardLinkAsync(token, cancellationToken) is not { } id) return Results.Redirect("/card?state=used");
        await using var db = tenants.For(id);
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(cancellationToken);
        if (tenant.HasLiveSubscription) return Results.Redirect("/card?state=used");
        var app = $"{http.Request.Scheme}://{http.Request.Host}";
        var (url, _) = await upgrades.CheckoutAsync(tenant, tenant.Plan, tenant.Billing, tenant.CardAskedTo ?? "", $"{app}/card?state=added", $"{app}/card?state=stopped", cancellationToken, checkFit: false);
        return Results.Redirect(url ?? "/card?state=problem");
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
public sealed class StripeNotices(TenantScopedDb tenants, IStripeGateway stripe, OperatorNotices notices, AuditLog audit, TimeProvider clock, ILogger<StripeNotices> logger)
{
    public async Task HandleAsync(StripeNotice notice, CancellationToken cancellationToken)
    {
        switch (notice.Type)
        {
            case "checkout.session.completed":
                await CardAddedAsync(notice, cancellationToken);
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

    /// <summary>A business finished Stripe's checkout: it has a card, on the plan it chose there.</summary>
    private async Task CardAddedAsync(StripeNotice notice, CancellationToken cancellationToken)
    {
        if (notice.CheckoutId is not { } checkoutId || notice.CustomerId is not { } customerId || notice.SubscriptionId is not { } subscriptionId
            || !Guid.TryParse(notice.Metadata?.GetValueOrDefault("tenant"), out var tenantId))
        {
            logger.LogWarning("A Stripe checkout ({Id}) isn't one of Paddockside's; ignored.", notice.CheckoutId);
            return;
        }

        await using var db = tenants.For(tenantId);
        if (await db.Tenants.SingleOrDefaultAsync(cancellationToken) is not { } tenant)
        {
            logger.LogError("Stripe checkout {Id} is for {Tenant}, which isn't a business here.", checkoutId, tenantId);
            return;
        }

        if (tenant.StripeCheckoutId == checkoutId) return; // the same notice again
        if (tenant.HasLiveSubscription && tenant.StripeSubscriptionId != subscriptionId)
        {
            // Two checkouts finished (the email's button and the app, say): keep the first, so they're never charged twice.
            await stripe.CancelAsync(subscriptionId, cancellationToken);
            await notices.RaiseAsync(tenant, OperatorAlertKind.CardAdded, $"CardTwice:{subscriptionId}", "Added their card twice",
                $"{tenant.Name} went through Stripe's checkout twice. The second subscription ({subscriptionId}) has been cancelled; if it charged them, refund it in Stripe.", cancellationToken);
            return;
        }

        var now = clock.GetUtcNow();
        var subscription = await stripe.SubscriptionAsync(subscriptionId, cancellationToken);
        var status = subscription is not null ? StatusFrom(subscription.Status) : tenant.TrialEndsAt > now ? SubscriptionStatus.Trialing : SubscriptionStatus.Active;
        tenant.CardAdded(checkoutId, customerId, subscriptionId, status, subscription?.TrialEnd, now);
        var (plan, billing) = StripeGateway.FromPriceKey(subscription?.PriceKey)
            ?? (Enum.TryParse<PlanSize>(notice.Metadata!.GetValueOrDefault("plan"), out var p) ? p : tenant.Plan,
                Enum.TryParse<BillingCycle>(notice.Metadata!.GetValueOrDefault("billing"), out var b) ? b : tenant.Billing);
        tenant.SetPlan(plan, billing, tenant.CustomEmailAllowance, tenant.CustomMonthlyPrice, tenant.PlanNote);
        await db.SaveChangesAsync(cancellationToken);

        var from = status == SubscriptionStatus.Trialing ? $"first payment {BillingEndpoints.Day(tenant.TrialEndsAt!.Value)}, when the free trial ends" : "paying from today";
        await audit.RecordAsync(tenant.Id, "billing.card-added", $"Card added for {Plans.Of(plan).Name}, {billing.ToString().ToLowerInvariant()}; {from}", "Tenant", tenant.Id,
            actor: (null, "Stripe"), kind: AuditActorKind.System, cancellationToken: cancellationToken);
        await notices.RaiseAsync(tenant, OperatorAlertKind.CardAdded, $"CardAdded:{subscriptionId}", "Added their card",
            $"{tenant.Name} is on {Plans.Of(plan).Name}, {billing.ToString().ToLowerInvariant()}: {from}.", cancellationToken);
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
                await notices.RaiseAsync(tenant, OperatorAlertKind.Cancelled, $"Cancelled:{notice.SubscriptionId}", "Cancelled their subscription",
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

        await notices.RaiseAsync(tenant, OperatorAlertKind.PaymentFailed, $"PaymentFailed:{notice.InvoiceId}", "A card payment failed",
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
}
