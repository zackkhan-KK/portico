// W2.9 addition B (W6's deploy-1 proof): the scanner's startup check wrote a probe file into the attachments root, so it died on a read-only mount with a bare
// "Read-only file system: /data/attachments/.probe-...". W6 asked whether the scanner could run read-only. It cannot: the scanner WRITES to the attachments root. Its hourly sweep
// (UploadSweep) deletes the files of expired upload intents, the leftovers in _staging, and files that nothing in the database names, and a document's file is removed by it. So the root
// must be writable by the scanner process, and when it is not the start says exactly that and what to do, instead of an operating system error. (The WEB process writes there too, every
// upload.) docs/RUN-THE-BUILD.md says the same.
using Portico.Api.Features.Public.Attachments;

namespace Portico.Api.Tests;

public sealed class AttachmentRootWriteTests
{
    private static string NewRoot() => Path.Combine(Path.GetTempPath(), $"portico-ro-{Guid.NewGuid():N}");

    [Theory]
    [InlineData("io")]
    [InlineData("unauthorized")]
    public void A_root_the_process_cannot_write_to_stops_the_start_with_a_message_that_says_the_scanner_needs_to_write_there(string kind)
    {
        var root = NewRoot();
        Exception failure = kind == "io" ? new IOException($"Read-only file system : '{root}/.probe-1234'") : new UnauthorizedAccessException($"Access to the path '{root}/.probe-1234' is denied.");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            new LocalDiskAttachmentStore(root, Path.Combine(Path.GetTempPath(), "portico-ro-content"), _ => 0u, () => 0u, _ => throw failure));

        Assert.Contains("Attachments:RootPath", ex.Message);
        Assert.Contains(root, ex.Message);
        Assert.Contains("must be writable", ex.Message);
        Assert.Contains("sweep", ex.Message);                                   // why the scanner needs it
        Assert.Contains("read-only", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(failure, ex.InnerException);                                 // and the operating system's own words are kept
    }

    [Fact]
    public void A_writable_root_starts_as_before_and_the_probe_is_removed()
    {
        var root = NewRoot();

        var store = new LocalDiskAttachmentStore(root, Path.Combine(Path.GetTempPath(), "portico-ro-content"), null, null);

        Assert.Equal(root, store.Root);
        Assert.Empty(Directory.GetFiles(root));                                  // no .probe-* left behind
    }
}
