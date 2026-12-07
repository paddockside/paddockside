using System.Collections.Concurrent;
using Paddockside.Api.Health;

namespace Paddockside.Isolation.Tests.Api;

/// <summary>Postmark's account for the tests: says what <see cref="Reading"/> holds, and records reactivations.</summary>
public sealed class FakePostmarkAccount : IPostmarkAccount
{
    public bool IsConfigured => true;

    public PostmarkReading Reading { get; set; } = new([new PostmarkStream("outbound", 0, 0, 0)], [], []);

    public ConcurrentQueue<(string Stream, string Email)> Reactivated { get; } = new();

    public Task<PostmarkReading> ReadAsync(DateOnly monthStart, DateOnly daysFrom, DateOnly today, CancellationToken cancellationToken) => Task.FromResult(Reading);

    public Task<(bool Done, string? Why)> ReactivateAsync(string stream, string email, CancellationToken cancellationToken)
    {
        var found = Reading.Suppressed.FirstOrDefault(s => s.Stream == stream && string.Equals(s.Email, email, StringComparison.OrdinalIgnoreCase));
        if (found is null) return Task.FromResult<(bool, string?)>((false, "Not suppressed."));
        if (found.Reason == "SpamComplaint") return Task.FromResult<(bool, string?)>((false, "You can't reactivate a spam complaint."));
        Reactivated.Enqueue((stream, email));
        Reading = Reading with { Suppressed = Reading.Suppressed.Where(s => s != found).ToList() };
        return Task.FromResult<(bool, string?)>((true, null));
    }
}

/// <summary>Twilio's account for the tests.</summary>
public sealed class FakeTwilioAccount : ITwilioAccount
{
    public bool IsConfigured => true;

    public bool HasNumber { get; set; } = true;

    public TwilioReading Reading { get; set; } = new(100m, "USD", [], 0m);

    public Task<TwilioReading> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Reading);
}
