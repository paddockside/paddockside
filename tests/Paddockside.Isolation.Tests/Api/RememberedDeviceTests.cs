using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// After typing their authenticator code on a device, staff sign in there with their password alone for 12 months
/// (David, 1 Dec 2026). Never an operator. Forgotten by them, by an admin of their business, or by a password reset.
/// </summary>
[Collection(IsolationCollection.Name)]
public sealed partial class RememberedDeviceTests(IsolationDatabase db, ApiFactoryFixture api) : IClassFixture<ApiFactoryFixture>
{
    private ApiFactory Api => api.For(db);

    private sealed record Enrolment(string AuthenticatorUri);

    private sealed record NextStep(string Next);

    private sealed record Device(Guid Id, string Label, string Until, bool ThisOne);

    private sealed record Member(string Email, List<Device> Remembered);

    private sealed record MembersPage(List<Member> Members);

    private const string WindowsChrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36";

    [GeneratedRegex(@"/reset-password#(?<token>[A-Za-z0-9_-]{40,})")]
    private static partial Regex LinkPattern();

    /// <summary>A person who has set up their authenticator on a browser of its own (so that one is remembered); returns their key.</summary>
    private async Task<(string Email, string Password, string Key)> EnrolledAsync(MemberRole role)
    {
        var (email, password) = await Api.CreatePersonAsync(db.A.TenantId, role);
        using var browser = Api.Browser();
        await browser.PostApiAsync("/api/auth/password", new { email, password });
        var key = Totp.SecretFrom((await browser.GetFromJsonAsync<Enrolment>("/api/auth/enrolment"))!.AuthenticatorUri);
        (await browser.PostApiAsync("/api/auth/enrolment", new { code = Totp.Code(key) })).EnsureSuccessStatusCode();
        return (email, password, key);
    }

    private HttpClient Computer()
    {
        var browser = Api.Browser();
        browser.DefaultRequestHeaders.UserAgent.ParseAdd(WindowsChrome);
        return browser;
    }

    private static async Task<string> PasswordAsync(HttpClient browser, (string Email, string Password, string Key) who)
    {
        var response = await browser.PostApiAsync("/api/auth/password", new { email = who.Email, password = who.Password });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<NextStep>())!.Next;
    }

    private static async Task CodeAsync(HttpClient browser, (string Email, string Password, string Key) who, bool keep = false) =>
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostApiAsync("/api/auth/totp", new { code = Totp.Code(who.Key), keepSignedIn = keep })).StatusCode);

    [Fact]
    public async Task After_the_code_once_the_password_alone_signs_in_on_that_device_and_no_other()
    {
        var who = await EnrolledAsync(MemberRole.Coordinator);
        using var computer = Computer();
        Assert.Equal("totp", await PasswordAsync(computer, who));
        await CodeAsync(computer, who);
        await computer.PostApiAsync("/api/auth/sign-out", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, (await computer.GetAsync("/api/horses")).StatusCode);

        // Signed out, back next day: the password is enough, and it's a normal session.
        Assert.Equal("done", await PasswordAsync(computer, who));
        Assert.Equal(HttpStatusCode.OK, (await computer.GetAsync("/api/horses")).StatusCode);
        var device = Assert.Single((await computer.GetFromJsonAsync<List<Device>>("/api/account/devices"))!, d => d.ThisOne);
        Assert.Equal("Windows computer", device.Label);

        // A wrong password still gets nowhere; another browser still asks for the code.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Computer().PostApiAsync("/api/auth/password", new { email = who.Email, password = "not it at all" })).StatusCode);
        using var other = Computer();
        Assert.Equal("totp", await PasswordAsync(other, who));

        // Someone else on the same computer types their own code.
        var colleague = await EnrolledAsync(MemberRole.Viewer);
        await computer.PostApiAsync("/api/auth/sign-out", new { });
        Assert.Equal("totp", await PasswordAsync(computer, colleague));
        await CodeAsync(computer, colleague);
        await computer.PostApiAsync("/api/auth/sign-out", new { });
        Assert.Equal("done", await PasswordAsync(computer, who)); // both remembered now
        await computer.PostApiAsync("/api/auth/sign-out", new { });
        Assert.Equal("done", await PasswordAsync(computer, colleague));

        await using var context = db.ContextFor(db.A.TenantId);
        Assert.Contains(await context.AuditEntries.Where(a => a.Action == "auth.signed-in").Select(a => a.Summary).ToListAsync(), s => s.Contains("Windows computer, remembered"));
    }

    [Fact]
    public async Task Forgotten_by_them_or_their_admin_and_by_a_password_reset()
    {
        var who = await EnrolledAsync(MemberRole.Coordinator);
        using var computer = Computer();
        await PasswordAsync(computer, who);
        await CodeAsync(computer, who);

        // They forget it: still signed in, but the code is asked for next time.
        var device = Assert.Single((await computer.GetFromJsonAsync<List<Device>>("/api/account/devices"))!, d => d.ThisOne);
        using var stranger = await Api.SignedInAsync(db.A.TenantId, MemberRole.Manager);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostApiAsync($"/api/account/devices/{device.Id}/forget", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await computer.PostApiAsync($"/api/account/devices/{device.Id}/forget", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await computer.GetAsync("/api/horses")).StatusCode);
        Assert.DoesNotContain((await computer.GetFromJsonAsync<List<Device>>("/api/account/devices"))!, d => d.Id == device.Id);
        await computer.PostApiAsync("/api/auth/sign-out", new { });
        Assert.Equal("totp", await PasswordAsync(computer, who));
        await CodeAsync(computer, who);

        // Their admin forgets it; another business's admin and a manager can't.
        using var admin = await Api.SignedInAsync(db.A.TenantId, MemberRole.TenantAdmin);
        using var elsewhere = await Api.SignedInAsync(db.B.TenantId, MemberRole.TenantAdmin);
        var listed = (await admin.GetFromJsonAsync<MembersPage>("/api/members"))!.Members.Single(m => m.Email == who.Email).Remembered;
        Assert.Equal(2, listed.Count); // this computer, and where they set up the authenticator
        var again = listed.First();
        Assert.Equal(HttpStatusCode.NotFound, (await elsewhere.PostApiAsync($"/api/members/devices/{again.Id}/forget", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostApiAsync($"/api/members/devices/{again.Id}/forget", new { })).StatusCode);
        foreach (var d in listed) Assert.Equal(HttpStatusCode.NoContent, (await admin.PostApiAsync($"/api/members/devices/{d.Id}/forget", new { })).StatusCode);
        await computer.PostApiAsync("/api/auth/sign-out", new { });
        Assert.Equal("totp", await PasswordAsync(computer, who));
        await CodeAsync(computer, who);
        await using (var context = db.ContextFor(db.A.TenantId))
            Assert.Contains(await context.AuditEntries.Where(a => a.Action == "auth.device-forgotten").Select(a => a.Summary).ToListAsync(), s => s.Contains(who.Email));

        // A new password: the code again, everywhere.
        Assert.Equal(HttpStatusCode.Accepted, (await computer.PostApiAsync("/api/auth/forgot-password", new { email = who.Email })).StatusCode);
        var token = LinkPattern().Match(Api.Emails.Sent.Last(s => s.Email.ToAddress == who.Email && s.Email.Metadata.GetValueOrDefault("purpose") == "password-reset").Email.TextBody).Groups["token"].Value;
        const string newPassword = "paddock gate morning frost";
        Assert.Equal(HttpStatusCode.NoContent, (await computer.PostApiAsync("/api/auth/reset-password", new { token, password = newPassword })).StatusCode);
        await computer.PostApiAsync("/api/auth/sign-out", new { });
        Assert.Equal("totp", await PasswordAsync(computer, who with { Password = newPassword }));
    }

    [Fact]
    public async Task A_phone_kept_signed_in_stays_that_way_after_the_password_alone()
    {
        var who = await EnrolledAsync(MemberRole.Coordinator);
        using var phone = Api.Browser();
        phone.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (iPhone; CPU iPhone OS 19_0 like Mac OS X)");
        await PasswordAsync(phone, who);
        await CodeAsync(phone, who, keep: true);
        await phone.PostApiAsync("/api/auth/sign-out", new { });

        var response = await phone.PostApiAsync("/api/auth/password", new { email = who.Email, password = who.Password });
        Assert.Equal("done", (await response.Content.ReadFromJsonAsync<NextStep>())!.Next);
        var cookie = response.Headers.GetValues("Set-Cookie").Last(c => c.StartsWith("__Host-paddockside=", StringComparison.Ordinal));
        var expires = DateTimeOffset.Parse(Regex.Match(cookie, "expires=([^;]+)").Groups[1].Value);
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromDays(6.9), TimeSpan.FromDays(7.1));
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/api/horses")).StatusCode);
        Assert.Equal("iPhone", Assert.Single((await phone.GetFromJsonAsync<List<Device>>("/api/account/devices"))!, d => d.ThisOne).Label);
    }

    [Fact]
    public async Task An_operator_always_types_the_code()
    {
        var who = await EnrolledAsync(MemberRole.Manager);
        await using (var scope = Api.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<Person>>();
            var person = (await users.FindByEmailAsync(who.Email))!;
            person.IsOperator = true;
            await users.UpdateAsync(person);
        }

        using var computer = Computer();
        Assert.Equal("totp", await PasswordAsync(computer, who));
        await CodeAsync(computer, who);
        await computer.PostApiAsync("/api/auth/sign-out", new { });
        Assert.Equal("totp", await PasswordAsync(computer, who));
        await using var scope2 = Api.Services.CreateAsyncScope();
        var identity = scope2.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>();
        // Only where they set up the authenticator, before they were an operator; that one no longer skips the code either.
        Assert.Equal(1, await identity.RememberedDevices.CountAsync(d => identity.Users.Any(p => p.Id == d.PersonId && p.Email == who.Email)));
    }

    [Fact]
    public void Remembered_for_twelve_months_unless_forgotten()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(new RememberedDevice { CreatedAt = now.AddDays(-364) }.IsLive(now));
        Assert.False(new RememberedDevice { CreatedAt = now.AddDays(-366) }.IsLive(now));
        Assert.False(new RememberedDevice { CreatedAt = now, ForgottenAt = now }.IsLive(now));
        Assert.Equal("Mac", RememberedDevice.LabelFor("Mozilla/5.0 (Macintosh; Intel Mac OS X 15_0)"));
        Assert.Equal("Android phone", RememberedDevice.LabelFor("Mozilla/5.0 (Linux; Android 16) Mobile"));
    }
}
