// Where the file outbox lives and how it is kept safe. Every file in it holds a one-time claim link, a bearer credential, so
// the directory is treated like the tokens it contains (review W1.1c round 1, item 5):
//   - Mail:OutboxPath is REQUIRED outside Development and Testing. Guessing a directory under the content root in
//     Production would drop credentials next to the application files.
//   - the directory is 0700 and each file 0600, set at creation (an existing wider directory is tightened before use);
//   - messages older than 24 hours are removed (OutboxSweeper): an unconsumed link expires at 24 hours anyway.
// Unix modes do not exist on Windows; there the directory's ACL is inherited from its parent and the same rules are an operator's job.
namespace Portico.Api.Infrastructure.Mail;

public sealed class OutboxLocation
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode MessageMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public OutboxLocation(IConfiguration config, IHostEnvironment env)
    {
        var configured = config["Mail:OutboxPath"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            if (!(env.IsDevelopment() || env.IsEnvironment("Testing")))
                throw new InvalidOperationException(
                    "Mail:OutboxPath must be configured outside Development and Testing: the outbox holds one-time claim links and " +
                    "must be a directory only this service can read, not a default under the application files.");
            configured = Path.Combine(env.ContentRootPath, "outbox");
        }
        Directory = configured;
    }

    public string Directory { get; }

    /// <summary>
    /// Creates the directory (0700) if needed, and tightens it if it already exists with wider permissions. A directory that exists must be OWNED by the
    /// effective uid (an explicit comparison, made before any chmod: gap 23), or this throws and the host refuses to start.
    /// </summary>
    public void Ensure()
    {
        if (OperatingSystem.IsWindows()) { System.IO.Directory.CreateDirectory(Directory); return; }
        System.IO.Directory.CreateDirectory(Directory, DirectoryMode);                // a no-op for a directory that exists
        Startup.UnixOwner.RequireOwnedByService(Directory, "Mail:OutboxPath");
        File.SetUnixFileMode(Directory, DirectoryMode);
    }

    /// <summary>A new message file, created exclusively and, on Unix, 0600 from the first byte.</summary>
    public FileStream CreateMessageFile(string name) =>
        new(Path.Combine(Directory, name), new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : MessageMode,
        });

    /// <summary>Deletes *.json messages last written more than <paramref name="maxAge"/> ago. Anything else in the directory is left alone.</summary>
    public int Sweep(DateTimeOffset now, TimeSpan maxAge)
    {
        if (!System.IO.Directory.Exists(Directory)) return 0;
        var removed = 0;
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
        {
            if (now - File.GetLastWriteTimeUtc(path) <= maxAge) continue;
            try { File.Delete(path); removed++; }
            catch (IOException) { /* in use or already gone: the next sweep tries again */ }
        }
        return removed;
    }
}
