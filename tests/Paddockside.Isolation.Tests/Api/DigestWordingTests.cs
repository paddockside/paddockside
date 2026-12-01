using Microsoft.EntityFrameworkCore;
using Paddockside.Api.Digests;
using Paddockside.Domain;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>
/// The AI's words in the summary emails (David, 2 Dec 2026): each message summarised once and kept; the team's email gets an
/// opening paragraph; if the AI fails, the messages' own words stay. A stand-in writer, so no test calls Anthropic.
/// </summary>
public sealed partial class OwnerSignInTests
{
    private sealed class StandInWriter(bool works = true) : IDigestWriter
    {
        public List<IReadOnlyList<DigestText>> Asked { get; } = [];

        public bool IsConfigured => true;

        public Task<DigestWords?> WriteAsync(string business, IReadOnlyList<DigestText> messages, IReadOnlyList<string>? overview, CancellationToken cancellationToken)
        {
            Asked.Add(messages);
            return Task.FromResult(works
                ? new DigestWords(messages.ToDictionary(m => m.Key, m => $"Summary of {m.From}'s message."), overview is null ? null : $"{overview.Count} things today.")
                : null);
        }
    }

    [Fact]
    public async Task Each_message_is_summarised_once_and_kept_and_a_failure_leaves_its_own_words()
    {
        var seed = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        Guid annsId;
        await using (var context = db.ContextFor(seed.TenantId))
        {
            foreach (var m in await context.StreamItems.Where(i => i.Direction == StreamItemDirection.Inbound && i.Kind == StreamItemKind.Message).ToListAsync())
                m.NoReplyNeeded(now);
            var horse = await context.Horses.SingleAsync(h => h.Id == seed.HorseId);
            var e = await context.Events.SingleAsync(x => x.Id == seed.EventId);
            var ann = StreamItem.FromOwner(horse, e, await context.Parties.SingleAsync(p => p.Id == seed.AnnId), "Hi! Could you tell me what time she's racing on Saturday? Thanks", DateTimeOffset.UtcNow);
            context.StreamItems.Add(ann);
            await context.SaveChangesAsync();
            annsId = ann.Id;
        }

        await using var db2 = db.ContextFor(seed.TenantId);
        var tenant = await db2.Tenants.AsNoTracking().SingleAsync();
        var found = await DigestBuilder.FindAsync(db2, now.AddHours(-1), DateTimeOffset.UtcNow.AddSeconds(1), new Dictionary<string, Guid>(), CancellationToken.None);
        var item = Assert.Single(found.Items, i => i.Key == $"stream:{annsId}");
        Assert.Contains("what time she's racing", item.Text);

        // A failing AI: nothing kept, the email keeps her own words.
        var failing = new StandInWriter(works: false);
        var (plain, noIntro, ai) = await DigestWording.ApplyAsync(db2, failing, tenant, found, _ => true, true, now, CancellationToken.None);
        Assert.Equal((null, false), (noIntro, ai));
        Assert.StartsWith("Hi! Could you tell me", plain.Items.Single(i => i.Key == item.Key).Detail);
        Assert.False(await db2.MessageSummaries.AnyAsync());

        // Working: her line is summarised and kept; the team's email has an opening; the time line stays.
        var writer = new StandInWriter();
        var (worded, intro, used) = await DigestWording.ApplyAsync(db2, writer, tenant, found, _ => true, true, now, CancellationToken.None);
        Assert.True(used);
        Assert.Equal(found.Items.Count + " things today.", intro);
        var line = worded.Items.Single(i => i.Key == item.Key).Detail.Split('\n');
        Assert.Equal("Summary of Ann Owner's message.", line[0]);
        Assert.Equal(item.Detail.Split('\n')[^1], line[^1]);
        Assert.Equal("Summary of Ann Owner's message.", (await db2.MessageSummaries.SingleAsync(s => s.Key == item.Key)).Summary);

        // Her own email next: nothing new to ask for, and no opening paragraph, so the AI isn't called at all.
        var asked = writer.Asked.Count;
        var (mine, mineIntro, _) = await DigestWording.ApplyAsync(db2, writer, tenant, found, i => i.Key == item.Key, false, now, CancellationToken.None);
        Assert.Equal((asked, (string?)null), (writer.Asked.Count, mineIntro));
        Assert.StartsWith("Summary of Ann Owner's message.", mine.Items.Single(i => i.Key == item.Key).Detail);

        // The email says when the AI wrote it.
        var email = DigestRunner.Compose(tenant, worded, now.AddHours(-1), DateTimeOffset.UtcNow, null, ApiFactory.PortalBaseUrl, intro, used)!;
        Assert.Equal(intro, email.Lead);
        Assert.EndsWith(DigestRunner.AiNote, email.Why);
    }
}
