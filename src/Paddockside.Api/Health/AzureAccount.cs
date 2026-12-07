using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;

namespace Paddockside.Api.Health;

/// <summary>This month's Azure spend, by service and by day (in the subscription's currency).</summary>
public sealed record AzureCost(string Currency, decimal MonthToDate, IReadOnlyList<(string Service, decimal Cost)> ByService,
    IReadOnlyList<(DateOnly Day, decimal Cost)> Daily);

/// <summary>The last 24 hours: the web server, the database, requests and exceptions, and the certificates.</summary>
public sealed record AzureHealth(double? CpuAverage, double? CpuBusiestHour, double? MemoryAverage, double? MemoryBusiestHour,
    double? DatabaseAverage, double? DatabaseBusiestHour, double? DatabaseSizeUsed, long Requests, long Failed, long Exceptions, long ExceptionsBusiestHour,
    double? AverageResponseMs, IReadOnlyList<(string Host, DateTimeOffset Expires)> Certificates);

/// <summary>Azure, read-only, with the web app's own identity (Cost Management Reader and Monitoring Reader, granted 7 Dec 2026).</summary>
public interface IAzureAccount
{
    bool IsConfigured { get; }

    Task<AzureCost> CostsAsync(DateOnly monthStart, DateOnly today, CancellationToken cancellationToken);

    Task<AzureHealth> HealthAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Azure's management API. The subscription and resource group come from the web app itself (WEBSITE_OWNER_NAME and
/// WEBSITE_RESOURCE_GROUP), or the settings Azure:SubscriptionId and Azure:ResourceGroup; anywhere else it isn't set up.
/// Costs use one query (Azure allows only a few an hour); measurements come from Azure Monitor.
/// </summary>
public sealed class AzureAccount(HttpClient http, IConfiguration configuration, IServiceProvider services) : IAzureAccount
{
    private const string Management = "https://management.azure.com";

    private string? Subscription =>
        configuration["Azure:SubscriptionId"] is { Length: > 0 } id ? id
        : Environment.GetEnvironmentVariable("WEBSITE_OWNER_NAME") is { } owner && owner.Contains('+') ? owner.Split('+')[0] : null;

    private string? Group => configuration["Azure:ResourceGroup"] is { Length: > 0 } g ? g : Environment.GetEnvironmentVariable("WEBSITE_RESOURCE_GROUP");

    public bool IsConfigured => Subscription is not null && Group is not null;

    private TokenCredential Credential => services.GetService<TokenCredential>() ?? Fallback.Value;

    private static readonly Lazy<TokenCredential> Fallback = new(() => new DefaultAzureCredential());

    private string? _resources; // the group's resource list, read once

    public async Task<AzureCost> CostsAsync(DateOnly monthStart, DateOnly today, CancellationToken cancellationToken)
    {
        var from = monthStart < today.AddDays(-29) ? monthStart : today.AddDays(-29);
        var body = new
        {
            type = "ActualCost",
            timeframe = "Custom",
            timePeriod = new { from = $"{Day(from)}T00:00:00Z", to = $"{Day(today)}T23:59:59Z" },
            dataset = new
            {
                granularity = "Daily",
                aggregation = new { totalCost = new { name = "Cost", function = "Sum" } },
                grouping = new[] { new { type = "Dimension", name = "ServiceName" } },
            },
        };
        using var json = await SendAsync(HttpMethod.Post, $"/subscriptions/{Subscription}/providers/Microsoft.CostManagement/query?api-version=2023-11-01", body, cancellationToken);
        var props = json.RootElement.GetProperty("properties");
        var columns = props.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        int Col(string name) => columns.FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        var (cost, date, service, currency) = (Col("Cost"), Col("UsageDate"), Col("ServiceName"), Col("Currency"));

        var rows = new List<(DateOnly Day, string Service, decimal Cost)>();
        var money = "AUD";
        foreach (var row in props.GetProperty("rows").EnumerateArray())
        {
            var cells = row.EnumerateArray().ToList();
            var day = DateOnly.ParseExact(cells[date].ValueKind == JsonValueKind.Number ? cells[date].GetInt64().ToString(CultureInfo.InvariantCulture) : cells[date].GetString()![..8],
                "yyyyMMdd", CultureInfo.InvariantCulture);
            rows.Add((day, service >= 0 ? cells[service].GetString() ?? "Other" : "Azure", cells[cost].GetDecimal()));
            if (currency >= 0 && cells[currency].GetString() is { Length: > 0 } c) money = c;
        }

        var month = rows.Where(r => r.Day >= monthStart).ToList();
        return new AzureCost(money, month.Sum(r => r.Cost),
            month.GroupBy(r => r.Service).Select(g => (g.Key, g.Sum(r => r.Cost))).Where(s => s.Item2 >= 0.005m).OrderByDescending(s => s.Item2).ToList(),
            rows.GroupBy(r => r.Day).Select(g => (g.Key, g.Sum(r => r.Cost))).OrderBy(d => d.Key).ToList());
    }

    public async Task<AzureHealth> HealthAsync(CancellationToken cancellationToken)
    {
        var plan = await ResourceAsync("Microsoft.Web/serverFarms", null, cancellationToken);
        var database = await ResourceAsync("Microsoft.Sql/servers/databases", n => !n.EndsWith("/master", StringComparison.OrdinalIgnoreCase), cancellationToken);
        var insights = await ResourceAsync("Microsoft.Insights/components", null, cancellationToken);

        var (cpu, cpuPeak, memory, memoryPeak) = (default(double?), default(double?), default(double?), default(double?));
        if (plan is not null)
        {
            var m = await MetricsAsync(plan, "CpuPercentage,MemoryPercentage", "Average", cancellationToken);
            (cpu, cpuPeak) = Spread(m, "CpuPercentage");
            (memory, memoryPeak) = Spread(m, "MemoryPercentage");
        }

        var (dtu, dtuPeak, size) = (default(double?), default(double?), default(double?));
        if (database is not null)
        {
            var m = await MetricsAsync(database, "dtu_consumption_percent,storage_percent", "Average,Maximum", cancellationToken);
            (dtu, dtuPeak) = Spread(m, "dtu_consumption_percent");
            size = m.GetValueOrDefault("storage_percent")?.Select(p => p.Maximum ?? p.Average).LastOrDefault(v => v is not null);
        }

        long requests = 0, failed = 0, exceptions = 0, exceptionsPeak = 0;
        double? response = null;
        if (insights is not null)
        {
            var m = await MetricsAsync(insights, "requests/count,requests/failed,exceptions/count,requests/duration", "Count,Average", cancellationToken);
            long Total(string name) => (long)(m.GetValueOrDefault(name)?.Sum(p => p.Count ?? 0) ?? 0);
            (requests, failed, exceptions) = (Total("requests/count"), Total("requests/failed"), Total("exceptions/count"));
            exceptionsPeak = (long)(m.GetValueOrDefault("exceptions/count")?.Max(p => p.Count ?? 0) ?? 0);
            var durations = m.GetValueOrDefault("requests/duration")?.Where(p => p.Average is not null && p.Count > 0).ToList();
            if (durations is { Count: > 0 }) response = durations.Sum(p => p.Average!.Value * p.Count!.Value) / durations.Sum(p => p.Count!.Value);
        }

        var certificates = new List<(string, DateTimeOffset)>();
        using (var list = await SendAsync(HttpMethod.Get, $"/subscriptions/{Subscription}/resourceGroups/{Group}/providers/Microsoft.Web/certificates?api-version=2022-09-01", null, cancellationToken))
            foreach (var c in list.RootElement.GetProperty("value").EnumerateArray())
            {
                var p = c.GetProperty("properties");
                if (p.TryGetProperty("expirationDate", out var e) && e.TryGetDateTimeOffset(out var expires))
                    certificates.Add((p.TryGetProperty("subjectName", out var s) ? s.GetString() ?? "" : c.GetProperty("name").GetString() ?? "", expires));
            }

        return new AzureHealth(cpu, cpuPeak, memory, memoryPeak, dtu, dtuPeak, size, requests, failed, exceptions, exceptionsPeak, response,
            certificates.OrderBy(c => c.Item2).ToList());
    }

    private sealed record Point(double? Average, double? Maximum, double? Count);

    /// <summary>The 24-hour average and the busiest hour's average.</summary>
    private static (double?, double?) Spread(Dictionary<string, List<Point>> metrics, string name)
    {
        var points = metrics.GetValueOrDefault(name)?.Where(p => p.Average is not null).Select(p => p.Average!.Value).ToList();
        return points is { Count: > 0 } ? (points.Average(), points.Max()) : (null, null);
    }

    private async Task<Dictionary<string, List<Point>>> MetricsAsync(string resourceId, string names, string aggregation, CancellationToken cancellationToken)
    {
        using var json = await SendAsync(HttpMethod.Get,
            $"{resourceId}/providers/Microsoft.Insights/metrics?api-version=2023-10-01&metricnames={Uri.EscapeDataString(names)}&timespan=PT24H&interval=PT1H&aggregation={aggregation}",
            null, cancellationToken);
        var result = new Dictionary<string, List<Point>>();
        foreach (var metric in json.RootElement.GetProperty("value").EnumerateArray())
        {
            var points = new List<Point>();
            foreach (var series in metric.GetProperty("timeseries").EnumerateArray())
                foreach (var d in series.GetProperty("data").EnumerateArray())
                    points.Add(new Point(Number(d, "average"), Number(d, "maximum"), Number(d, "count")));
            result[metric.GetProperty("name").GetProperty("value").GetString()!] = points;
        }

        return result;
    }

    /// <summary>The id of the group's first resource of <paramref name="type"/> (optionally matching its name).</summary>
    private async Task<string?> ResourceAsync(string type, Func<string, bool>? name, CancellationToken cancellationToken)
    {
        if (_resources is null)
        {
            using var json = await SendAsync(HttpMethod.Get, $"/subscriptions/{Subscription}/resourceGroups/{Group}/resources?api-version=2021-04-01", null, cancellationToken);
            _resources = json.RootElement.GetRawText();
        }

        using var doc = JsonDocument.Parse(_resources);
        return doc.RootElement.GetProperty("value").EnumerateArray()
            .Where(r => string.Equals(r.GetProperty("type").GetString(), type, StringComparison.OrdinalIgnoreCase))
            .Where(r => name is null || name(r.GetProperty("name").GetString() ?? ""))
            .Select(r => r.GetProperty("id").GetString())
            .FirstOrDefault();
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var token = await Credential.GetTokenAsync(new TokenRequestContext([$"{Management}/.default"]), cancellationToken);
        using var request = new HttpRequestMessage(method, Management + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var what = path.Contains("CostManagement") ? "costs" : path.Contains("metrics") ? "measurements" : "resources";
            throw new HttpRequestException((int)response.StatusCode switch
            {
                429 => $"Azure asked to wait before reading {what} again.",
                401 or 403 => $"The app isn't allowed to read Azure's {what} (check its access).",
                var code => $"Azure said {code} reading {what}.",
            });
        }

        return JsonDocument.Parse(text);
    }

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static double? Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
