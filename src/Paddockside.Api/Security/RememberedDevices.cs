using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Formatting;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Security;

/// <summary>
/// Devices that skip the authenticator code for 12 months (<see cref="RememberedDevice"/>, David, 1 Dec 2026). The browser
/// keeps one random token per person who has signed in on it, in one cookie; the password step looks for a live one
/// belonging to the person whose password was right. Operators are never remembered: the console always gets the code.
/// </summary>
public static class RememberedDevices
{
    public const string CookieName = "__Host-paddockside-device";

    /// <summary>A shared office computer may remember a few people; the oldest drop off.</summary>
    private const int TokensKept = 8;

    public sealed record DeviceView(Guid Id, string Label, string Since, string LastUsed, string Until, bool ThisOne);

    /// <summary>Remembers this browser for the person, after they typed their code. Nothing for an operator, or if it already is.</summary>
    public static async Task RememberAsync(HttpContext http, PaddocksideIdentityDbContext identity, Person person, bool keepSignedIn, DateTimeOffset now)
    {
        if (person.IsOperator) return;
        if (await FindAsync(http, identity, person.Id, now) is { } already)
        {
            already.KeepSignedIn = keepSignedIn;
            await identity.SaveChangesAsync();
            return;
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        identity.RememberedDevices.Add(new RememberedDevice
        {
            PersonId = person.Id, TokenHash = Hash(token), Label = RememberedDevice.LabelFor(http.Request.Headers.UserAgent.ToString()),
            CreatedAt = now, LastUsedAt = now, KeepSignedIn = keepSignedIn,
        });
        await identity.SaveChangesAsync();

        var tokens = Tokens(http).Append(token).TakeLast(TokensKept);
        http.Response.Cookies.Append(CookieName, string.Join('.', tokens), new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true, Expires = now + RememberedDevice.Lifetime,
        });
    }

    /// <summary>This browser's live remembered device for the person, if any.</summary>
    public static async Task<RememberedDevice?> FindAsync(HttpContext http, PaddocksideIdentityDbContext identity, Guid personId, DateTimeOffset now)
    {
        var hashes = Tokens(http).Select(Hash).ToList();
        if (hashes.Count == 0) return null;
        var device = await identity.RememberedDevices.FirstOrDefaultAsync(d => hashes.Contains(d.TokenHash) && d.PersonId == personId);
        return device is not null && device.IsLive(now) ? device : null;
    }

    /// <summary>Every device this browser remembers, whoever it's for: to mark "this one" in a list.</summary>
    private static async Task<HashSet<Guid>> ThisBrowserAsync(HttpContext http, PaddocksideIdentityDbContext identity, CancellationToken cancellationToken)
    {
        var hashes = Tokens(http).Select(Hash).ToList();
        return hashes.Count == 0 ? [] : (await identity.RememberedDevices.AsNoTracking().Where(d => hashes.Contains(d.TokenHash)).Select(d => d.Id).ToListAsync(cancellationToken)).ToHashSet();
    }

    private static IEnumerable<string> Tokens(HttpContext http) =>
        http.Request.Cookies.TryGetValue(CookieName, out var value) && value is { Length: > 0 }
            ? value.Split('.', StringSplitOptions.RemoveEmptyEntries).Where(t => t.Length is > 20 and < 100).Distinct()
            : [];

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>These people's devices that still skip the code.</summary>
    public static async Task<ILookup<Guid, DeviceView>> ForAsync(IReadOnlyCollection<Guid> personIds, HashSet<Guid> thisBrowser, PaddocksideIdentityDbContext identity,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var oldest = now - RememberedDevice.Lifetime;
        var devices = await identity.RememberedDevices.AsNoTracking().Where(d => personIds.Contains(d.PersonId) && d.ForgottenAt == null && d.CreatedAt > oldest).ToListAsync(cancellationToken);
        return devices.OrderByDescending(d => d.LastUsedAt)
            .ToLookup(d => d.PersonId, d => new DeviceView(d.Id, d.Label, Words.Day(d.CreatedAt, now), Words.Recently(d.LastUsedAt, now), Words.Day(d.Until, now), thisBrowser.Contains(d.Id)));
    }

    public static void MapRememberedDevices(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/account/devices", Mine).RequireAuthorization(StaffPolicy.Name);
        app.MapPost("/api/account/devices/{id:guid}/forget", ForgetMine).RequireAuthorization(StaffPolicy.Name);
        app.MapPost("/api/members/devices/{id:guid}/forget", ForgetMembers).RequireAuthorization(StaffPolicy.Name);
    }

    /// <summary>The Staff page's lists: whose devices, with none marked as this browser's.</summary>
    public static Task<ILookup<Guid, DeviceView>> ForStaffAsync(IReadOnlyCollection<Guid> personIds, PaddocksideIdentityDbContext identity, DateTimeOffset now,
        CancellationToken cancellationToken) => ForAsync(personIds, [], identity, now, cancellationToken);

    private static Guid? Person(ClaimsPrincipal user) =>
        !user.HasClaim(c => c.Type == SessionClaims.SupportSession) && Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    private static async Task<IResult> Mine(HttpContext http, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (Person(user) is not { } person) return Results.Ok(Array.Empty<DeviceView>());
        return Results.Ok((await ForAsync([person], await ThisBrowserAsync(http, identity, cancellationToken), identity, clock.GetUtcNow(), cancellationToken))[person].ToList());
    }

    private static async Task<IResult> ForgetMine(Guid id, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (Person(user) is not { } person) return Results.NotFound();
        return await identity.RememberedDevices.SingleOrDefaultAsync(d => d.Id == id && d.PersonId == person, cancellationToken) is { } device
            ? await ForgetAsync(device, user, $"Forgot their {device.Label}: it asks for the authenticator code again", identity, audit, clock, cancellationToken)
            : Results.NotFound();
    }

    /// <summary>An admin forgets a device of someone on their own staff.</summary>
    private static async Task<IResult> ForgetMembers(Guid id, ClaimsPrincipal user, PaddocksideIdentityDbContext identity, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (user.FindFirstValue(SessionClaims.Role) != nameof(MemberRole.TenantAdmin))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only an admin can forget someone else's device.");
        var tenantId = Guid.Parse(user.FindFirstValue(SessionClaims.Tenant)!);
        var device = await identity.RememberedDevices.SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null || !await identity.Memberships.AnyAsync(m => m.PersonId == device.PersonId && m.TenantId == tenantId
            && (m.Role == MemberRole.Viewer || m.Role == MemberRole.Coordinator || m.Role == MemberRole.Manager || m.Role == MemberRole.TenantAdmin), cancellationToken))
            return Results.NotFound();
        var whose = (await identity.Users.AsNoTracking().SingleAsync(p => p.Id == device.PersonId, cancellationToken)).Email;
        return await ForgetAsync(device, user, $"Forgot {whose}'s {device.Label}: it asks for the authenticator code again", identity, audit, clock, cancellationToken);
    }

    private static async Task<IResult> ForgetAsync(RememberedDevice device, ClaimsPrincipal user, string what, PaddocksideIdentityDbContext identity, AuditLog audit, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        device.ForgottenAt ??= clock.GetUtcNow();
        await identity.SaveChangesAsync(cancellationToken);
        await audit.RecordAsync(Guid.Parse(user.FindFirstValue(SessionClaims.Tenant)!), "auth.device-forgotten", what, "Person", device.PersonId, cancellationToken: cancellationToken);
        return Results.NoContent();
    }
}
