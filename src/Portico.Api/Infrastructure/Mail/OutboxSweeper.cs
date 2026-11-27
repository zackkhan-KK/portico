// RED STUB (W1.1c round 1, item 5): not yet doing anything.
namespace Portico.Api.Infrastructure.Mail;

public sealed class OutboxSweeper : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
}
