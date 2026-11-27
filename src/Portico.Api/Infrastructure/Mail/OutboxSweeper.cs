// Removes outbox messages older than 24 hours, at startup and then hourly. A claim link stops working 24 hours after it is
// issued, so an older file is a dead credential kept for no reason. It also resolves OutboxLocation when the host starts, which
// is what makes a missing Mail:OutboxPath a startup failure in Production rather than a failure on the first invitation.
namespace Portico.Api.Infrastructure.Mail;

public sealed class OutboxSweeper(OutboxLocation location, TimeProvider clock, ILogger<OutboxSweeper> log) : BackgroundService
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                var removed = location.Sweep(clock.GetUtcNow(), MaxAge);
                if (removed > 0) log.LogInformation("Removed {Count} expired claim-invitation messages from the outbox", removed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning(ex, "The outbox sweep failed; it will try again in an hour");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
