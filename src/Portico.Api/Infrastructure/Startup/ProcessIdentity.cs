// RED STUBS (gap 23): each behaves like the absence of the feature, so the tests that pin it fail first.
namespace Portico.Api.Infrastructure.Startup;

public sealed class RunAsRootGuard(IHostEnvironment env, Func<bool>? isPrivileged = null) : IHostedService
{
    public void Check() { }
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class UnixOwner
{
    public static uint? EffectiveUid() => null;
    public static uint? OwnerOf(string path) => null;
    public static void RequireOwnedByService(string path, string setting, Func<string, uint?>? ownerOf = null, Func<uint?>? effectiveUid = null) { }
}
