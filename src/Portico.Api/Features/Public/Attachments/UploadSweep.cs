// STUB for the red run. Replaced by the real sweep in the next commit.
namespace Portico.Api.Features.Public.Attachments;

public sealed record SweepResult(int IntentsDeleted, int FilesDeleted, int StagingDeleted);

public sealed class UploadSweep
{
    public Task<SweepResult> RunOnceAsync(CancellationToken ct) => Task.FromResult(new SweepResult(0, 0, 0));
}

public sealed class UploadSweepService
{
    public static readonly TimeSpan Interval = TimeSpan.Zero;
    public static readonly TimeSpan FirstRunDelay = TimeSpan.Zero;
}
