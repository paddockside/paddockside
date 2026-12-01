using Microsoft.Extensions.Options;
using Paddockside.Application.Messaging;

namespace Paddockside.Api.Digests;

/// <summary>
/// Wakes just after each hour and sends the summary emails that are due (DigestRunner); once at start-up too, so a turn
/// missed while the app restarted still goes.
/// </summary>
public sealed class DigestService(IServiceScopeFactory scopes, IOptions<EmailOptions> options, TimeProvider clock, ILogger<DigestService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.DispatchEnabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<DigestRunner>().RunDueAsync(clock.GetUtcNow(), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Summary emails failed; they'll be tried again next hour.");
            }

            var now = clock.GetUtcNow();
            var next = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(1).AddMinutes(1);
            await Task.Delay(next - now, clock, stoppingToken);
        }
    }
}
