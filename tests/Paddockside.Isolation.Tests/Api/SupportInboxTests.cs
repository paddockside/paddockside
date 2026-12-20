using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Paddockside.Api.Support;
using Paddockside.Domain;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The support inbox (David, 8 Dec 2026): support@ mail, website enquiries, staff help requests and Paddockside's own warnings
/// land in one inbox in the operator console, threaded into conversations, sorted by the AI with drafts for the simple ones;
/// nothing goes to a customer until an operator presses Send.
/// </summary>
[Collection(IsolationCollection.Name)]
public sealed class SupportInboxTests(IsolationDatabase db, ApiFactoryFixture api) : IClassFixture<ApiFactoryFixture>
{
    private ApiFactory Api => api.For(db);

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static string Unique() => Guid.NewGuid().ToString("N")[..10];

    private static IncomingSupport Mail(string from, string subject, string text = "Hello there", string? messageId = null, string? inReplyTo = null,
        string? references = null, string? fromName = null) =>
        new(SupportSource.Email, fromName ?? "Sam Customer", from, null, subject, text, messageId ?? $"<{Unique()}@mail.test>", inReplyTo, references, [], Now);

    private async Task<SupportFiled> ReceiveAsync(IncomingSupport mail)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SupportIntake>().ReceiveAsync(mail, CancellationToken.None);
    }

    private async Task<SupportConversation> LoadAsync(Guid id)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>();
        return await identity.SupportConversations.AsNoTracking().Include(c => c.Messages).SingleAsync(c => c.Id == id);
    }

    private async Task ChangeAsync(Guid id, Action<SupportConversation> change)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        var identity = scope.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>();
        change(await identity.SupportConversations.SingleAsync(c => c.Id == id));
        await identity.SaveChangesAsync();
    }

    [Fact]
    public async Task New_mail_starts_a_conversation_numbered_from_1001()
    {
        var filed = await ReceiveAsync(Mail($"sam-{Unique()}@customer.test", "How much is it?"));

        Assert.True(filed.IsNew);
        Assert.True(filed.NeedsSorting);
        var c = await LoadAsync(filed.Conversation.Id);
        Assert.True(c.Number >= 1001);
        Assert.Equal("How much is it?", c.Subject);
        Assert.Single(c.Messages);
    }

    [Fact]
    public async Task The_same_message_id_is_filed_once()
    {
        var mail = Mail($"sam-{Unique()}@customer.test", "Twice");
        var first = await ReceiveAsync(mail);
        var second = await ReceiveAsync(mail);

        Assert.True(second.Duplicate);
        Assert.False(second.NeedsSorting);
        Assert.Equal(first.Conversation.Id, second.Conversation.Id);
        Assert.Single((await LoadAsync(first.Conversation.Id)).Messages);
    }

    [Fact]
    public async Task A_reply_with_the_tag_joins_and_reopens_a_closed_conversation()
    {
        var from = $"sam-{Unique()}@customer.test";
        var first = await ReceiveAsync(Mail(from, "Help"));
        await ChangeAsync(first.Conversation.Id, c => c.Close(Now));
        var number = (await LoadAsync(first.Conversation.Id)).Number;

        // From a different address, even: the number in the subject decides.
        var reply = await ReceiveAsync(Mail($"other-{Unique()}@customer.test", $"Re: Help {SupportIntake.Tag(number)}"));

        Assert.Equal(first.Conversation.Id, reply.Conversation.Id);
        Assert.False(reply.IsNew);
        Assert.True(reply.NeedsSorting);
        var c = await LoadAsync(first.Conversation.Id);
        Assert.Equal(2, c.Messages.Count);
        Assert.Equal(SupportStatus.NeedsYou, c.Status);
    }

    [Fact]
    public async Task A_reply_without_the_tag_joins_by_in_reply_to()
    {
        var first = Mail($"sam-{Unique()}@customer.test", "Sign-in trouble");
        var filed = await ReceiveAsync(first);

        var reply = await ReceiveAsync(Mail($"else-{Unique()}@customer.test", "Something else entirely", inReplyTo: first.MessageId));

        Assert.Equal(filed.Conversation.Id, reply.Conversation.Id);
    }

    [Fact]
    public async Task A_reply_without_the_tag_joins_by_sender_and_subject_but_not_a_different_subject()
    {
        var from = $"sam-{Unique()}@customer.test";
        var subject = $"Pricing {Unique()}";
        var filed = await ReceiveAsync(Mail(from, subject));

        var reply = await ReceiveAsync(Mail(from.ToUpperInvariant(), $"RE: Fwd: {subject}"));
        var other = await ReceiveAsync(Mail(from, "A new question"));

        Assert.Equal(filed.Conversation.Id, reply.Conversation.Id);
        Assert.NotEqual(filed.Conversation.Id, other.Conversation.Id);
    }

    [Fact]
    public async Task Mail_from_our_sending_domain_is_a_notice_and_not_sorted()
    {
        var filed = await ReceiveAsync(Mail("updates@mail.paddockside.com.au", $"Paddockside warning: a lockout {Unique()}", fromName: "Paddockside"));

        Assert.False(filed.NeedsSorting);
        var c = await LoadAsync(filed.Conversation.Id);
        Assert.Equal(SupportStatus.Notice, c.Status);
        Assert.Equal(SupportSource.Notice, c.Source);
    }

    [Fact]
    public async Task Staff_are_recognised_with_their_business()
    {
        var (email, _) = await Api.CreatePersonAsync(db.A.TenantId, MemberRole.Manager);
        string business;
        await using (var scope = Api.Services.CreateAsyncScope())
        {
            await using var tenantDb = scope.ServiceProvider.GetRequiredService<Paddockside.Infrastructure.Persistence.TenantScopedDb>().For(db.A.TenantId);
            business = (await tenantDb.Tenants.SingleAsync(t => t.Id == db.A.TenantId)).Name;
        }

        var filed = await ReceiveAsync(Mail(email, "Can't find the owners' portal"));

        var c = await LoadAsync(filed.Conversation.Id);
        Assert.Equal(db.A.TenantId, c.TenantId);
        Assert.Equal(business, c.TenantName);
        Assert.NotNull(c.PersonId);
    }
}
