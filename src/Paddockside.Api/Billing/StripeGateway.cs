using Paddockside.Domain;
using Stripe;
using Stripe.Checkout;

namespace Paddockside.Api.Billing;

/// <summary>What a business adding its card asks Stripe's checkout for (30 Dec 2026).</summary>
/// <param name="CustomerId">Its Stripe customer, when it has paid by card before.</param>
/// <param name="TrialEndsAt">When its free trial ends: the first payment is then, or straight away once that's past.</param>
public sealed record CheckoutRequest(Guid TenantId, PlanSize Plan, BillingCycle Billing, string Email, string BusinessName, string? CustomerId, DateTimeOffset? TrialEndsAt,
    bool AskTerms, string SuccessUrl, string CancelUrl);

/// <summary>A notice from Stripe, as much of it as Paddockside uses.</summary>
/// <param name="Status">A subscription's status in Stripe's words: trialing, active, past_due, unpaid, canceled, incomplete…</param>
/// <param name="PriceKey">The subscription's price, by its lookup key ("paddockside_small_monthly").</param>
public sealed record StripeNotice(string Id, string Type, string? CheckoutId = null, string? CustomerId = null, string? SubscriptionId = null,
    string? Status = null, DateTimeOffset? TrialEnd = null, string? PriceKey = null, IReadOnlyDictionary<string, string>? Metadata = null,
    string? InvoiceId = null, decimal? AmountDue = null);

/// <summary>A subscription as Stripe has it now.</summary>
public sealed record StripeSubscription(string Id, string Status, DateTimeOffset? TrialEnd, string? PriceKey);

/// <summary>A subscription for the Health page: who, its status, its plan and price (per <see cref="Interval"/>, in dollars).</summary>
public sealed record StripeSubscriptionRow(string Id, string CustomerId, string? Customer, string Status, string? PriceKey, decimal Amount, string Interval,
    DateTimeOffset? TrialEnd);

/// <summary>Stripe for the Health page: live or test, the subscriptions, and this month's charges, fees and payouts.</summary>
public sealed record StripeOverview(bool Live, string Currency, IReadOnlyList<StripeSubscriptionRow> Subscriptions, decimal ChargedThisMonth,
    decimal FeesThisMonth, decimal PaidOutThisMonth);

/// <summary>
/// Paddockside's dealings with Stripe (David, 4 Dec 2026), behind an interface so the tests never reach Stripe. The keys are
/// Stripe:SecretKey and Stripe:WebhookSecret in Key Vault; test keys until the terms are final.
/// </summary>
public interface IStripeGateway
{
    bool IsConfigured { get; }

    /// <summary>Starts a checkout for a business to add its card and pay for its plan; returns the address of Stripe's checkout page.</summary>
    Task<string> CheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken);

    /// <summary>Opens Stripe's billing page for a customer; returns its address.</summary>
    Task<string> PortalAsync(string customerId, string returnUrl, CancellationToken cancellationToken);

    /// <summary>Opens Stripe's page for replacing a customer's card, and nothing else; returns its address.</summary>
    /// <param name="doneUrl">Where they go once a new card is saved.</param>
    /// <param name="backUrl">Where they go if they turn back.</param>
    Task<string> UpdateCardAsync(string customerId, string doneUrl, string backUrl, CancellationToken cancellationToken);

    /// <summary>Uses the customer's newest card for the subscription from now on, and tries whatever is overdue on it.</summary>
    Task PayOverdueAsync(string customerId, string subscriptionId, CancellationToken cancellationToken);

    Task<StripeSubscription?> SubscriptionAsync(string subscriptionId, CancellationToken cancellationToken);

    /// <summary>Ends a subscription now: one made twice by mistake.</summary>
    Task CancelAsync(string subscriptionId, CancellationToken cancellationToken);

    /// <summary>Bills a month's extra emails and texts on their own invoice, charged to the card; returns the invoice's id.</summary>
    Task<string> ExtrasInvoiceAsync(string customerId, string month, string monthName, int extraThousands, int texts, CancellationToken cancellationToken);

    /// <summary>Makes sure the products, prices, GST rate and billing page exist in the Stripe account; says what it did.</summary>
    Task<IReadOnlyList<string>> SetUpAsync(string siteUrl, CancellationToken cancellationToken);

    /// <summary>The subscriptions, live or test, and this month's money, for the Health page.</summary>
    Task<StripeOverview> OverviewAsync(DateTimeOffset monthStart, CancellationToken cancellationToken);

    /// <summary>A webhook's body, if its signature is Stripe's; null otherwise.</summary>
    StripeNotice? Read(string json, string signature);
}

public sealed class StripeGateway(IConfiguration configuration, ILogger<StripeGateway> logger) : IStripeGateway
{
    public const string ExtraEmailsKey = "paddockside_extra_emails_1000", TextKey = "paddockside_text";
    private const string Marker = "paddockside";

    public static string PriceKey(PlanSize plan, BillingCycle billing) => $"paddockside_{plan.ToString().ToLowerInvariant()}_{billing.ToString().ToLowerInvariant()}";

    /// <summary>The plan and cycle a price's lookup key stands for, if it's one of ours.</summary>
    public static (PlanSize Plan, BillingCycle Billing)? FromPriceKey(string? key)
    {
        foreach (var plan in Enum.GetValues<PlanSize>())
            foreach (var billing in Enum.GetValues<BillingCycle>())
                if (PriceKey(plan, billing) == key) return (plan, billing);
        return null;
    }

    private string? SecretKey => configuration["Stripe:SecretKey"] is { Length: > 0 } key ? key : null;

    public bool IsConfigured => SecretKey is not null && configuration["Stripe:WebhookSecret"] is { Length: > 0 };

    private StripeClient Client => new(SecretKey ?? throw new InvalidOperationException("Stripe isn't set up: Stripe:SecretKey is missing."));

    public async Task<string> CheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken)
    {
        var client = Client;
        var price = await PriceAsync(client, PriceKey(request.Plan, request.Billing), cancellationToken);
        var gst = await GstAsync(client, create: false, cancellationToken);
        var metadata = new Dictionary<string, string>
        {
            ["tenant"] = request.TenantId.ToString(), ["business"] = request.BusinessName,
            ["plan"] = request.Plan.ToString(), ["billing"] = request.Billing.ToString(),
        };
        var (trialEnd, trialDays) = TrialTerms(request.TrialEndsAt, DateTimeOffset.UtcNow);
        var options = new SessionCreateOptions
        {
            Mode = "subscription",
            Customer = request.CustomerId,
            CustomerEmail = request.CustomerId is null && request.Email.Length > 0 ? request.Email : null,
            CustomerUpdate = request.CustomerId is null ? null : new SessionCustomerUpdateOptions { Name = "auto", Address = "auto" }, // needed to collect an ABN again
            LineItems = [new SessionLineItemOptions { Price = price.Id, Quantity = 1 }],
            PaymentMethodCollection = "always",
            BillingAddressCollection = "required",
            TaxIdCollection = new SessionTaxIdCollectionOptions { Enabled = true },
            SubscriptionData = new SessionSubscriptionDataOptions
            {
                TrialEnd = trialEnd,
                TrialPeriodDays = trialDays,
                DefaultTaxRates = gst is null ? null : [gst.Id],
                Metadata = metadata,
                Description = $"Paddockside for {request.BusinessName}",
            },
            Metadata = metadata,
            SuccessUrl = request.SuccessUrl,
            CancelUrl = request.CancelUrl,
            ConsentCollection = request.AskTerms ? new SessionConsentCollectionOptions { TermsOfService = "required" } : null,
        };
        var session = await new SessionService(client).CreateAsync(options, cancellationToken: cancellationToken);
        return session.Url;
    }

    /// <summary>
    /// What's left of the trial, in Stripe's terms: its end, or in its last three days a number of whole days, because Stripe
    /// refuses an end less than 48 hours away (and a checkout can stay open for a day). Neither once it's over: charged now.
    /// </summary>
    public static (DateTime? End, long? Days) TrialTerms(DateTimeOffset? endsAt, DateTimeOffset now) =>
        endsAt is not { } end || end <= now ? (null, null)
        : end - now > TimeSpan.FromHours(72) ? (end.UtcDateTime, null)
        : (null, (long)Math.Ceiling((end - now).TotalDays));

    public Task CancelAsync(string subscriptionId, CancellationToken cancellationToken) =>
        new SubscriptionService(Client).CancelAsync(subscriptionId, cancellationToken: cancellationToken);

    public Task<string> PortalAsync(string customerId, string returnUrl, CancellationToken cancellationToken) =>
        PortalAsync(customerId, returnUrl, null, cancellationToken);

    public Task<string> UpdateCardAsync(string customerId, string doneUrl, string backUrl, CancellationToken cancellationToken) =>
        PortalAsync(customerId, backUrl, new Stripe.BillingPortal.SessionFlowDataOptions
        {
            Type = "payment_method_update",
            AfterCompletion = new() { Type = "redirect", Redirect = new() { ReturnUrl = doneUrl } },
        }, cancellationToken);

    private async Task<string> PortalAsync(string customerId, string returnUrl, Stripe.BillingPortal.SessionFlowDataOptions? flow, CancellationToken cancellationToken)
    {
        var client = Client;
        var configurations = await new Stripe.BillingPortal.ConfigurationService(client).ListAsync(
            new Stripe.BillingPortal.ConfigurationListOptions { Active = true, Limit = 100 }, cancellationToken: cancellationToken);
        var ours = configurations.Data.FirstOrDefault(c => c.Metadata?.ContainsKey(Marker) == true);
        var session = await new Stripe.BillingPortal.SessionService(client).CreateAsync(new Stripe.BillingPortal.SessionCreateOptions
        {
            Customer = customerId, ReturnUrl = returnUrl, Configuration = ours?.Id, FlowData = flow,
        }, cancellationToken: cancellationToken);
        return session.Url;
    }

    public async Task PayOverdueAsync(string customerId, string subscriptionId, CancellationToken cancellationToken)
    {
        // Stripe saves the new card on the customer. The subscription can still have the old one, which would win, and nothing
        // overdue is tried again until Stripe's next retry, if there is one.
        var client = Client;
        var customer = await new CustomerService(client).GetAsync(customerId, cancellationToken: cancellationToken);
        var card = customer.InvoiceSettings?.DefaultPaymentMethodId;
        if (card is not null)
            await new SubscriptionService(client).UpdateAsync(subscriptionId, new SubscriptionUpdateOptions { DefaultPaymentMethod = card }, cancellationToken: cancellationToken);

        var invoices = new InvoiceService(client);
        var open = await invoices.ListAsync(new InvoiceListOptions { Customer = customerId, Status = "open", CollectionMethod = "charge_automatically", Limit = 100 }, cancellationToken: cancellationToken);
        foreach (var invoice in open.Data.OrderBy(i => i.Created))
        {
            try
            {
                await invoices.PayAsync(invoice.Id, new InvoicePayOptions { PaymentMethod = card }, cancellationToken: cancellationToken);
            }
            catch (StripeException ex)
            {
                logger.LogWarning("Overdue invoice {Invoice} still wasn't paid: {Message}", invoice.Id, ex.Message); // declined, or paid a moment ago
            }
        }
    }

    public async Task<StripeOverview> OverviewAsync(DateTimeOffset monthStart, CancellationToken cancellationToken)
    {
        var client = Client;
        var subscriptions = new List<StripeSubscriptionRow>();
        var recentlyCancelled = monthStart.AddMonths(-1);
        await foreach (var s in new SubscriptionService(client).ListAutoPagingAsync(
                           new SubscriptionListOptions { Status = "all", Limit = 100, Expand = ["data.customer"] }, cancellationToken: cancellationToken))
        {
            if (s.Status == "canceled" && (s.CanceledAt ?? s.Created) < recentlyCancelled.UtcDateTime) continue;
            var price = s.Items?.Data?.FirstOrDefault()?.Price;
            subscriptions.Add(new StripeSubscriptionRow(s.Id, s.CustomerId, s.Customer?.Name ?? s.Customer?.Email, s.Status, price?.LookupKey,
                (price?.UnitAmount ?? 0) / 100m, price?.Recurring?.Interval ?? "month", s.TrialEnd is { } t ? new DateTimeOffset(t, TimeSpan.Zero) : null));
        }

        decimal charged = 0, fees = 0, paidOut = 0;
        var currency = "aud";
        await foreach (var b in new BalanceTransactionService(client).ListAutoPagingAsync(
                           new BalanceTransactionListOptions { Limit = 100, Created = new DateRangeOptions { GreaterThanOrEqual = monthStart.UtcDateTime } },
                           cancellationToken: cancellationToken))
        {
            currency = b.Currency ?? currency;
            if (b.Type is "charge" or "payment") charged += b.Amount / 100m;
            fees += b.Fee / 100m;
        }

        await foreach (var p in new PayoutService(client).ListAutoPagingAsync(
                           new PayoutListOptions { Limit = 100, Created = new DateRangeOptions { GreaterThanOrEqual = monthStart.UtcDateTime } },
                           cancellationToken: cancellationToken))
            if (p.Status == "paid") paidOut += p.Amount / 100m;

        var live = SecretKey is { } key && (key.StartsWith("sk_live", StringComparison.Ordinal) || key.StartsWith("rk_live", StringComparison.Ordinal));
        return new StripeOverview(live, currency.ToUpperInvariant(), subscriptions, charged, fees, paidOut);
    }

    public async Task<StripeSubscription?> SubscriptionAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await new SubscriptionService(Client).GetAsync(subscriptionId, cancellationToken: cancellationToken);
            return Describe(subscription);
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex, "Stripe subscription {Id} couldn't be read.", subscriptionId);
            return null;
        }
    }

    private static StripeSubscription Describe(Subscription subscription) =>
        new(subscription.Id, subscription.Status, subscription.TrialEnd is { } end ? new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)) : null,
            subscription.Items?.Data?.FirstOrDefault()?.Price?.LookupKey);

    public async Task<string> ExtrasInvoiceAsync(string customerId, string month, string monthName, int extraThousands, int texts, CancellationToken cancellationToken)
    {
        var client = Client;
        var gst = await GstAsync(client, create: false, cancellationToken);
        var once = new RequestOptions { IdempotencyKey = $"extras-{customerId}-{month}" };
        var invoice = await new InvoiceService(client).CreateAsync(new InvoiceCreateOptions
        {
            Customer = customerId,
            CollectionMethod = "charge_automatically",
            AutoAdvance = true,
            PendingInvoiceItemsBehavior = "exclude",
            DefaultTaxRates = gst is null ? null : [gst.Id],
            Description = $"Extra emails and texts, {monthName}",
            Metadata = new Dictionary<string, string> { [Marker] = "extras", ["month"] = month },
        }, once, cancellationToken);

        var items = new InvoiceItemService(client);
        if (extraThousands > 0)
            await items.CreateAsync(new InvoiceItemCreateOptions
            {
                Customer = customerId, Invoice = invoice.Id, Quantity = extraThousands,
                Pricing = new InvoiceItemPricingOptions { Price = (await PriceAsync(client, ExtraEmailsKey, cancellationToken)).Id },
                Description = $"{monthName}: emails over your allowance, per 1,000",
            }, new RequestOptions { IdempotencyKey = $"extras-emails-{customerId}-{month}" }, cancellationToken);
        if (texts > 0)
            await items.CreateAsync(new InvoiceItemCreateOptions
            {
                Customer = customerId, Invoice = invoice.Id, Quantity = texts,
                Pricing = new InvoiceItemPricingOptions { Price = (await PriceAsync(client, TextKey, cancellationToken)).Id },
                Description = $"{monthName}: text messages",
            }, new RequestOptions { IdempotencyKey = $"extras-texts-{customerId}-{month}" }, cancellationToken);

        if (invoice.Status == "draft") await new InvoiceService(client).FinalizeInvoiceAsync(invoice.Id, cancellationToken: cancellationToken);
        return invoice.Id;
    }

    public async Task<IReadOnlyList<string>> SetUpAsync(string siteUrl, CancellationToken cancellationToken)
    {
        var client = Client;
        var done = new List<string>();
        var gst = await GstAsync(client, create: true, cancellationToken);
        done.Add($"GST: {gst!.Percentage}% added to invoices ({gst.Id}).");

        var products = new ProductService(client);
        var existing = (await products.ListAsync(new ProductListOptions { Limit = 100, Active = true }, cancellationToken: cancellationToken)).Data;
        async Task<Product> ProductAsync(string key, string name, string description)
        {
            if (existing.FirstOrDefault(p => p.Metadata?.GetValueOrDefault(Marker) == key) is { } found) return found;
            done.Add($"Product created: {name}.");
            return await products.CreateAsync(new ProductCreateOptions
            {
                Name = name, Description = description, Metadata = new Dictionary<string, string> { [Marker] = key },
                TaxCode = "txcd_10103001", // software as a service
            }, cancellationToken: cancellationToken);
        }

        var planPrices = new List<Stripe.BillingPortal.ConfigurationFeaturesSubscriptionUpdateProductOptions>();
        foreach (var plan in Plans.All)
        {
            var product = await ProductAsync($"plan_{plan.Size.ToString().ToLowerInvariant()}", $"Paddockside: {plan.Name}", $"Paddockside for businesses with {plan.Name.ToLowerInvariant()}.");
            var monthly = await EnsurePriceAsync(client, product.Id, PriceKey(plan.Size, BillingCycle.Monthly), plan.Monthly, "month", done, cancellationToken);
            var yearly = await EnsurePriceAsync(client, product.Id, PriceKey(plan.Size, BillingCycle.Yearly), plan.Yearly, "year", done, cancellationToken);
            planPrices.Add(new() { Product = product.Id, Prices = [monthly.Id, yearly.Id] });
        }

        var extras = await ProductAsync("extra_emails", "Extra emails", "Emails over the month's allowance, per 1,000.");
        await EnsurePriceAsync(client, extras.Id, ExtraEmailsKey, Plans.ExtraPerThousand, null, done, cancellationToken);
        var textProduct = await ProductAsync("texts", "Text messages", "Text messages sent, each.");
        await EnsurePriceAsync(client, textProduct.Id, TextKey, Plans.TextPrice, null, done, cancellationToken);

        // The billing page businesses manage their subscription on: card, invoices, plan and cycle, cancelling at the period's end.
        var portal = new Stripe.BillingPortal.ConfigurationService(client);
        var features = new Stripe.BillingPortal.ConfigurationFeaturesOptions
        {
            CustomerUpdate = new() { Enabled = true, AllowedUpdates = ["email", "address", "tax_id"] },
            InvoiceHistory = new() { Enabled = true },
            PaymentMethodUpdate = new() { Enabled = true },
            SubscriptionCancel = new() { Enabled = true, Mode = "at_period_end" },
            SubscriptionUpdate = new() { Enabled = true, DefaultAllowedUpdates = ["price"], Products = planPrices, ProrationBehavior = "create_prorations" },
        };
        var profile = new Stripe.BillingPortal.ConfigurationBusinessProfileOptions
        {
            Headline = "Paddockside: your plan, card and invoices", PrivacyPolicyUrl = $"{siteUrl}/privacy", TermsOfServiceUrl = $"{siteUrl}/terms",
        };
        var configurations = await portal.ListAsync(new Stripe.BillingPortal.ConfigurationListOptions { Active = true, Limit = 100 }, cancellationToken: cancellationToken);
        if (configurations.Data.FirstOrDefault(c => c.Metadata?.ContainsKey(Marker) == true) is { } current)
        {
            await portal.UpdateAsync(current.Id, new Stripe.BillingPortal.ConfigurationUpdateOptions { Features = features, BusinessProfile = profile }, cancellationToken: cancellationToken);
            done.Add("Billing page updated.");
        }
        else
        {
            await portal.CreateAsync(new Stripe.BillingPortal.ConfigurationCreateOptions
            {
                Features = features, BusinessProfile = profile, Metadata = new Dictionary<string, string> { [Marker] = "portal" },
            }, cancellationToken: cancellationToken);
            done.Add("Billing page created.");
        }

        return done;
    }

    /// <summary>A price by its lookup key; a new one (taking the key) when the amount has changed.</summary>
    private static async Task<Price> EnsurePriceAsync(StripeClient client, string productId, string key, decimal amount, string? interval, List<string> done,
        CancellationToken cancellationToken)
    {
        var cents = (long)Math.Round(amount * 100);
        var prices = new PriceService(client);
        var found = (await prices.ListAsync(new PriceListOptions { LookupKeys = [key], Active = true }, cancellationToken: cancellationToken)).Data.FirstOrDefault();
        if (found is not null && found.UnitAmount == cents && found.Currency == "aud" && found.Recurring?.Interval == interval) return found;

        var created = await prices.CreateAsync(new PriceCreateOptions
        {
            Product = productId, Currency = "aud", UnitAmount = cents, LookupKey = key, TransferLookupKey = true, TaxBehavior = "exclusive",
            Recurring = interval is null ? null : new PriceRecurringOptions { Interval = interval },
        }, cancellationToken: cancellationToken);
        done.Add($"Price {(found is null ? "created" : "changed")}: {key} at ${amount:0.00}{(interval is null ? "" : $" a {interval}")} +GST.");
        return created;
    }

    private static async Task<Price> PriceAsync(StripeClient client, string key, CancellationToken cancellationToken) =>
        (await new PriceService(client).ListAsync(new PriceListOptions { LookupKeys = [key], Active = true }, cancellationToken: cancellationToken)).Data.FirstOrDefault()
        ?? throw new InvalidOperationException($"Stripe has no price '{key}'. Run 'Set up Stripe' in the operator console first.");

    /// <summary>The 10% GST rate added on top of every price.</summary>
    private static async Task<TaxRate?> GstAsync(StripeClient client, bool create, CancellationToken cancellationToken)
    {
        var rates = new TaxRateService(client);
        var found = (await rates.ListAsync(new TaxRateListOptions { Active = true, Limit = 100 }, cancellationToken: cancellationToken)).Data
            .FirstOrDefault(r => r.Metadata?.GetValueOrDefault(Marker) == "gst");
        if (found is not null || !create) return found;
        return await rates.CreateAsync(new TaxRateCreateOptions
        {
            DisplayName = "GST", Percentage = 10m, Inclusive = false, Country = "AU", TaxType = "gst", Description = "Australian GST",
            Metadata = new Dictionary<string, string> { [Marker] = "gst" },
        }, cancellationToken: cancellationToken);
    }

    public StripeNotice? Read(string json, string signature)
    {
        Stripe.Event stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEvent(json, signature, configuration["Stripe:WebhookSecret"], throwOnApiVersionMismatch: false);
        }
        catch (StripeException ex)
        {
            logger.LogWarning("A Stripe webhook was refused: {Message}", ex.Message);
            return null;
        }

        return stripeEvent.Data.Object switch
        {
            Session s => new StripeNotice(stripeEvent.Id, stripeEvent.Type, CheckoutId: s.Id, CustomerId: s.CustomerId, SubscriptionId: s.SubscriptionId,
                Metadata: s.Metadata),
            Subscription sub => Describe(sub) is var d
                ? new StripeNotice(stripeEvent.Id, stripeEvent.Type, CustomerId: sub.CustomerId, SubscriptionId: sub.Id, Status: d.Status, TrialEnd: d.TrialEnd, PriceKey: d.PriceKey)
                : null,
            Invoice i => new StripeNotice(stripeEvent.Id, stripeEvent.Type, CustomerId: i.CustomerId, SubscriptionId: i.Parent?.SubscriptionDetails?.SubscriptionId, InvoiceId: i.Id, AmountDue: i.AmountDue / 100m),
            _ => new StripeNotice(stripeEvent.Id, stripeEvent.Type),
        };
    }
}
