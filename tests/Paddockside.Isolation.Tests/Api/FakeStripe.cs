using System.Collections.Concurrent;
using System.Text.Json;
using Paddockside.Api.Billing;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>Stripe for the tests: records what was asked of it; webhooks signed "good" are read as a <see cref="StripeNotice"/> in JSON.</summary>
public sealed class FakeStripe : IStripeGateway
{
    public const string GoodSignature = "good";

    public ConcurrentQueue<CheckoutRequest> Checkouts { get; } = new();

    public ConcurrentQueue<(string Customer, string Month, int Thousands, int Texts)> Invoices { get; } = new();

    public ConcurrentDictionary<string, StripeSubscription> Subscriptions { get; } = new();

    public ConcurrentQueue<string> Cancelled { get; } = new();

    public Task CancelAsync(string subscriptionId, CancellationToken cancellationToken)
    {
        Cancelled.Enqueue(subscriptionId);
        return Task.CompletedTask;
    }

    public bool IsConfigured => true;

    public Task<string> CheckoutAsync(CheckoutRequest request, CancellationToken cancellationToken)
    {
        Checkouts.Enqueue(request);
        return Task.FromResult($"https://checkout.stripe.test/{Guid.NewGuid():N}");
    }

    public Task<string> PortalAsync(string customerId, string returnUrl, CancellationToken cancellationToken) =>
        Task.FromResult($"https://billing.stripe.test/{customerId}");

    public ConcurrentQueue<(string Customer, string DoneUrl, string BackUrl)> CardUpdates { get; } = new();

    public Task<string> UpdateCardAsync(string customerId, string doneUrl, string backUrl, CancellationToken cancellationToken)
    {
        CardUpdates.Enqueue((customerId, doneUrl, backUrl));
        return Task.FromResult($"https://card.stripe.test/{customerId}");
    }

    /// <summary>Customers whose bank says no.</summary>
    public ConcurrentDictionary<string, bool> Declined { get; } = new();

    public ConcurrentQueue<string> Retried { get; } = new();

    public Task PayOverdueAsync(string customerId, string subscriptionId, CancellationToken cancellationToken)
    {
        Retried.Enqueue(customerId);
        if (!Declined.ContainsKey(customerId)) Subscriptions[subscriptionId] = Subscriptions[subscriptionId] with { Status = "active" };
        return Task.CompletedTask;
    }

    public Task<StripeSubscription?> SubscriptionAsync(string subscriptionId, CancellationToken cancellationToken) =>
        Task.FromResult(Subscriptions.GetValueOrDefault(subscriptionId));

    public Task<string> ExtrasInvoiceAsync(string customerId, string month, string monthName, int extraThousands, int texts, CancellationToken cancellationToken)
    {
        Invoices.Enqueue((customerId, month, extraThousands, texts));
        return Task.FromResult($"in_{Guid.NewGuid():N}");
    }

    public Task<IReadOnlyList<string>> SetUpAsync(string siteUrl, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(["Set up."]);

    public StripeOverview Overview { get; set; } = new(false, "AUD", [], 0, 0, 0);

    public Task<StripeOverview> OverviewAsync(DateTimeOffset monthStart, CancellationToken cancellationToken) => Task.FromResult(Overview);

    public StripeNotice? Read(string json, string signature) =>
        signature == GoodSignature ? JsonSerializer.Deserialize<StripeNotice>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null;
}
