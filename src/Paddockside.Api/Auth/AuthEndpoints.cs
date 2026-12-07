using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Audit;
using Paddockside.Api.Health;
using Paddockside.Api.Security;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;
using Paddockside.Infrastructure.Persistence;
using QRCoder;

namespace Paddockside.Api.Auth;

/// <summary>
/// Staff sign-in, in steps (identity-access.md §4.2):
/// <list type="number">
/// <item><c>POST /api/auth/password</c> — email and password. Never signs in; on success it sets a short-lived
/// "second factor pending" cookie and says what comes next.</item>
/// <item>Either <c>POST /api/auth/totp</c> (or <c>/recovery-code</c>) for someone already enrolled, or
/// <c>GET</c> then <c>POST /api/auth/enrolment</c> for someone who is not: the second factor is mandatory, so
/// enrolment happens before the first session exists.</item>
/// </list>
/// A device where they have typed the code before skips it for 12 months (RememberedDevices): the password step signs
/// them in and says "done". Never for an operator.
/// Every failure says the same thing, so responses do not reveal which accounts exist.
/// </summary>
public static class AuthEndpoints
{
    public const string RateLimitPolicy = "sign-in";
    private const string Issuer = "Paddockside";
    private const int RecoveryCodeCount = 10;

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth").RequireRateLimiting(RateLimitPolicy);

        auth.MapPost("/password", SignInWithPassword);
        auth.MapPost("/totp", SignInWithAuthenticatorCode);
        auth.MapPost("/recovery-code", SignInWithRecoveryCode);
        auth.MapGet("/enrolment", StartEnrolment);
        auth.MapPost("/enrolment", CompleteEnrolment);
        auth.MapPost("/sign-out", (Delegate)SignOut);
        auth.MapPost("/forgot-password", ForgotPassword);
        auth.MapPost("/reset-password/check", CheckReset);
        auth.MapPost("/reset-password", ResetPassword);
        app.MapGet("/api/auth/me", Me).RequireAuthorization(StaffPolicy.Name);
        app.MapGet("/api/auth/tenants", StaffTenants).RequireAuthorization(StaffPolicy.Name);
        app.MapPost("/api/auth/switch", SwitchTenant).RequireAuthorization(StaffPolicy.Name);
    }

    public sealed record PasswordRequest(string Email, string Password);

    /// <param name="KeepSignedIn">They said this phone is their own: signed in for a week unused, not 12 hours.</param>
    public sealed record CodeRequest(string Code, bool KeepSignedIn = false);

    public sealed record ForgotRequest(string Email);

    public sealed record ResetRequest(string Token, string Password);

    public sealed record ResetCheck(string Token);

    /// <summary>What the client must do next: "totp" (enter a code) or "enrol" (set up an authenticator).</summary>
    public sealed record NextStep(string Next);

    public sealed record EnrolmentDetails(string SharedKey, string AuthenticatorUri, string QrCodePng);

    public sealed record RecoveryCodes(IReadOnlyList<string> Codes);

    /// <param name="SupportUntil">Set while an operator is inside the tenant on a support session: when it ends.</param>
    public sealed record SessionInfo(string Email, string TenantName, string Role, bool IsOperator, string? SupportUntil = null, string? SquareLogoUrl = null);

    private static IResult SignInFailed() =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "That did not match. Check your details and try again.");

    private static IResult LockedOut() =>
        Results.Problem(statusCode: StatusCodes.Status423Locked, title: "Too many attempts. Wait 15 minutes, then try again.");

    private static async Task<IResult> SignInWithPassword(
        PasswordRequest request,
        HttpContext http,
        UserManager<Person> users,
        SignInManager<Person> signIn,
        PaddocksideIdentityDbContext identity,
        AuditLog audit,
        SignInLog log,
        TimeProvider clock)
    {
        var person = await users.FindByEmailAsync(request.Email.Trim());
        if (person is null)
        {
            await log.RecordAsync(SignInMethod.Password, SignInOutcome.UnknownEmail, email: request.Email);
            return SignInFailed();
        }

        var result = await signIn.CheckPasswordSignInAsync(person, request.Password, lockoutOnFailure: true);
        if (result.IsLockedOut)
        {
            await AuditStaffAsync(audit, identity, person, "auth.locked-out", "Locked out for 15 minutes after repeated wrong passwords");
            await log.RecordAsync(SignInMethod.Password, SignInOutcome.LockedOut, person);
            return LockedOut();
        }

        if (!result.Succeeded)
        {
            await AuditStaffAsync(audit, identity, person, "auth.sign-in-failed", "Sign-in refused: wrong password");
            await log.RecordAsync(SignInMethod.Password, SignInOutcome.WrongPassword, person);
            return SignInFailed();
        }

        // Password sign-in is for staff and operators; owners sign in without a password (§4.1).
        if (!person.IsOperator && await identity.ActiveStaffMembershipAsync(person.Id) is null)
        {
            await log.RecordAsync(SignInMethod.Password, SignInOutcome.NotStaff, person);
            return SignInFailed();
        }

        // Typed their code on this device within 12 months: the password is enough (David, 1 Dec 2026).
        var now = clock.GetUtcNow();
        if (!person.IsOperator && person.TwoFactorEnabled && await RememberedDevices.FindAsync(http, identity, person.Id, now) is { } remembered)
        {
            remembered.LastUsedAt = now;
            await identity.SaveChangesAsync();
            var principal = await signIn.CreateUserPrincipalAsync(person);
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("amr", "mfa"));
            if (remembered.KeepSignedIn)
            {
                ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(SessionClaims.KeptPhone, "true"));
                await http.SignInAsync(IdentityConstants.ApplicationScheme, principal, await StaffDevices.StartAsync(http, identity, person, now));
            }
            else
            {
                await http.SignInAsync(IdentityConstants.ApplicationScheme, principal, new AuthenticationProperties { IsPersistent = true });
            }

            await http.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
            await AuditStaffAsync(audit, identity, person, "auth.signed-in", $"Signed in with password on their {remembered.Label}, remembered from an earlier authenticator code");
            await log.RecordAsync(SignInMethod.Password, SignInOutcome.SignedIn, person);
            return Results.Ok(new NextStep("done"));
        }

        await http.SignInAsync(IdentityConstants.TwoFactorUserIdScheme, PendingSecondFactor(person));
        return Results.Ok(new NextStep(person.TwoFactorEnabled ? "totp" : "enrol"));
    }

    private static async Task<IResult> SignInWithAuthenticatorCode(CodeRequest request, HttpContext http, SignInManager<Person> signIn, PaddocksideIdentityDbContext identity, AuditLog audit,
        SignInLog log, TimeProvider clock)
    {
        var person = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (person is null || !person.TwoFactorEnabled) return SignInFailed();

        var result = await signIn.TwoFactorAuthenticatorSignInAsync(Normalise(request.Code), isPersistent: true, rememberClient: false);
        if (result.Succeeded)
        {
            // Staff only: an operator with no business would have nothing to do on one.
            var kept = request.KeepSignedIn && await identity.ActiveStaffMembershipAsync(person.Id) is not null;
            if (kept)
            {
                var principal = await signIn.CreateUserPrincipalAsync(person);
                ((ClaimsIdentity)principal.Identity!).AddClaims([new Claim("amr", "mfa"), new Claim(SessionClaims.KeptPhone, "true")]);
                await http.SignInAsync(IdentityConstants.ApplicationScheme, principal, await StaffDevices.StartAsync(http, identity, person, clock.GetUtcNow()));
            }

            await RememberedDevices.RememberAsync(http, identity, person, kept, clock.GetUtcNow());
            await AuditStaffAsync(audit, identity, person, "auth.signed-in", $"Signed in with password and authenticator{(kept ? ", and kept signed in on their phone" : "")}");
        }

        await log.RecordAsync(SignInMethod.Authenticator, Outcome(result), person);
        return result.Succeeded ? Results.NoContent() : result.IsLockedOut ? LockedOut() : SignInFailed();
    }

    private static async Task<IResult> SignInWithRecoveryCode(CodeRequest request, SignInManager<Person> signIn, PaddocksideIdentityDbContext identity, AuditLog audit, SignInLog log)
    {
        var person = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (person is null || !person.TwoFactorEnabled) return SignInFailed();

        var result = await signIn.TwoFactorRecoveryCodeSignInAsync(request.Code.Replace(" ", string.Empty));
        if (result.Succeeded) await AuditStaffAsync(audit, identity, person, "auth.signed-in", "Signed in with password and a recovery code");
        await log.RecordAsync(SignInMethod.RecoveryCode, Outcome(result), person);
        return result.Succeeded ? Results.NoContent() : result.IsLockedOut ? LockedOut() : SignInFailed();
    }

    private static SignInOutcome Outcome(Microsoft.AspNetCore.Identity.SignInResult result) =>
        result.Succeeded ? SignInOutcome.SignedIn : result.IsLockedOut ? SignInOutcome.LockedOut : SignInOutcome.WrongCode;

    /// <summary>Records a staff sign-in event in the tenant they act in; an operator with no tenant has no tenant log.</summary>
    private static async Task AuditStaffAsync(AuditLog audit, PaddocksideIdentityDbContext identity, Person person, string action, string summary)
    {
        if (await identity.ActiveStaffMembershipAsync(person.Id) is { } membership)
            await audit.RecordAsync(membership.TenantId, action, summary, "Person", person.Id, actor: (person.Id, person.Email ?? person.UserName ?? "Unknown"));
    }

    /// <summary>
    /// "Forgot your password?": the same answer whatever the address, so the page never says who has an account.
    /// </summary>
    private static async Task<IResult> ForgotPassword(ForgotRequest request, StaffPasswordReset reset, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.Email)) await reset.RequestAsync(request.Email, cancellationToken);
        return Results.Accepted();
    }

    private static async Task<IResult> CheckReset(ResetCheck request, StaffPasswordReset reset, CancellationToken cancellationToken) =>
        await reset.IsOpenAsync(request.Token, cancellationToken) ? Results.NoContent() : ResetLinkGone();

    private static async Task<IResult> ResetPassword(ResetRequest request, StaffPasswordReset reset, PaddocksideIdentityDbContext identity, AuditLog audit,
        CancellationToken cancellationToken)
    {
        var outcome = await reset.ResetAsync(request.Token, request.Password, cancellationToken);
        if (outcome.Person is null) return ResetLinkGone();
        if (!outcome.Succeeded) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: outcome.Problem);
        await AuditStaffAsync(audit, identity, outcome.Person, "auth.password-reset", "Chose a new password using an emailed reset link");
        return Results.NoContent();
    }

    private static IResult ResetLinkGone() => Results.Problem(statusCode: StatusCodes.Status410Gone,
        title: "This link has been used or has expired. Ask for a new one from the sign-in page.");

    /// <summary>
    /// Shows the authenticator key — only to someone who has just passed the password step and has never
    /// enrolled. An enrolled person's key is never shown again, so a stolen password cannot re-read it.
    /// </summary>
    private static async Task<IResult> StartEnrolment(UserManager<Person> users, SignInManager<Person> signIn)
    {
        var person = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (person is null) return Results.Unauthorized();
        if (person.TwoFactorEnabled) return Results.Conflict();

        var key = await users.GetAuthenticatorKeyAsync(person);
        if (string.IsNullOrEmpty(key))
        {
            await users.ResetAuthenticatorKeyAsync(person);
            key = await users.GetAuthenticatorKeyAsync(person) ?? throw new InvalidOperationException("No authenticator key was generated.");
        }

        var uri = $"otpauth://totp/{UrlEncoder.Default.Encode(Issuer)}:{UrlEncoder.Default.Encode(person.Email!)}"
                  + $"?secret={key}&issuer={UrlEncoder.Default.Encode(Issuer)}&digits=6";
        using var qr = new QRCodeGenerator().CreateQrCode(uri, QRCodeGenerator.ECCLevel.Q);
        var png = Convert.ToBase64String(new PngByteQRCode(qr).GetGraphic(8));

        return Results.Ok(new EnrolmentDetails(Grouped(key), uri, png));
    }

    private static async Task<IResult> CompleteEnrolment(
        CodeRequest request,
        HttpContext http,
        UserManager<Person> users,
        SignInManager<Person> signIn,
        PaddocksideIdentityDbContext identity,
        AuditLog audit,
        SignInLog log,
        TimeProvider clock)
    {
        var person = await signIn.GetTwoFactorAuthenticationUserAsync();
        if (person is null) return Results.Unauthorized();
        if (person.TwoFactorEnabled) return Results.Conflict();

        var valid = await users.VerifyTwoFactorTokenAsync(person, users.Options.Tokens.AuthenticatorTokenProvider, Normalise(request.Code));
        if (!valid)
        {
            await log.RecordAsync(SignInMethod.Enrolment, SignInOutcome.WrongCode, person);
            return SignInFailed();
        }

        await users.SetTwoFactorEnabledAsync(person, true);
        var codes = await users.GenerateNewTwoFactorRecoveryCodesAsync(person, RecoveryCodeCount) ?? [];

        await http.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
        await signIn.SignInWithClaimsAsync(person, isPersistent: true, [new Claim("amr", "mfa")]);
        await RememberedDevices.RememberAsync(http, identity, person, keepSignedIn: false, clock.GetUtcNow());
        await AuditStaffAsync(audit, identity, person, "auth.signed-in", "Set up their authenticator and signed in");
        await log.RecordAsync(SignInMethod.Enrolment, SignInOutcome.SignedIn, person);
        return Results.Ok(new RecoveryCodes(codes.ToList()));
    }

    private static async Task<IResult> SignOut(HttpContext http, AuditLog audit, PaddocksideIdentityDbContext identity, TimeProvider clock)
    {
        if (StaffDevices.Of((await http.AuthenticateAsync(IdentityConstants.ApplicationScheme)).Properties) is { } phone
            && await identity.StaffDevices.SingleOrDefaultAsync(d => d.Id == phone) is { } device)
        {
            device.RevokedAt ??= clock.GetUtcNow();
            await identity.SaveChangesAsync();
        }

        if (Guid.TryParse(http.User.FindFirstValue(SessionClaims.Tenant), out var tenantId))
            await audit.RecordAsync(tenantId, "auth.signed-out", "Signed out");
        await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        await http.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
        return Results.NoContent();
    }

    private static async Task<IResult> Me(ClaimsPrincipal user, PaddocksideDbContext db)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync();
        if (tenant is null) return Results.Forbid();

        var supportUntil = Guid.TryParse(user.FindFirstValue(SessionClaims.SupportSession), out var sessionId)
            ? await db.SupportSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.ExpiresAt).SingleOrDefaultAsync()
            : null;

        return Results.Ok(new SessionInfo(
            user.FindFirstValue(ClaimTypes.Email) ?? user.Identity!.Name!,
            tenant.Name,
            user.FindFirstValue(SessionClaims.Role)!,
            user.FindFirstValue(SessionClaims.Operator) == "true" && !user.HasClaim(SessionClaims.KeptPhone, "true"),
            supportUntil is { } until ? Formatting.Words.Time(until) : null,
            tenant.SquareLogoUrl));
    }

    public sealed record StaffTenantOption(Guid Id, string Name, string Role, bool Current);

    public sealed record SwitchRequest(Guid TenantId);

    /// <summary>The tenants this person is active staff in (identity-access.md §3): the switcher lists the others.</summary>
    private static async Task<IResult> StaffTenants(ClaimsPrincipal user, PaddocksideIdentityDbContext identity, TenantScopedDb tenants, CancellationToken cancellationToken)
    {
        if (user.HasClaim(c => c.Type == SessionClaims.SupportSession)) return Results.Ok(Array.Empty<StaffTenantOption>());
        var personId = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var current = user.FindFirstValue(SessionClaims.Tenant);
        var options = new List<StaffTenantOption>();
        foreach (var m in await ActiveStaffMembershipsAsync(identity, personId, cancellationToken))
        {
            await using var db = tenants.For(m.TenantId);
            if (await db.Tenants.AsNoTracking().SingleOrDefaultAsync(cancellationToken) is { } t)
                options.Add(new StaffTenantOption(t.Id, t.Name, MemberRoles.Label(m.Role), t.Id.ToString() == current));
        }

        return Results.Ok(options.OrderBy(o => o.Name).ToList());
    }

    /// <summary>Moves the session to another tenant the person is staff in. The session changes; the URL does not.</summary>
    private static async Task<IResult> SwitchTenant(SwitchRequest request, ClaimsPrincipal user, HttpContext http, PaddocksideIdentityDbContext identity,
        SignInManager<Person> signIn, AuditLog audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (user.HasClaim(c => c.Type == SessionClaims.SupportSession))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Leave the support session first.");
        var personId = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var membership = (await ActiveStaffMembershipsAsync(identity, personId, cancellationToken)).SingleOrDefault(m => m.TenantId == request.TenantId);
        if (membership is null) return Results.NotFound();

        var person = await identity.Users.SingleAsync(p => p.Id == personId, cancellationToken);
        var principal = await signIn.CreateUserPrincipalAsync(person);
        var claims = (ClaimsIdentity)principal.Identity!;
        StaffTenant.Apply(claims, membership);
        claims.AddClaim(new Claim("amr", "mfa"));
        if (user.HasClaim(SessionClaims.KeptPhone, "true")) claims.AddClaim(new Claim(SessionClaims.KeptPhone, "true"));
        var current = (await http.AuthenticateAsync(IdentityConstants.ApplicationScheme)).Properties;
        await http.SignInAsync(IdentityConstants.ApplicationScheme, principal, StaffDevices.Carry(current, clock.GetUtcNow()));
        await audit.RecordAsync(membership.TenantId, "auth.switched-in", "Switched into this organisation", "Person", personId,
            actor: (personId, person.Email ?? person.UserName ?? "Unknown"), cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    private static Task<List<Membership>> ActiveStaffMembershipsAsync(PaddocksideIdentityDbContext identity, Guid personId, CancellationToken cancellationToken) =>
        identity.Memberships.AsNoTracking()
            .Where(m => m.PersonId == personId && m.Status == MembershipStatus.Active
                && (m.Role == MemberRole.Viewer || m.Role == MemberRole.Coordinator || m.Role == MemberRole.Manager || m.Role == MemberRole.TenantAdmin))
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

    /// <summary>The same principal SignInManager uses for "password checked, second factor pending".</summary>
    internal static ClaimsPrincipal PendingSecondFactor(Person person) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, person.Id.ToString())], IdentityConstants.TwoFactorUserIdScheme));

    private static string Normalise(string code) => code.Replace(" ", string.Empty).Replace("-", string.Empty);

    private static string Grouped(string key) =>
        string.Join(' ', Enumerable.Range(0, (key.Length + 3) / 4).Select(i => key.Substring(i * 4, Math.Min(4, key.Length - i * 4)))).ToLowerInvariant();
}
