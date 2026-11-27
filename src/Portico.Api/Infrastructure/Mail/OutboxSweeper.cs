// Removes outbox messages older than 24 hours, at startup and then hourly. A claim link stops working 24 hours after it is
// issued, so an older file is a dead credential kept for no reason. It also resolves OutboxLocation when the host starts, which
// is what makes a missing Mail:OutboxPath a startup failure in Production rather than a failure on the first invitation.
namespace Portico.Api.Infrastructure.Mail;

public sealed class OutboxSweeper(OutboxLocation location, TimeProvider clock, ILogger<OutboxSweeper> log) : BackgroundService
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>
    /// Takes the directory at startup: created 0700 if new, tightened to 0700 if it already exists. Tightening fails for a directory
    /// this service does not own (a shared /var/tmp, someone else's home), and then the host refuses to start rather than put one-time
    /// claim links where another account can read or replace them.
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try { location.Ensure(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException(
                $"Mail:OutboxPath ({location.Directory}) must be a directory this service owns (new, empty, or already its own): it could not be made private to this account. {ex.Message}", ex);
        }
        return base.StartAsync(cancellationToken);
    }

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
