using Microsoft.EntityFrameworkCore;
using Paddockside.Infrastructure.Identity;

namespace Paddockside.Api.Support;

/// <summary>
/// Asks the AI to sort a conversation and, when simple, draft an answer (support inbox, David, 8 Dec 2026). It never sends
/// anything: a draft waits for an operator's Send. If the AI can't be reached it's left for David, "Not sorted".
/// </summary>
public sealed class SupportTriage(PaddocksideIdentityDbContext identity, ISupportWriter writer, TimeProvider clock, ILogger<SupportTriage> logger)
{
    /// <summary>How much of each message goes to the AI: enough to answer, no long quoted history.</summary>
    public const int TextLimit = 4000;

    /// <summary>The last few messages are enough context.</summary>
    public const int Turns = 6;

    public static async Task<string> FactSheetAsync(PaddocksideIdentityDbContext identity, CancellationToken cancellationToken) =>
        await identity.SupportFactSheets.AsNoTracking().Select(s => s.Text).FirstOrDefaultAsync(cancellationToken) is { Length: > 0 } text ? text : DefaultFactSheet.Text;

    /// <param name="note">The operator's instruction for a new draft ("say we'll call them"), or null.</param>
    public async Task SortAsync(Guid conversationId, string? note, CancellationToken cancellationToken)
    {
        var conversation = await identity.SupportConversations.Include(c => c.Messages).SingleAsync(c => c.Id == conversationId, cancellationToken);
        if (conversation.Status == SupportStatus.Notice) return;

        var turns = conversation.Messages.OrderBy(m => m.At).TakeLast(Turns)
            .Select(m => new SupportTurn(m.Outgoing, m.Outgoing ? "Paddockside Support" : $"{m.FromName} <{m.FromEmail}>",
                m.Text.Length > TextLimit ? m.Text[..TextLimit] + "…" : m.Text, m.At))
            .ToList();
        if (conversation.Details is { Length: > 0 } details && turns.Count > 0)
            turns[0] = turns[0] with { Text = $"{details}\n\n{turns[0].Text}" };

        SupportSort? sort = null;
        if (writer.IsConfigured)
        {
            try
            {
                sort = await writer.SortAsync(await FactSheetAsync(identity, cancellationToken), turns, string.IsNullOrWhiteSpace(note) ? null : note.Trim(), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Sorting support conversation #{Number} failed; it's left for David.", conversation.Number);
            }
        }

        var now = clock.GetUtcNow();
        if (sort is null) conversation.NotSorted(now);
        else conversation.Sorted(sort.Kind, sort.Urgent, sort.Summary, sort.Reason, sort.Simple ? sort.Draft : null, now);
        await identity.SaveChangesAsync(cancellationToken);
    }
}
