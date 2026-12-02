using Microsoft.EntityFrameworkCore;
using Paddockside.Domain;
using Paddockside.Infrastructure.Persistence;

namespace Paddockside.Api.Digests;

/// <summary>
/// Puts AI-written lines into a summary email (David, 2 Dec 2026): each message is summarised once and kept, so it isn't paid
/// for again in the next email or someone's own; the team's email also gets a short opening paragraph. If the AI isn't set up
/// or fails, the email keeps the messages' own first words.
/// </summary>
public static class DigestWording
{
    /// <summary>Most messages summarised in one go; any more keep their own words.</summary>
    public const int MostAtOnce = 40;

    /// <param name="include">Which items this email shows; only those are summarised.</param>
    /// <param name="withIntro">The team's email: write an opening paragraph too.</param>
    /// <returns>The items with summaries where there are any, the opening paragraph, and whether any words came from the AI.</returns>
    public static async Task<(DigestBuilder.Found Found, string? Intro, bool Worded)> ApplyAsync(PaddocksideDbContext db, IDigestWriter writer, Tenant tenant,
        DigestBuilder.Found found, Func<DigestBuilder.Item, bool> include, bool withIntro, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var shown = found.Items.Where(include).ToList();
        var keys = shown.Where(i => i.Key is not null).Select(i => i.Key!).Distinct().ToList();
        var summaries = keys.Count == 0 ? new Dictionary<string, string>()
            : await db.MessageSummaries.AsNoTracking().Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, s => s.Summary, cancellationToken);

        string? intro = null;
        var missing = shown.Where(i => i.Key is not null && i.Text is not null && !summaries.ContainsKey(i.Key)).DistinctBy(i => i.Key).Take(MostAtOnce).ToList();
        if (writer.IsConfigured && (missing.Count > 0 || (withIntro && shown.Count > 0)))
        {
            var overview = withIntro
                ? shown.Select(i => $"{Heading(i.Kind)}: {i.Title} — {i.Detail.Split('\n')[0]}").ToList()
                : null;
            var words = await writer.WriteAsync(tenant.Name, missing.Select(i => new DigestText(i.Key!, i.From ?? "", i.About ?? "", i.Text!)).ToList(), overview, cancellationToken);
            if (words is not null)
            {
                intro = words.Intro;
                foreach (var (key, summary) in words.Summaries.Where(w => !summaries.ContainsKey(w.Key)))
                {
                    summaries[key] = summary;
                    db.MessageSummaries.Add(new MessageSummary(tenant.Id, key, summary, now));
                }

                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    // Written meanwhile by another email: theirs is kept, ours is still used for this one.
                    foreach (var entry in db.ChangeTracker.Entries<MessageSummary>().Where(e => e.State == EntityState.Added).ToList()) entry.State = EntityState.Detached;
                }
            }
        }

        var worded = intro is not null || shown.Any(i => i.Key is not null && summaries.ContainsKey(i.Key));
        var items = found.Items.Select(i => i.Key is { } key && summaries.TryGetValue(key, out var summary)
            ? i with { Detail = $"{summary}\n{i.Detail.Split('\n')[^1]}" }
            : i).ToList();
        return (found with { Items = items }, intro, worded);
    }

    /// <summary>The summaries already written for these items, put in; nothing is asked of the AI (for screens).</summary>
    public static async Task<IReadOnlyList<DigestBuilder.Item>> StoredAsync(PaddocksideDbContext db, IReadOnlyList<DigestBuilder.Item> items, CancellationToken cancellationToken)
    {
        var keys = items.Where(i => i.Key is not null).Select(i => i.Key!).Distinct().ToList();
        if (keys.Count == 0) return items;
        var summaries = await db.MessageSummaries.AsNoTracking().Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, s => s.Summary, cancellationToken);
        return items.Select(i => i.Key is { } key && summaries.TryGetValue(key, out var summary) ? i with { Detail = summary + (char)10 + i.Detail.Split((char)10)[^1] } : i).ToList();
    }

    private static string Heading(DigestBuilder.Kind kind) => kind switch
    {
        DigestBuilder.Kind.Waiting => "Waiting for a reply",
        DigestBuilder.Kind.Contact => "From a trainer, vet or club",
        DigestBuilder.Kind.Sorting => "Email to sort",
        _ => "Sent by the team",
    };
}
