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

/// <summary>The support@ mailbox for the tests: hands out what's queued after the position asked for; <see cref="Failure"/> makes it fail.</summary>
public sealed class FakeSupportMailbox : ISupportMailbox
{
    public bool IsConfigured { get; set; } = true;

    public uint UidValidity { get; set; } = 7;

    public List<(uint Uid, IncomingSupport Mail)> Messages { get; } = [];

    public Exception? Failure { get; set; }

    public List<MailboxPosition?> Asked { get; } = [];

    public void Deliver(IncomingSupport mail) => Messages.Add(((uint)Messages.Count + 1, mail));

    public Task<MailboxBatch> ReadAsync(MailboxPosition? from, DateTimeOffset firstSince, CancellationToken cancellationToken)
    {
        Asked.Add(from);
        if (Failure is not null) throw Failure;
        var after = from is { } f && f.UidValidity == UidValidity ? f.LastUid : 0;
        var batch = Messages.Where(m => m.Uid > after && (from is not null || m.Mail.At >= firstSince)).Take(SupportCollector.BatchSize).ToList();
        var last = batch.Count > 0 ? batch[^1].Uid : after == 0 && Messages.Count > 0 ? Messages[^1].Uid : after;
        return Task.FromResult(new MailboxBatch(new MailboxPosition(UidValidity, last), batch.Select(m => m.Mail).ToList()));
    }
}
