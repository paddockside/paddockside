using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// A second email address for the same person, as a backup (David, 21 Dec 2026): staff set it on the client page, and
/// everything sent goes to both working addresses in one email, tracked once. Shares the sign-in tests' seed.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed record EmailsOf(Guid Id, string? Email, string? SecondEmail, bool EmailBounced, bool SecondEmailBounced);

    [Fact]
    public async Task A_client_has_a_second_address_and_a_mailout_goes_to_both_in_one_email()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var (home, work) = ($"zoe-{Guid.NewGuid():N}@home.test", $"zoe-{Guid.NewGuid():N}@work.test");
        var created = await staff.PostApiAsync("/api/clients", new { name = "Zoe Backup", email = home, secondEmail = work, howWeKnowThem = "Asked about shares" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var zoe = (await created.Content.ReadFromJsonAsync<ClientCreated>())!.Id;
        Assert.Equal((home, work), Of(await staff.GetFromJsonAsync<EmailsOf>($"/api/clients/{zoe}")));

        // Swapped by staff: the backup becomes the main address and the old main one the backup.
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PutApiAsync($"/api/clients/{zoe}", new { name = "Zoe Backup", email = work, secondEmail = home })).StatusCode);
        Assert.Equal((work, home), Of(await staff.GetFromJsonAsync<EmailsOf>($"/api/clients/{zoe}")));

        // Someone else's address can't be her second one.
        var annEmail = (await staff.GetFromJsonAsync<EmailsOf>($"/api/clients/{seed.AnnId}"))!.Email;
        var taken = await staff.PutApiAsync($"/api/clients/{zoe}", new { name = "Zoe Backup", email = work, secondEmail = annEmail });
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);

        // A mailout: one email, to both, tracked once.
        var mailout = new { subject = $"Backup test {zoe:N}", body = "Both should get this.", listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(),
            clientIds = new[] { zoe }, horseId = (Guid?)null };
        var sent = await staff.PostApiAsync("/api/mailouts", mailout);
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);
        var mailoutId = (await sent.Content.ReadFromJsonAsync<MailoutCreated>())!.Id;
        await DispatchAsync();
        var email = Assert.Single(Api.Emails.Sent, e => e.Email.Subject == mailout.subject);
        Assert.Equal(work, email.Email.ToAddress);
        Assert.Equal([home], email.Email.AlsoTo);

        // The main address bounces: only that one is marked, the mailout still reached her, and the next one goes to the other.
        Assert.Equal(HttpStatusCode.OK, (await PostmarkEventAsync(new { RecordType = "Bounce", Type = "HardBounce", TypeCode = 1, Description = "Mailbox not found",
            MessageID = email.MessageId, Email = work, BouncedAt = "2026-12-21T08:00:00Z", Metadata = email.Email.Metadata })).StatusCode);
        var after = (await staff.GetFromJsonAsync<EmailsOf>($"/api/clients/{zoe}"))!;
        Assert.Equal((true, false), (after.EmailBounced, after.SecondEmailBounced));
        var page = (await staff.GetFromJsonAsync<MailoutPage>($"/api/mailouts/{mailoutId}"))!;
        var line = page.Recipients.Single(r => r.PartyId == zoe);
        Assert.NotEqual("Bounced", line.Status);
        Assert.Contains(work, line.Note);

        var preview = (await (await staff.PostApiAsync("/api/mailouts/preview", new { listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { zoe } }))
            .Content.ReadFromJsonAsync<MailoutPreview>())!;
        Assert.Equal((1, 1), (preview.Chosen, preview.Sending));

        // The backup bounces too: now the mailout bounced, and she can't be emailed.
        Assert.Equal(HttpStatusCode.OK, (await PostmarkEventAsync(new { RecordType = "Bounce", Type = "HardBounce", TypeCode = 1, Description = "Mailbox full forever",
            MessageID = email.MessageId, Email = home, BouncedAt = "2026-12-21T08:05:00Z", Metadata = email.Email.Metadata })).StatusCode);
        page = (await staff.GetFromJsonAsync<MailoutPage>($"/api/mailouts/{mailoutId}"))!;
        Assert.Equal("Bounced", page.Recipients.Single(r => r.PartyId == zoe).Status);
        preview = (await (await staff.PostApiAsync("/api/mailouts/preview", new { listIds = Array.Empty<Guid>(), statuses = Array.Empty<string>(), clientIds = new[] { zoe } }))
            .Content.ReadFromJsonAsync<MailoutPreview>())!;
        Assert.Equal((1, 0), (preview.Chosen, preview.Sending));
    }

    [Fact]
    public async Task An_owner_update_goes_to_both_addresses_and_skips_one_that_bounced()
    {
        var seed = await SeedAsync();
        using var staff = await Api.SignedInAsync(seed.TenantId, MemberRole.Coordinator);
        var backup = $"bob-{Guid.NewGuid():N}@backup.test";
        var bob = (await staff.GetFromJsonAsync<EmailsOf>($"/api/clients/{seed.BobId}"))!;
        Assert.Equal(HttpStatusCode.NoContent, (await staff.PutApiAsync($"/api/clients/{seed.BobId}", new { name = "Bob", email = bob.Email, secondEmail = backup })).StatusCode);
        var first = await PostUpdateAsync(staff, seed, $"First {Guid.NewGuid():N}");
        await DispatchAsync();
        var toBob = Assert.Single(Api.Emails.Sent, e => e.Email.TextBody.Contains(first) && e.Email.ToAddress == bob.Email);
        Assert.Equal([backup], toBob.Email.AlsoTo);
        await using (var context = db.ContextFor(seed.TenantId))
        {
            var delivery = await context.Deliveries.SingleAsync(d => d.Id == Guid.Parse(toBob.Email.Metadata["deliveryId"]));
            Assert.Equal($"{bob.Email}, {backup}", delivery.Address);
            (await context.Parties.SingleAsync(p => p.Id == seed.BobId)).MarkUndeliverable(bob.Email!, DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();
        }

        var second = await PostUpdateAsync(staff, seed, $"Second {Guid.NewGuid():N}");
        await DispatchAsync();
        var again = Assert.Single(Api.Emails.Sent, e => e.Email.TextBody.Contains(second) && (e.Email.ToAddress == backup || e.Email.ToAddress == bob.Email));
        Assert.Equal(backup, again.Email.ToAddress);
        Assert.Empty(again.Email.AlsoTo ?? []);
    }

    private static async Task<string> PostUpdateAsync(HttpClient staff, Seed seed, string body)
    {
        Assert.Equal(HttpStatusCode.Created, (await staff.PostApiAsync($"/api/events/{seed.EventId}/items",
            new { audience = "Owners", scope = "Owners", step = (string?)null, channel = "Email", namedParties = Array.Empty<Guid>(), body })).StatusCode);
        return body;
    }

    private static (string?, string?) Of(EmailsOf? e) => (e!.Email, e.SecondEmail);
}
