using System.Net.Mail;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Paddockside.Api.Auth;
using Paddockside.Application.Messaging;
using Paddockside.Infrastructure.Email;

namespace Paddockside.Api.Site;

/// <summary>
/// The shopfront (David, 3 Dec 2026): the marketing site at www.paddockside.com.au, served by this same app whenever the
/// address starts with "www." (and at /www/ while developing). Its enquiry form posts to /api/enquiry, which files the
/// enquiry in the support inbox (since 8 Dec 2026) and makes it a sales lead that is texted to the operator (since 30 Dec 2026).
/// </summary>
public static class Shopfront
{
    public sealed record Enquiry(string? Name, string? Business, string? Email, string? Phone, string? Size, string? Message, string? Website);

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".css"] = "text/css; charset=utf-8", [".js"] = "text/javascript; charset=utf-8",
        [".svg"] = "image/svg+xml", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".webp"] = "image/webp", [".ico"] = "image/x-icon",
        [".mp4"] = "video/mp4",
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

            if (type == "video/mp4")
            {
                // iPhones only play a video whose server can send it in pieces.
                context.Response.Headers.CacheControl = "public, max-age=86400";
                await Results.File(file.PhysicalPath!, type, lastModified: file.LastModified, enableRangeProcessing: true).ExecuteAsync(context);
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

    /// <summary>
    /// Stores the enquiry in the support inbox (David, 8 Dec 2026), where the AI sorts it like any other message; no email is sent
    /// to support@ (it would only come back). It becomes a sales lead first, before the AI and whatever the AI decides: that is
    /// what texts the operator (30 Dec 2026).
    /// </summary>
    private static async Task<IResult> SendAsync(Enquiry enquiry, Support.SupportIntake intake, Support.SupportTriage triage, Sales.SalesDesk desk, TimeProvider clock,
        ILogger<Enquiry> logger, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(enquiry.Website)) return Results.NoContent(); // a form-filling robot; it's told all is well
        var name = Clean(enquiry.Name, 120);
        var email = Clean(enquiry.Email, 200);
        if (name is null) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Add your name, so we know who to reply to.");
        if (email is null || !MailAddress.TryCreate(email, out _)) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Add an email address we can reply to.");

        var business = Clean(enquiry.Business, 160);
        var (phone, size) = (Clean(enquiry.Phone, 40), Clean(enquiry.Size, 40));
        var details = string.Join("\n", new[]
        {
            business is null ? null : $"Business: {business}",
            phone is null ? null : $"Phone: {phone}",
            size is null ? null : $"Horses: {size}",
        }.Where(l => l is not null));
        var subject = $"Website enquiry: {name}{(business is null ? "" : $", {business}")}";
        var text = Clean(enquiry.Message, 3000) ?? "They didn't add a message.";

        var filed = await intake.ReceiveAsync(new Support.IncomingSupport(Infrastructure.Identity.SupportSource.Website, name, email, null, subject, text,
            null, null, null, [], clock.GetUtcNow(), Details: details.Length == 0 ? null : details), cancellationToken);
        await desk.EnquiredAsync(filed.Conversation, new Sales.EnquiryFacts(business, phone, size), Clean(enquiry.Message, 3000), cancellationToken);
        await triage.SortAsync(filed.Conversation.Id, null, cancellationToken);
        logger.LogInformation("Website enquiry from {Name} filed as support #{Number}.", name, filed.Conversation.Number);
        return Results.NoContent();
    }
}
