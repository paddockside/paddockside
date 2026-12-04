using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Legal;
using Paddockside.Api.Operators;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Accepting the terms (David, 4 Dec 2026): nobody is asked until Legal:Ask is on; then staff accept once per version, the
/// admin also for the business (which clears the operator warning), and owners accept the portal terms.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record LegalSeen(bool Needed, string Version, string VersionLabel, bool ForBusiness, string TenantName);

    /// <summary>Switches asking on for one test; the Api reads it on every request.</summary>
    private sealed class AskingTerms : IDisposable
    {
        private readonly IConfiguration _configuration;

        public AskingTerms(IServiceProvider services)
        {
            _configuration = services.GetRequiredService<IConfiguration>();
            _configuration["Legal:Ask"] = "true";
        }

        public void Dispose() => _configuration["Legal:Ask"] = "false";
    }

    [Fact]
    public async Task Staff_and_owners_accept_the_terms_once_and_an_admin_accepts_for_the_business()
    {
        var seed = await SeedAsync();
        using var admin = await Api.SignedInAsync(seed.TenantId, MemberRole.TenantAdmin);
        using var coordinator = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);

        // Off by default: nobody is asked while the terms are drafts.
        Assert.False((await admin.GetFromJsonAsync<LegalSeen>("/api/legal/staff"))!.Needed);

        using (new AskingTerms(Api.Services))
        {
            var asked = (await admin.GetFromJsonAsync<LegalSeen>("/api/legal/staff"))!;
            Assert.Equal((true, true, LegalEndpoints.Version), (asked.Needed, asked.ForBusiness, asked.Version));
            var team = (await coordinator.GetFromJsonAsync<LegalSeen>("/api/legal/staff"))!;
            Assert.Equal((true, false), (team.Needed, team.ForBusiness));

            // The operator is warned the business hasn't accepted.
            using (var scope = Api.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<OperatorAlerts>().CheckAsync(CancellationToken.None);
            await using (var context = db.ContextFor(seed.TenantId))
                Assert.Contains(await context.OperatorAlerts.ToListAsync(), a => a.Kind == OperatorAlertKind.TermsNotAccepted && a.NeedsAttention);

            // An old version, or an admin not accepting for the business, is turned away.
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostApiAsync("/api/legal/staff", new { version = "2020-01-01", forBusiness = true })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostApiAsync("/api/legal/staff", new { version = LegalEndpoints.Version, forBusiness = false })).StatusCode);

            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostApiAsync("/api/legal/staff", new { version = LegalEndpoints.Version, forBusiness = true })).StatusCode);
            Assert.False((await admin.GetFromJsonAsync<LegalSeen>("/api/legal/staff"))!.Needed);
            await using (var context = db.ContextFor(seed.TenantId))
            {
                var tenant = await context.Tenants.SingleAsync();
                Assert.Equal(LegalEndpoints.Version, tenant.TermsVersion);
                Assert.Contains(await context.AuditEntries.Select(a => a.Action).ToListAsync(), a => a == "legal.accepted-for-business");
            }

            // The rest of the team still accept for themselves.
            Assert.True((await coordinator.GetFromJsonAsync<LegalSeen>("/api/legal/staff"))!.Needed);
            Assert.Equal(HttpStatusCode.NoContent, (await coordinator.PostApiAsync("/api/legal/staff", new { version = LegalEndpoints.Version, forBusiness = false })).StatusCode);
            Assert.False((await coordinator.GetFromJsonAsync<LegalSeen>("/api/legal/staff"))!.Needed);

            // Accepted, the operator warning clears.
            using (var scope = Api.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<OperatorAlerts>().CheckAsync(CancellationToken.None);
            await using (var context = db.ContextFor(seed.TenantId))
                Assert.DoesNotContain(await context.OperatorAlerts.ToListAsync(), a => a.Kind == OperatorAlertKind.TermsNotAccepted && a.NeedsAttention);

            // Owners accept the portal terms, once.
            using var ann = await SignInAsync(seed.AnnEmail);
            Assert.True((await ann.GetFromJsonAsync<LegalSeen>("/api/legal/owner"))!.Needed);
            Assert.Equal(HttpStatusCode.NoContent, (await ann.PostApiAsync("/api/legal/owner", new { version = LegalEndpoints.Version })).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await ann.PostApiAsync("/api/legal/owner", new { version = LegalEndpoints.Version })).StatusCode);
            Assert.False((await ann.GetFromJsonAsync<LegalSeen>("/api/legal/owner"))!.Needed);

            // Owners and staff can't use each other's.
            Assert.Equal(HttpStatusCode.Forbidden, (await ann.GetAsync("/api/legal/staff")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/legal/owner")).StatusCode);

            using var scope2 = Api.Services.CreateScope();
            var records = await scope2.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>().LegalAcceptances
                .Where(a => a.TenantId == seed.TenantId).ToListAsync();
            Assert.Equal(["Owner", "Staff", "Staff"], records.Select(r => r.Document).Order());
        }
    }
}
