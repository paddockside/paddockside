using Azure.Monitor.OpenTelemetry.AspNetCore;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Paddockside.Api.Account;
using Paddockside.Api.Audit;
using Paddockside.Api.Auth;
using Paddockside.Api.Clients;
using Paddockside.Api.Development;
using Paddockside.Api.Events;
using Paddockside.Api.Horses;
using Paddockside.Api.Imports;
using Paddockside.Api.Inbound;
using Paddockside.Api.Mailouts;
using Paddockside.Api.Media;
using Paddockside.Api.Members;
using Paddockside.Api.Operators;
using Paddockside.Api.Owners;
using Paddockside.Api.Security;
using Paddockside.Api.Tenancy;
using Paddockside.Api.Calendar;
using Paddockside.Api.Reports;
using Paddockside.Api.Social;
using Paddockside.Api.Today;
using Paddockside.Api.Webhooks;
using Paddockside.Application.Tenancy;
using Paddockside.Infrastructure;
using Paddockside.Infrastructure.Identity;

var builder = WebApplication.CreateBuilder(args);

// Secrets (Postmark token, webhook credentials) come from Key Vault when KeyVault:Uri is set: always in Azure,
// and locally with the https-azure profile. Secret "Postmark--ServerToken" becomes setting Postmark:ServerToken.
if (builder.Configuration["KeyVault:Uri"] is { Length: > 0 } vaultUri)
    builder.Configuration.AddAzureKeyVault(new Uri(vaultUri), new Azure.Identity.DefaultAzureCredential());

// Errors, slow requests and our own log lines go to Application Insights in Azure (its connection string comes from Key
// Vault as APPLICATIONINSIGHTS_CONNECTION_STRING). Locally and in tests there is none, so nothing is sent. The framework's
// own chatter (a line per database command, per request) is left to warnings, or it would bury ours and add cost.
if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
{
    builder.Services.AddOpenTelemetry().UseAzureMonitor();
    builder.Logging.AddFilter<OpenTelemetry.Logs.OpenTelemetryLoggerProvider>("Microsoft", LogLevel.Warning);
    builder.Logging.AddFilter<OpenTelemetry.Logs.OpenTelemetryLoggerProvider>("System", LogLevel.Warning);
}

builder.Services.AddOpenApi();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<ITenantContext, SessionTenantContext>();
// Which connection string to use: "Paddockside" (LocalDB locally; Key Vault in Azure) unless DatabaseConnection
// names another, e.g. the https-azure launch profile picks PaddocksideAzureDev.
var connectionName = builder.Configuration["DatabaseConnection"] ?? "Paddockside";
builder.Services.AddPaddocksideDatabase(
    builder.Configuration.GetConnectionString(connectionName)
    ?? throw new InvalidOperationException($"ConnectionStrings:{connectionName} is not configured."));
builder.Services.AddBreachedPasswordList();
builder.Services.AddEmail(builder.Configuration);
if (builder.Environment.IsDevelopment() && string.IsNullOrEmpty(builder.Configuration["Twilio:AccountSid"]))
    builder.Services.AddSingleton<Paddockside.Application.Messaging.ISmsSender, DevelopmentSmsLog>();
builder.Services.AddHostedService<EmailDispatchService>();
builder.Services.AddInbound(builder.Configuration, builder.Environment.ContentRootPath);
builder.Services.AddHostedService<InboundProcessingService>();
builder.Services.AddHostedService<HorseInboxBackfill>();
builder.Services.AddHostedService<Paddockside.Api.Events.EventArchiver>();
builder.Services.Configure<Paddockside.Api.Digests.AnthropicOptions>(builder.Configuration.GetSection("Anthropic")); // Key Vault: Anthropic--ApiKey
builder.Services.Configure<Paddockside.Api.Support.SupportOptions>(builder.Configuration.GetSection("Support")); // Key Vault: Support--ImapPassword
builder.Services.AddSingleton<Paddockside.Api.Digests.IDigestWriter, Paddockside.Api.Digests.ClaudeDigestWriter>();
builder.Services.AddScoped<Paddockside.Api.Digests.DigestRunner>();
builder.Services.AddHostedService<Paddockside.Api.Digests.DigestService>();
builder.Services.AddScoped<Paddockside.Api.Audit.AuditLog>();
builder.Services.AddScoped<Paddockside.Api.Operators.OperatorMail>();
builder.Services.AddSingleton<Paddockside.Api.Operators.OpenBusinesses>();
builder.Services.AddScoped<Paddockside.Api.Operators.BusinessClosing>();
builder.Services.AddHostedService<Paddockside.Api.Operators.EraseService>();
builder.Services.AddScoped<Paddockside.Api.Support.SupportIntake>();
builder.Services.AddScoped<Paddockside.Api.Support.SupportTriage>();
builder.Services.AddScoped<Paddockside.Api.Support.SupportCollector>();
builder.Services.AddSingleton<Paddockside.Api.Support.ISupportMailbox, Paddockside.Api.Support.TitanMailbox>();
builder.Services.AddHostedService<Paddockside.Api.Support.SupportCollectorService>();
builder.Services.AddSingleton<Paddockside.Api.Support.ISupportWriter, Paddockside.Api.Support.ClaudeSupportWriter>();
builder.Services.AddSingleton<Paddockside.Api.Sales.SalesAlertSignal>();
builder.Services.AddScoped<Paddockside.Api.Sales.SalesDesk>();
builder.Services.AddScoped<Paddockside.Api.Sales.SalesAlerts>();
builder.Services.AddHostedService<Paddockside.Api.Sales.SalesAlertService>();
builder.Services.AddScoped<Paddockside.Api.Operators.OperatorAlerts>();
builder.Services.AddScoped<Paddockside.Api.Health.PlatformChecks>();
builder.Services.AddScoped<Paddockside.Api.Health.PlatformAlertWriter>();
builder.Services.AddScoped<Paddockside.Api.Health.ServiceCollector>();
builder.Services.AddSingleton<Paddockside.Api.Health.SoftwareReport>();
builder.Services.AddHttpClient<Paddockside.Api.Health.IAzureAccount, Paddockside.Api.Health.AzureAccount>(http => http.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<Paddockside.Api.Health.ServiceMeters>();
builder.Services.AddHostedService<Paddockside.Api.Health.ServiceCollectorService>();
// The Health page reads Postmark and Twilio itself (stats, suppressions, balance, usage), read-only apart from reactivating an address.
builder.Services.AddHttpClient<Paddockside.Api.Health.IPostmarkAccount, Paddockside.Api.Health.PostmarkAccount>(http =>
{
    http.BaseAddress = new Uri("https://api.postmarkapp.com/");
    http.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddHttpClient<Paddockside.Api.Health.ITwilioAccount, Paddockside.Api.Health.TwilioAccount>((provider, http) =>
{
    http.BaseAddress = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Paddockside.Application.Messaging.TwilioOptions>>().Value.ApiBaseAddress;
    http.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddScoped<Paddockside.Api.Health.SignInLog>();
builder.Services.AddSingleton<Paddockside.Api.Health.Presence>();
builder.Services.AddHostedService<Paddockside.Api.Operators.OperatorAlertService>();
builder.Services.AddSingleton<Paddockside.Api.Billing.IStripeGateway, Paddockside.Api.Billing.StripeGateway>();
builder.Services.AddScoped<Paddockside.Api.Billing.StripeNotices>();
builder.Services.AddScoped<Paddockside.Api.Billing.OperatorNotices>();
builder.Services.AddScoped<Paddockside.Api.Billing.Upgrades>();
builder.Services.AddScoped<Paddockside.Api.Billing.SignUps>();
builder.Services.AddScoped<Paddockside.Api.Billing.TrialReminders>();
builder.Services.AddHostedService<Paddockside.Api.Billing.TrialReminderService>();
builder.Services.AddScoped<Paddockside.Api.Billing.ExtrasBilling>();
builder.Services.AddHostedService<Paddockside.Api.Billing.ExtrasBillingService>();

// Staff sign-in: password + mandatory TOTP (identity-access.md §4.2).
builder.Services
    .AddIdentityCore<Person>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 12;
        options.Password.RequireDigit = false;
        options.Password.RequireLowercase = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequiredUniqueChars = 1;
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    })
    .AddEntityFrameworkStores<PaddocksideIdentityDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders()
    .AddClaimsPrincipalFactory<StaffClaimsPrincipalFactory>()
    .AddPasswordValidator<BreachedPasswordValidator>();

builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
builder.Services.ConfigureApplicationCookie(StaffSessionCookie.Configure);
builder.Services.Configure<CookieAuthenticationOptions>(IdentityConstants.TwoFactorUserIdScheme, StaffSessionCookie.ConfigurePending);

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(StaffPolicy.Name, StaffPolicy.Build)
    .AddPolicy(ClientPolicy.Name, ClientPolicy.Build)
    .AddPolicy(OperatorPolicy.Name, OperatorPolicy.Build);
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
    SessionRefresh.Configure(options, TimeSpan.FromSeconds(builder.Configuration.GetValue("Sessions:CheckSeconds", 60))));
builder.Services.AddScoped<ISecurityStampValidator, SessionStampValidator>();

// Rate limiting on every sign-in step, per client IP (non-functional.md §2).
var authRequestsPerMinute = builder.Configuration.GetValue("RateLimits:AuthPerMinute", 10);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(AuthEndpoints.RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = authRequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

// Browser protections on every response (21 Dec 2026). No other site may show our pages inside a frame (clickjacking;
// our own email previews are srcdoc frames on our own page, so 'self' is allowed), browsers mustn't guess file types,
// and full addresses aren't passed to other sites. The policy deliberately limits only framing, plugins and <base>:
// a full script/style policy would need testing against Blazor, Trix and Stripe first.
app.Use((context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.XFrameOptions = "SAMEORIGIN";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers.ContentSecurityPolicy = "frame-ancestors 'self'; object-src 'none'; base-uri 'self'";
    return next(context);
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseWebAssemblyDebugging();
    await DevelopmentSeeder.SeedAsync(app.Services, app.Configuration);
}
else
{
    app.UseHsts();
}

app.UseHttpsRedirection();

// The shopfront at www.paddockside.com.au (3 Dec 2026): its own pages, before the app's.
Paddockside.Api.Site.Shopfront.UseShopfront(app, app.Environment);

// The Blazor app is served from here, so the session cookie never has to cross origins.
app.UseBlazorFrameworkFiles();
// The page, its stylesheets and scripts keep their names between releases, so browsers must check for a newer copy
// every time (a cheap "not modified" when nothing changed). Without this they guess, and after a deploy owners kept
// yesterday's styles until a hard refresh. Blazor's _framework files carry their own versioning and are left alone.
var revalidate = new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        if (!context.Context.Request.Path.StartsWithSegments("/_framework"))
            context.Context.Response.Headers.CacheControl = "no-cache";
    },
};
app.UseStaticFiles(revalidate);

// Which build is being served, for open tabs to see there's a newer one. Before sign-in is looked at, so asking never wakes
// the database.
app.Map("/version.json", version => version.Run(context =>
{
    context.Response.Headers.CacheControl = "no-store";
    return context.Response.WriteAsJsonAsync(new { number = Paddockside.Web.BuildInfo.Number, commit = Paddockside.Web.BuildInfo.Commit });
}));

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<Paddockside.Api.Health.PresenceMiddleware>();
app.UseMiddleware<RequireApiRequestHeader>();
app.UseMiddleware<ClosedGuard>();
app.UseMiddleware<SupportSessionGuard>();
app.UseMiddleware<Paddockside.Api.Billing.ViewOnlyGuard>();

app.MapAuthEndpoints();
app.MapHorseEndpoints();
app.MapHorseAdminEndpoints();
app.MapOwnershipEndpoints();
app.MapClientEndpoints();
app.MapMailoutEndpoints();
app.MapMailoutConversations();
app.MapRelentaImportEndpoints();
app.MapEventEndpoints();
app.MapTicketEndpoints();
app.MapEventLifecycleEndpoints();
app.MapReplyToSenderEndpoints();
app.MapInboundEndpoints();
app.MapTodayEndpoints();
Paddockside.Api.Today.HomeEndpoints.MapHomeEndpoints(app);
Paddockside.Api.Search.SearchEndpoints.MapSearchEndpoints(app);
Paddockside.Api.Site.Shopfront.MapShopfront(app);
app.MapReportEndpoints();
app.MapContactEndpoints();
app.MapStatusEndpoints();
app.MapCalendarEndpoints();
app.MapSocialEndpoints();
app.MapMediaEndpoints();
app.MapMediaUploadEndpoints();
app.MapUpdateEndpoints();
app.MapStaffDevices();
app.MapRememberedDevices();
Paddockside.Api.Digests.DigestEndpoints.MapDigestEndpoints(app);
app.MapFactEndpoints();
app.MapClientAuthEndpoints();
app.MapOwnerEndpoints();
app.MapOwnerSocialEndpoints();
app.MapAnswerByEmailEndpoints();
app.MapAccountEndpoints();
app.MapOwnerSettingsEndpoints();
app.MapEmailPictures();
app.MapMemberEndpoints();
app.MapOperatorEndpoints();
app.MapOperatorBillingEndpoints();
app.MapClosingEndpoints();
Paddockside.Api.Billing.UsageEndpoints.MapUsageEndpoints(app);
Paddockside.Api.Operators.OperatorAlertEndpoints.MapOperatorAlertEndpoints(app);
Paddockside.Api.Health.HealthEndpoints.MapHealthEndpoints(app);
Paddockside.Api.Support.SupportEndpoints.MapSupportEndpoints(app);
Paddockside.Api.Sales.SalesEndpoints.MapSalesEndpoints(app);
Paddockside.Api.Legal.LegalEndpoints.MapLegalEndpoints(app);
Paddockside.Api.Billing.BillingEndpoints.MapBillingEndpoints(app);
app.MapOperatorEmailEndpoints();
app.MapOperatorSenderEndpoints();
app.MapSupportSessionEndpoints();
app.MapAuditEndpoints();
app.MapPostmarkWebhooks();
app.MapTwilioWebhooks();
app.MapFallback("/api/{**rest}", () => Results.NotFound());
app.MapFallbackToFile("index.html", revalidate);

app.Run();

/// <summary>Visible to the integration tests.</summary>
public partial class Program;
