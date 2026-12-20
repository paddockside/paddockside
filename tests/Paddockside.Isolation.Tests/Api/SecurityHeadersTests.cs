namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Browser protections on every response (David, 21 Dec 2026): no other site may show our pages inside a frame
/// (clickjacking), browsers don't guess file types, and addresses aren't leaked to other sites.
/// </summary>
public sealed partial class OwnerSignInTests
{
    [Theory]
    [InlineData("/")]                 // the app's page
    [InlineData("/version.json")]     // a small endpoint of our own
    [InlineData("/api/auth/me")]      // the API, even when it refuses
    [InlineData("/no-such-page")]     // an address that doesn't exist
    public async Task Every_response_carries_the_browser_protections(string path)
    {
        using var anyone = Api.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var response = await anyone.GetAsync(path);

        string Header(string name) =>
            response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
                ? string.Join(",", values) : "";

        Assert.Equal("nosniff", Header("X-Content-Type-Options"));
        Assert.Equal("SAMEORIGIN", Header("X-Frame-Options"));
        Assert.Equal("strict-origin-when-cross-origin", Header("Referrer-Policy"));
        var policy = Header("Content-Security-Policy");
        Assert.Contains("frame-ancestors 'self'", policy);
        Assert.Contains("object-src 'none'", policy);
        Assert.Contains("base-uri 'self'", policy);
    }
}
