using System.Collections.Concurrent;
using Paddockside.Api.Support;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>The AI for the tests: answers whatever <see cref="Answer"/> says (null: it couldn't), and records what it was asked.</summary>
public sealed class FakeSupportWriter : ISupportWriter
{
    public bool IsConfigured => true;

    public Func<IReadOnlyList<SupportTurn>, string?, SupportSort?> Answer { get; set; } =
        (_, _) => new SupportSort(Infrastructure.Identity.SupportKind.Other, false, "Something to look at", false, "Not covered by the fact sheet.", null);

    public ConcurrentQueue<(string FactSheet, IReadOnlyList<SupportTurn> Conversation, string? Note)> Asked { get; } = new();

    public Task<SupportSort?> SortAsync(string factSheet, IReadOnlyList<SupportTurn> conversation, string? note, CancellationToken cancellationToken)
    {
        Asked.Enqueue((factSheet, conversation, note));
        return Task.FromResult(Answer(conversation, note));
    }
}
