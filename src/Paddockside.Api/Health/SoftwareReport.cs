using System.Text.Json;

namespace Paddockside.Api.Health;

/// <summary>A package with a known security hole, as the deploy found it.</summary>
public sealed record VulnerablePackage(string? Project, string Package, string? Version, string Severity, string? Advisory);

/// <summary>What the deploy wrote into the package (build-report.json): the build, when, the SDK, and any package with a known hole.</summary>
public sealed record BuildReport(int Build, string? Commit, DateTimeOffset? Made, string? Sdk, IReadOnlyList<VulnerablePackage> Vulnerable);

/// <summary>
/// The software Paddockside runs on (Health and status, part 3): the .NET version against Microsoft's support dates, and the
/// deploy's package check. Read once at start-up; a deploy restarts the app.
/// </summary>
public sealed class SoftwareReport(IWebHostEnvironment environment, ILogger<SoftwareReport> logger)
{
    /// <summary>When Microsoft stops fixing each .NET version (dotnet.microsoft.com/platform/support/policy).</summary>
    public static readonly IReadOnlyDictionary<int, DateOnly> SupportEnds = new Dictionary<int, DateOnly>
    {
        [8] = new(2026, 11, 10),
        [9] = new(2026, 11, 10),
        [10] = new(2028, 11, 14),
        [11] = new(2028, 11, 14),
    };

    private readonly Lazy<BuildReport?> _report = new(() => Load(environment, logger));

    public BuildReport? Report => _report.Value;

    public Version Runtime => Environment.Version;

    private static BuildReport? Load(IWebHostEnvironment environment, ILogger logger)
    {
        var path = Path.Combine(environment.ContentRootPath, "build-report.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var r = json.RootElement;
            string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var holes = new List<VulnerablePackage>();
            if (r.TryGetProperty("vulnerable", out var list))
            {
                var items = list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : list.ValueKind == JsonValueKind.Object ? [list] : [];
                holes.AddRange(items.Select(v => new VulnerablePackage(Text(v, "project"), Text(v, "package") ?? "?", Text(v, "version"), Text(v, "severity") ?? "Unknown", Text(v, "advisory"))));
            }

            return new BuildReport(r.TryGetProperty("build", out var b) && b.TryGetInt32(out var n) ? n : 0, Text(r, "commit"),
                DateTimeOffset.TryParse(Text(r, "made"), out var made) ? made : null, Text(r, "sdk"), holes);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogWarning(ex, "The build report couldn't be read.");
            return null;
        }
    }
}
