using System.Net.Mail;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Paddockside.Api.Auth;
using Paddockside.Application.Messaging;
using Paddockside.Infrastructure.Email;

namespace Paddockside.Api.Site;

/// <summary>
/// The shopfront (David, 3 Dec 2026): the marketing site at www.paddockside.com.au, served by this same app whenever the
/// address starts with "www." (and at /www/ while developing). Its enquiry form posts to /api/enquiry, which emails the
/// enquiry to the address in Site:EnquiryTo, with the enquirer as the reply-to.
/// </summary>
public static class Shopfront
{
    public sealed record Enquiry(string? Name, string? Business, string? Email, string? Phone, string? Size, string? Message, string? Website);

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".css"] = "text/css; charset=utf-8", [".js"] = "text/javascript; charset=utf-8",
        [".svg"] = "image/svg+xml", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".webp"] = "image/webp", [".ico"] = "image/x-icon",
        [".txt"] = "text/plain; charset=utf-8", [".xml"] = "application/xml; charset=utf-8", // robots.txt and sitemap.xml, for search engines
    };

    private static readonly HashSet<string> AppIcons = ["/favicon.png", "/favicon.ico", "/icon.svg", "/apple-touch-icon.png", "/icon-192.png", "/icon-512.png"];

    /// <summary>The legal pages (4 Dec 2026), also served on the app's own address under /legal/, so staff and owners can read
    /// them from the app (/legal/terms, /legal/privacy and so on).</summary>
    public static readonly HashSet<string> LegalPages = new(StringComparer.OrdinalIgnoreCase) { "terms", "fair-use", "privacy", "owner-terms" };

    /// <summary>Serves the shopfront for www requests; everything else (and www's /api) goes on to the app.</summary>
    public static IApplicationBuilder UseShopfront(this IApplicationBuilder app, IWebHostEnvironment environment)
    {
        var files = new PhysicalFileProvider(Path.Combine(environment.ContentRootPath, "site"));
        return app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? "/";
            var preview = environment.IsDevelopment() && (path == "/www" || path.StartsWith("/www/", StringComparison.Ordinal));
            var www = context.Request.Host.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
            if (!www && !preview && path.StartsWith("/legal/", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsGet(context.Request.Method))
            {
                var name = path[7..];
                var legal = name.Equals("site.css", StringComparison.OrdinalIgnoreCase) ? files.GetFileInfo("site.css")
                    : LegalPages.Contains(name) ? files.GetFileInfo(name.ToLowerInvariant() + ".html") : null;
                if (legal is null || !legal.Exists) { await next(); return; }
                context.Response.ContentType = Types[Path.GetExtension(legal.Name)];
                context.Response.Headers.CacheControl = "no-cache";
                await context.Response.SendFileAsync(legal);
                return;
            }

            if ((!www && !preview) || path.StartsWith("/api/", StringComparison.Ordinal) || !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                await next();
                return;
            }

            if (preview) path = path.Length <= 4 ? "/" : path[4..];
            if (AppIcons.Contains(path)) { await next(); return; } // the app's own icons (Paddockside's artwork, 4 Dec 2026)

            var file = files.GetFileInfo(path == "/" ? "index.html" : path.TrimStart('/'));
            if (!file.Exists && !Path.HasExtension(path)) file = files.GetFileInfo(path.Trim('/') + ".html"); // /terms is terms.html
            if (!file.Exists || file.IsDirectory || !Types.TryGetValue(Path.GetExtension(file.Name), out var type))
            {
                context.Response.Redirect(preview ? "/www/" : "/");
                return;
            }

            context.Response.ContentType = type;
            context.Response.Headers.CacheControl = "no-cache";
            await context.Response.SendFileAsync(file);
        });
    }

    public static void MapShopfront(this IEndpointRouteBuilder app) =>
        app.MapPost("/api/enquiry", SendAsync).AllowAnonymous().RequireRateLimiting(AuthEndpoints.RateLimitPolicy);

    private static string? Clean(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length > max ? s.Trim()[..max] : s.Trim();

    private static async Task<IResult> SendAsync(Enquiry enquiry, IEmailSender sender, OwnerEmailRenderer renderer, IOptions<EmailOptions> options, IConfiguration configuration,
        ILogger<Enquiry> logger, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(enquiry.Website)) return Results.NoContent(); // a form-filling robot; it's told all is well
        var name = Clean(enquiry.Name, 120);
        var email = Clean(enquiry.Email, 200);
        if (name is null) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Add your name, so we know who to reply to.");
        if (email is null || !MailAddress.TryCreate(email, out _)) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Add an email address we can reply to.");

        var to = configuration["Site:EnquiryTo"];
        if (string.IsNullOrWhiteSpace(to) || !sender.IsConfigured)
        {
            logger.LogError("A website enquiry from {Name} could not be sent: Site:EnquiryTo or email is not set up.", name);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Your enquiry didn't send. Try again later.");
        }

        var business = Clean(enquiry.Business, 160);
        var body = string.Join("\n\n", new[]
        {
            $"{name}{(business is null ? "" : $", {business}")} would like to hear about Paddockside.",
            $"Email: {email}" + (Clean(enquiry.Phone, 40) is { } phone ? $"\nPhone: {phone}" : "") + (Clean(enquiry.Size, 40) is { } size ? $"\nHorses: {size}" : ""),
            Clean(enquiry.Message, 3000) is { } message ? $"What they'd like help with:\n{message}" : "They didn't add a message.",
            "Reply to this email to answer them.",
        });
        var subject = $"Website enquiry: {name}{(business is null ? "" : $", {business}")}";
        var rendered = renderer.RenderNotice(subject, body, "You are receiving this because someone used the enquiry form on www.paddockside.com.au.");
        var result = await sender.SendAsync(new OutboundEmail(options.Value.FromAddress, Senders.Product, to.Trim(), "Paddockside", email, rendered.Subject, rendered.Html, rendered.Text,
            new Dictionary<string, string> { ["purpose"] = "website-enquiry" }, TrackOpens: false, ReplyToName: name), cancellationToken);
        if (!result.Accepted)
        {
            logger.LogError("A website enquiry from {Name} was not accepted for sending: {Error}", name, result.Error);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Your enquiry didn't send. Try again in a minute.");
        }

        logger.LogInformation("Website enquiry from {Name} sent on.", name);
        return Results.NoContent();
    }
}
