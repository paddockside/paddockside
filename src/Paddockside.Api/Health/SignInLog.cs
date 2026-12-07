using Paddockside.Api.Audit;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Health;

/// <summary>
/// Records every sign-in attempt (Health and status, 7 Dec 2026) in one Paddockside-wide log the operator console reads.
/// Never the password or code typed. Recording never stops a sign-in: if it fails, it is logged and the sign-in carries on.
/// </summary>
public sealed class SignInLog(PaddocksideIdentityDbContext identity, IHttpContextAccessor accessor, TimeProvider clock, ILogger<SignInLog> logger)
{
    public async Task RecordAsync(SignInMethod method, SignInOutcome outcome, Person? person = null, string? email = null, CancellationToken cancellationToken = default)
    {
        var http = accessor.HttpContext;
        var userAgent = http?.Request.Headers.UserAgent.ToString();
        var attempt = new SignInAttempt
        {
            At = clock.GetUtcNow(),
            PersonId = person?.Id,
            Email = Clip((person?.Email ?? email)?.Trim().ToLowerInvariant(), SignInAttempt.EmailLength),
            Kind = KindOf(person, method),
            Method = method,
            Outcome = outcome,
            IpAddress = AuditLog.IpAddress(http),
            UserAgent = Clip(userAgent, SignInAttempt.UserAgentLength),
        };

        identity.SignInAttempts.Add(attempt);
        try
        {
            await identity.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            identity.Entry(attempt).State = Microsoft.EntityFrameworkCore.EntityState.Detached;
            logger.LogWarning(ex, "A sign-in attempt ({Outcome}) couldn't be recorded.", outcome);
        }
    }

    private static SignInKind KindOf(Person? person, SignInMethod method) =>
        person is null ? SignInKind.Unknown
        : person.IsOperator ? SignInKind.Operator
        : method is SignInMethod.OwnerCode or SignInMethod.OwnerLink ? SignInKind.Owner
        : SignInKind.Staff;

    private static string? Clip(string? value, int max) => string.IsNullOrEmpty(value) ? null : value.Length <= max ? value : value[..max];
}
