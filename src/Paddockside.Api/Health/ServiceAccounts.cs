using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Paddockside.Application.Messaging;
using Paddockside.Infrastructure.Email;

namespace Paddockside.Api.Health;

/// <summary>One of Postmark's message streams this month.</summary>
public sealed record PostmarkStream(string Id, int Sent, int Bounced, int SpamComplaints);

/// <summary>An address Postmark won't send to on a stream: HardBounce, SpamComplaint or ManualSuppression.</summary>
public sealed record PostmarkSuppression(string Email, string Reason, string Stream, DateTimeOffset? At);

/// <summary>What Postmark says now: this month's streams, sends per day (all streams), and who is suppressed.</summary>
public sealed record PostmarkReading(IReadOnlyList<PostmarkStream> Streams, IReadOnlyList<(DateOnly Day, int Sent)> Days,
    IReadOnlyList<PostmarkSuppression> Suppressed)
{
    public int Sent => Streams.Sum(s => s.Sent);
}

/// <summary>Postmark's account, read-only apart from reactivating a suppressed address (Health and status).</summary>
public interface IPostmarkAccount
{
    bool IsConfigured { get; }

    /// <summary>Streams' totals from <paramref name="monthStart"/>, sends per day from <paramref name="daysFrom"/>, and the suppressions.</summary>
    Task<PostmarkReading> ReadAsync(DateOnly monthStart, DateOnly daysFrom, DateOnly today, CancellationToken cancellationToken);

    /// <summary>Lets Postmark send to the address again; false with Postmark's reason when it won't (spam complaints).</summary>
    Task<(bool Done, string? Why)> ReactivateAsync(string stream, string email, CancellationToken cancellationToken);
}

/// <summary>A kind of Twilio usage this month.</summary>
public sealed record TwilioUse(string Category, string Label, decimal Count, decimal Price);

/// <summary>Twilio now: the balance and this month's usage.</summary>
public sealed record TwilioReading(decimal? Balance, string Currency, IReadOnlyList<TwilioUse> ThisMonth, decimal SpentThisMonth);

/// <summary>Twilio's account, read-only.</summary>
public interface ITwilioAccount
{
    bool IsConfigured { get; }

    bool HasNumber { get; }

    Task<TwilioReading> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>Postmark's API with the server token: stats per stream, sends per day, suppressions.</summary>
public sealed class PostmarkAccount(HttpClient http, IOptions<PostmarkOptions> options) : IPostmarkAccount
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.ServerToken);

    private IEnumerable<string> StreamIds =>
        new[] { options.Value.MessageStream, options.Value.BroadcastStream }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).Distinct();

    public async Task<PostmarkReading> ReadAsync(DateOnly monthStart, DateOnly daysFrom, DateOnly today, CancellationToken cancellationToken)
    {
        var streams = new List<PostmarkStream>();
        var days = new Dictionary<DateOnly, int>();
        var suppressed = new List<PostmarkSuppression>();
        foreach (var id in StreamIds)
        {
            using var stats = await GetAsync($"stats/outbound?fromdate={Day(monthStart)}&todate={Day(today)}&messagestream={id}", cancellationToken);
            var s = stats.RootElement;
            streams.Add(new PostmarkStream(id, Int(s, "Sent"), Int(s, "Bounced"), Int(s, "SpamComplaints")));

            using var sends = await GetAsync($"stats/outbound/sends?fromdate={Day(daysFrom)}&todate={Day(today)}&messagestream={id}", cancellationToken);
            if (sends.RootElement.TryGetProperty("Days", out var list))
                foreach (var d in list.EnumerateArray())
                    if (DateOnly.TryParse(d.GetProperty("Date").GetString(), CultureInfo.InvariantCulture, out var day))
                        days[day] = days.GetValueOrDefault(day) + Int(d, "Sent");

            using var dump = await GetAsync($"message-streams/{id}/suppressions/dump", cancellationToken);
            if (dump.RootElement.TryGetProperty("Suppressions", out var people))
                foreach (var p in people.EnumerateArray())
                    suppressed.Add(new PostmarkSuppression(p.GetProperty("EmailAddress").GetString() ?? "", p.GetProperty("SuppressionReason").GetString() ?? "",
                        id, p.TryGetProperty("CreatedAt", out var at) && at.TryGetDateTimeOffset(out var when) ? when : null));
        }

        return new PostmarkReading(streams, days.OrderBy(d => d.Key).Select(d => (d.Key, d.Value)).ToList(), suppressed);
    }

    public async Task<(bool Done, string? Why)> ReactivateAsync(string stream, string email, CancellationToken cancellationToken)
    {
        if (!StreamIds.Contains(stream)) return (false, "That isn't one of Paddockside's streams.");
        using var request = Request(HttpMethod.Post, $"message-streams/{stream}/suppressions/delete");
        request.Content = JsonContent.Create(new { Suppressions = new[] { new { EmailAddress = email } } });
        using var response = await http.SendAsync(request, cancellationToken);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!response.IsSuccessStatusCode)
            return (false, json.RootElement.TryGetProperty("Message", out var m) ? m.GetString() : $"Postmark said {(int)response.StatusCode}.");
        var result = json.RootElement.GetProperty("Suppressions").EnumerateArray().FirstOrDefault();
        return result.ValueKind == JsonValueKind.Object && result.GetProperty("Status").GetString() == "Deleted"
            ? (true, null)
            : (false, result.ValueKind == JsonValueKind.Object && result.TryGetProperty("Message", out var why) ? why.GetString() : "Postmark wouldn't reactivate it.");
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, path);
        using var response = await http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Postmark said {(int)response.StatusCode} to {path.Split('?')[0]}.");
        return JsonDocument.Parse(body);
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Postmark-Server-Token", options.Value.ServerToken);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
}

/// <summary>Twilio's API with the account's keys: the balance and this month's usage records.</summary>
public sealed class TwilioAccount(HttpClient http, IOptions<TwilioOptions> options) : ITwilioAccount
{
    private static readonly (string Category, string Label)[] Kinds =
    [
        ("sms-outbound", "Texts sent"), ("sms-inbound", "Texts received"), ("phonenumbers", "Phone number"),
    ];

    public bool IsConfigured => !string.IsNullOrEmpty(options.Value.AccountSid) && !string.IsNullOrEmpty(options.Value.AuthToken);

    public bool HasNumber => !string.IsNullOrEmpty(options.Value.FromNumber);

    public async Task<TwilioReading> ReadAsync(CancellationToken cancellationToken)
    {
        var sid = options.Value.AccountSid;
        decimal? balance = null;
        var currency = "USD";
        try
        {
            using var b = await GetAsync($"2010-04-01/Accounts/{sid}/Balance.json", cancellationToken);
            balance = Money(b.RootElement, "balance");
            currency = b.RootElement.TryGetProperty("currency", out var c) && c.GetString() is { Length: > 0 } cur ? cur : currency;
        }
        catch (HttpRequestException)
        {
            // Some accounts (a sub-account, or a region) don't show a balance; the usage still says what it costs.
        }

        using var usage = await GetAsync($"2010-04-01/Accounts/{sid}/Usage/Records/ThisMonth.json?PageSize=1000", cancellationToken);
        var records = usage.RootElement.GetProperty("usage_records").EnumerateArray()
            .Select(r => (Category: r.GetProperty("category").GetString() ?? "", Count: Money(r, "count") ?? 0, Price: Money(r, "price") ?? 0,
                Unit: r.TryGetProperty("price_unit", out var u) ? u.GetString() : null))
            .ToList();
        var uses = Kinds.Select(k => records.FirstOrDefault(r => r.Category == k.Category) is { Category.Length: > 0 } r
                ? new TwilioUse(k.Category, k.Label, r.Count, r.Price)
                : new TwilioUse(k.Category, k.Label, 0, 0))
            .ToList();
        var total = records.FirstOrDefault(r => r.Category == "totalprice") is { Category.Length: > 0 } t ? t.Price : uses.Sum(u => u.Price);
        if (balance is null && records.FirstOrDefault(r => r.Unit is { Length: > 0 }).Unit is { } unit) currency = unit.ToUpperInvariant();
        return new TwilioReading(balance, currency, uses, total);
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken cancellationToken)
    {
        var o = options.Value;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{o.AccountSid}:{o.AuthToken}")));
        using var response = await http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Twilio said {(int)response.StatusCode} to {path.Split('?')[0].Split('/').Last()}.");
        return JsonDocument.Parse(body);
    }

    /// <summary>Twilio sends money and counts as strings ("12.3400") or numbers.</summary>
    private static decimal? Money(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) ? null
        : v.ValueKind == JsonValueKind.Number ? v.GetDecimal()
        : decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
}
