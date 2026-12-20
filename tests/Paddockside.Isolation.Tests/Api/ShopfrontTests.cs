using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The shopfront (David, 3 Dec 2026): www.paddockside.com.au is the marketing site, from this same app; the app's own address
/// is untouched; the enquiry form emails the enquiry to Site:EnquiryTo, and turns robots and bad addresses away.
/// </summary>
[Collection(IsolationCollection.Name)]
public sealed class ShopfrontTests(IsolationDatabase db, ApiFactoryFixture api) : IClassFixture<ApiFactoryFixture>
{
    private ApiFactory Api => api.For(db);

    private static HttpClient Www(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://www.paddockside.test"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Paddockside-Request", "1");
        return client;
    }

    [Fact]
    public async Task The_www_address_is_the_shopfront_and_the_app_is_untouched()
    {
        using var www = Www(Api);
        var page = await www.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Every owner in the loop", html);
        Assert.Contains("$59", html);
        Assert.Equal("text/css", (await www.GetAsync("/site.css")).Content.Headers.ContentType!.MediaType);
        // Search engines: robots.txt points to the sitemap, which lists the www home page.
        var robots = await www.GetAsync("/robots.txt");
        Assert.Equal((HttpStatusCode.OK, "text/plain"), (robots.StatusCode, robots.Content.Headers.ContentType!.MediaType));
        Assert.Contains("Sitemap: https://www.paddockside.com.au/sitemap.xml", await robots.Content.ReadAsStringAsync());
        var sitemap = await www.GetAsync("/sitemap.xml");
        Assert.Equal((HttpStatusCode.OK, "application/xml"), (sitemap.StatusCode, sitemap.Content.Headers.ContentType!.MediaType));
        Assert.Contains("<loc>https://www.paddockside.com.au/</loc>", await sitemap.Content.ReadAsStringAsync());

        // The legal pages, at /terms and so on on www, and under /legal/ on the app's own address.
        foreach (var page2 in new[] { "/terms", "/fair-use", "/privacy", "/owner-terms", "/start", "/welcome", "/start.js" })
            Assert.Equal(HttpStatusCode.OK, (await www.GetAsync(page2)).StatusCode);
        Assert.Contains("Terms of Service", await (await www.GetAsync("/terms")).Content.ReadAsStringAsync());
        using (var onApp = Api.Browser())
        {
            Assert.Contains("Privacy Policy", await (await onApp.GetAsync("/legal/privacy")).Content.ReadAsStringAsync());
            Assert.Equal("text/css", (await onApp.GetAsync("/legal/site.css")).Content.Headers.ContentType!.MediaType);
            Assert.DoesNotContain("Every owner in the loop", await (await onApp.GetAsync("/legal/index")).Content.ReadAsStringAsync());
        }

        var lost = await www.GetAsync("/no-such-page");
        Assert.Equal((HttpStatusCode.Redirect, "/"), (lost.StatusCode, lost.Headers.Location!.OriginalString));

        // The app's own address still serves the app, not the shopfront.
        using var app = Api.Browser();
        Assert.DoesNotContain("Every owner in the loop", await (await app.GetAsync("/")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_enquiry_lands_in_the_support_inbox_and_is_not_emailed()
    {
        using var www = Www(Api);
        var sent = Api.Emails.Sent.Count;
        Api.SupportWriter.Answer = (_, _) => null;

        Assert.Equal(HttpStatusCode.BadRequest, (await www.PostAsJsonAsync("/api/enquiry", new { name = "Sam Example", email = "not an address" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await www.PostAsJsonAsync("/api/enquiry", new { name = " ", email = "sam@example.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await www.PostAsJsonAsync("/api/enquiry", new { name = "Robot", email = "r@example.test", website = "spam.example" })).StatusCode);

        var business = $"Example Bloodstock {Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.NoContent, (await www.PostAsJsonAsync("/api/enquiry",
            new { name = "Sam Example", business, email = "sam@example.test", phone = "0400 000 000", size = "10 to 30", message = "Can we see it with our horses?" })).StatusCode);

        Assert.Equal(sent, Api.Emails.Sent.Count); // support inbox (8 Dec 2026): stored, not emailed
        await using var scope = Api.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<Paddockside.Infrastructure.Identity.PaddocksideIdentityDbContext>();
        var c = await identity.SupportConversations.Include(x => x.Messages).SingleAsync(x => x.Subject == $"Website enquiry: Sam Example, {business}");
        Assert.Equal(Paddockside.Infrastructure.Identity.SupportSource.Website, c.Source);
        Assert.Equal("sam@example.test", c.FromEmail);
        Assert.Contains("Horses: 10 to 30", c.Details);
        Assert.Contains("0400 000 000", c.Details);
        Assert.Contains("Can we see it with our horses?", c.Messages.Single().Text);
        Assert.False(await identity.SupportConversations.AnyAsync(x => x.FromName == "Robot" && x.FromEmail == "r@example.test"));
    }
}
