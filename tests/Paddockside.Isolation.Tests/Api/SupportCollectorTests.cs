using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Paddockside.Api.Support;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// Reading the support@ mailbox (David, 8 Dec 2026: its own Titan mailbox, read by IMAP every 2 minutes). The app only reads:
/// it remembers where it got to, files and sorts what's new, and warns on the Health page when it can't get in for 30 minutes.
/// </summary>
[Collection(IsolationCollection.Name)]
public sealed class SupportCollectorTests(IsolationDatabase db, ApiFactoryFixture api) : IClassFixture<ApiFactoryFixture>
{
    private ApiFactory Api => api.For(db);

    private static string Unique() => Guid.NewGuid().ToString("N")[..10];

    private static IncomingSupport Mail(string subject) =>
        new(SupportSource.Email, "Sam", $"sam-{Unique()}@customer.test", null, subject, "Hello", $"<{Unique()}@mail.test>", null, null, ["photo.jpg"], DateTimeOffset.UtcNow);

    private async Task CollectAsync()
    {
        await using var scope = Api.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SupportCollector>().CollectAsync(CancellationToken.None);
    }

    private async Task<T> WithIdentityAsync<T>(Func<PaddocksideIdentityDbContext, Task<T>> read)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<PaddocksideIdentityDbContext>());
    }

    [Fact]
    public async Task Collecting_files_and_sorts_new_mail_and_remembers_where_it_got_to()
    {
        Api.SupportMailbox.Failure = null;
        Api.SupportWriter.Answer = (_, _) => null;
        await CollectAsync(); // catch up with anything earlier tests left queued
        var one = $"First {Unique()}";
        var two = $"Second {Unique()}";
        Api.SupportMailbox.Deliver(Mail(one));
        Api.SupportMailbox.Deliver(Mail(two));
        var asked = Api.SupportWriter.Asked.Count;

        await CollectAsync();
        await CollectAsync();

        var filed = await WithIdentityAsync(i => i.SupportConversations.Include(c => c.Messages).Where(c => c.Subject == one || c.Subject == two).ToListAsync());
        Assert.Equal(2, filed.Count);
        Assert.All(filed, c => Assert.Equal(SupportStatus.NeedsYou, c.Status));
        Assert.Equal("photo.jpg", filed[0].Messages.Single().AttachmentNames);
        Assert.Equal(asked + 2, Api.SupportWriter.Asked.Count); // sorted once each, not again on the second run
        Assert.Equal(Api.SupportMailbox.Messages[^1].Uid, Api.SupportMailbox.Asked[^1]!.LastUid);
    }

    [Fact]
    public async Task A_message_that_fails_to_file_is_skipped_and_reading_moves_past_it()
    {
        Api.SupportMailbox.Failure = null;
        Api.SupportWriter.Answer = (_, _) => null;
        await CollectAsync(); // catch up
        // A Message-ID longer than the stored column: the copy read again fails to file (the unique index), every time.
        var bad = Mail($"Long id {Unique()}") with { MessageId = $"<{Unique()}{new string('x', 320)}@mail.test>" };
        Api.SupportMailbox.Deliver(bad);
        await CollectAsync();
        Api.SupportMailbox.Deliver(bad);
        var after = $"After {Unique()}";
        Api.SupportMailbox.Deliver(Mail(after));

        await CollectAsync();
        await CollectAsync();

        Assert.Equal(Api.SupportMailbox.Messages[^1].Uid, Api.SupportMailbox.Asked[^1]!.LastUid);
        Assert.Equal(1, await WithIdentityAsync(i => i.SupportConversations.CountAsync(c => c.Subject == after)));
    }

    [Fact]
    public async Task A_mailbox_failing_for_30_minutes_raises_a_warning_that_clears()
    {
        Api.SupportMailbox.Failure = new MailKit.Security.AuthenticationException("Wrong password");

        await CollectAsync();
        Assert.Null(await StandingAsync()); // one failure isn't a warning yet

        await WithIdentityAsync(async i =>
        {
            (await i.PlatformSettings.SingleAsync(s => s.Key == SupportCollector.FailingSinceKey)).Set(DateTimeOffset.UtcNow.AddMinutes(-31).ToString("O"), "test", DateTimeOffset.UtcNow);
            return await i.SaveChangesAsync();
        });
        await CollectAsync();
        var warning = await StandingAsync();
        Assert.NotNull(warning);
        Assert.Contains("Wrong password", warning!.Detail);

        Api.SupportMailbox.Failure = null;
        await CollectAsync();
        Assert.Null(await StandingAsync());
    }

    private Task<PlatformAlert?> StandingAsync() =>
        WithIdentityAsync(i => i.PlatformAlerts.AsNoTracking().FirstOrDefaultAsync(a => a.Kind == SupportCollector.MailboxAlertKind && a.ClearedAt == null));

    [Fact]
    public async Task Spam_older_than_90_days_is_deleted()
    {
        var old = new SupportConversation(SupportSource.Email, $"Old spam {Unique()}", "Spammer", "x@spam.test", DateTimeOffset.UtcNow.AddDays(-100));
        old.MarkSpam(DateTimeOffset.UtcNow.AddDays(-91));
        var recent = new SupportConversation(SupportSource.Email, $"New spam {Unique()}", "Spammer", "x@spam.test", DateTimeOffset.UtcNow);
        recent.MarkSpam(DateTimeOffset.UtcNow.AddDays(-5));
        await WithIdentityAsync(async i => { i.SupportConversations.AddRange(old, recent); return await i.SaveChangesAsync(); });
        Api.SupportMailbox.Failure = null;

        await CollectAsync();

        Assert.False(await WithIdentityAsync(i => i.SupportConversations.AnyAsync(c => c.Id == old.Id)));
        Assert.True(await WithIdentityAsync(i => i.SupportConversations.AnyAsync(c => c.Id == recent.Id)));
    }

    [Fact]
    public void An_html_only_email_is_stored_as_text()
    {
        var message = new MimeMessage { Body = new TextPart("html") { Text = "<html><head><style>p{color:red}</style></head><body><p>Hi</p><p>How much &amp; when?<br>Thanks</p></body></html>" } };

        Assert.Equal("Hi\n\nHow much & when?\nThanks", SupportText.From(message));
    }
}
