// Where finished export files are written and read. ONE ZIP per job, at exports/<tenant>/<job>.zip (supervisor decision 8): businesses.csv, submissions.csv
// and manifest.csv inside it, each UTF-8 with a byte-order mark (ExportRunner builds it; this class only stores bytes).
//
// WRITING (W5.2). The export worker, in the scanner process, writes through BeginWrite and the web process only reads, from the same directory (a volume both mount).
//   - The bytes go to a temp file NEXT TO the final name, <job>.<attempt>.zip.part: one name per ATTEMPT (the attempt number is the database's fencing token), so a stale
//     attempt and the one that replaced it never truncate, mix with or delete each other's file. A killed attempt leaves its own .part behind: removing those is retention
//     (PILOT-READINESS gap 26), not the next attempt's business.
//   - CommitAsync flushes, fsyncs, closes, RENAMES the temp file over the final name and fsyncs the parent directory: the rename is atomic, so a reader (the download) sees the
//     old complete file or the new complete file, never half of one, and it survives a power loss; a job finished twice (a re-claim after the file was already renamed)
//     replaces it in place: one .zip, never two.
//   - Disposing a writer that was not committed deletes ITS OWN temp file and no other.
//   - Directories are created 0700 and files 0600 (the export is personal data), and a link anywhere between the root and the file is refused, as on the read side.
//
// READING. The key arrives from export_download_open, which has already checked that it lies under exports/<this tenant>/. This class does not trust that
// alone (W5.1 round 2, security 2 and 3):
//   - OpenRead takes the SESSION tenant and the key's tenant segment must equal it;
//   - the key must be exactly exports/<guid>/<guid>.zip, anchored with \A and \z (a plain $ also matches before a final newline);
//   - the path is resolved under the store's root, and neither the file nor any directory between the root and it may be a symbolic link:
//     a link in the store could point anywhere on the host, and the store's own root is the only thing it is allowed to read from.
using System.Text.RegularExpressions;

namespace Portico.Api.Infrastructure.Export;

/// <summary>The files of exports/&lt;tenant&gt;/. <paramref name="Refused"/> is true when exports/ or the tenant directory is a link: that is NOT an empty directory, and a caller must not act on it as if it were.</summary>
public sealed record ExportListing(bool Refused, IReadOnlyList<string> Names);

public interface IExportStore
{
    /// <summary>The file for <paramref name="key"/> opened for reading, or null if the key is malformed, belongs to another tenant, passes through a link, or the file is not there.</summary>
    Stream? OpenRead(Guid tenant, string key);

    /// <summary>Begins writing a job's ZIP: a temp file next to the final name. Throws IOException or UnauthorizedAccessException when the store cannot be written.</summary>
    IExportFileWriter BeginWrite(Guid tenant, Guid job, int attempt);

    /// <summary>The names of the files in exports/&lt;tenant&gt;/ (this directory only; none when it is absent or is a link). Links are listed by name so the caller can see, and refuse, them.</summary>
    ExportListing ListFiles(Guid tenant);

    /// <summary>Deletes ONE file of exports/&lt;tenant&gt;/ named exactly &lt;job&gt;.zip or &lt;job&gt;.&lt;attempt&gt;.zip.part. True when a regular file was removed; false when it was absent or refused (a bad name, a link, a directory that is a link). Nothing outside exports/&lt;tenant&gt;/ is ever touched.</summary>
    bool Delete(Guid tenant, string name);
}

/// <summary>The job's ZIP being written: a temp file next to its final name, visible at its final key only after <see cref="CommitAsync"/> renames it.</summary>
public interface IExportFileWriter : IAsyncDisposable
{
    Stream Stream { get; }
    string Key { get; }
    Task CommitAsync(CancellationToken ct);
}

public static class ExportFiles
{
    public const string Businesses = "businesses.csv";
    public const string Submissions = "submissions.csv";
    public const string Manifest = "manifest.csv";

    /// <summary>exports/&lt;tenant&gt;/&lt;job&gt;.zip: the one shape export_complete accepts and the store reads.</summary>
    public static string KeyFor(Guid tenant, Guid job) => $"exports/{tenant}/{job}.zip";

    /// <summary>The file the store writes into exports/ when it creates that directory. A volume that is not mounted (or is mounted empty, or was restored without it) has none: the retention sweep
    /// then REFUSES the directory instead of reading it as "no files", which would mark every expired export purged while the real files stay. It must survive backup and restore.</summary>
    public const string RootMarker = ".portico-exports-root";
}

public sealed partial class LocalExportStore(IConfiguration config, IHostEnvironment env) : IExportStore
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    // The root WITHOUT a trailing separator: "/data/exports/" and "/data/exports" are the same place, and the prefix check below adds exactly one.
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config["Export:StoragePath"] is { Length: > 0 } p ? p : Path.Combine(env.ContentRootPath, "export-store")));

    public Stream? OpenRead(Guid tenant, string key)
    {
        var m = KeyPattern().Match(key);
        if (!m.Success || !Guid.TryParse(m.Groups["tenant"].Value, out var keyTenant) || keyTenant != tenant) return null;

        // Walk from the root down: no link may appear on the way (the root itself may be one, as /tmp is on macOS: it is the operator's choice).
        var current = _root;
        foreach (var segment in key.Split('/'))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = segment.EndsWith(".zip", StringComparison.Ordinal) ? new FileInfo(current) : new DirectoryInfo(current);
            if (!info.Exists || info.LinkTarget is not null) return null;
        }
        var full = Path.GetFullPath(current);
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public IExportFileWriter BeginWrite(Guid tenant, Guid job, int attempt)
    {
        var directory = Path.Combine(_root, "exports", tenant.ToString("D"));
        EnsurePrivateDirectory(_root);
        var exportsDirectory = Path.Combine(_root, "exports");
        var createdExports = !Directory.Exists(exportsDirectory);
        EnsurePrivateDirectory(exportsDirectory);
        if (createdExports) WriteRootMarker(exportsDirectory);                   // only the store that CREATES exports/ vouches for it: an exports/ that is merely there (an empty mount point) is not vouched for
        EnsurePrivateDirectory(directory);
        var final = Path.Combine(directory, job.ToString("D") + ".zip");
        var part = Path.Combine(directory, $"{job:D}.{attempt}.zip.part");   // ONE temp name per ATTEMPT: a stale attempt and its replacement never share, truncate or delete each other's
        if (new FileInfo(part).LinkTarget is not null || new FileInfo(final).LinkTarget is not null)
            throw new IOException("An export file path is a link: refused.");
        var stream = new FileStream(part, new FileStreamOptions
        {
            Mode = FileMode.Create,   // an earlier attempt's temp file is truncated, not appended to
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = FileOptions.Asynchronous,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : PrivateFile,
        });
        return new Writer(stream, part, final, directory, ExportFiles.KeyFor(tenant, job));
    }

    public ExportListing ListFiles(Guid tenant)
    {
        var (state, directory) = TenantDirectory(tenant);
        if (state == DirectoryState.Refused) return new ExportListing(true, []);
        if (directory is null) return new ExportListing(false, []);                     // absent: nothing was ever written there
        return new ExportListing(false, [.. new DirectoryInfo(directory).EnumerateFileSystemInfos().Where(i => i is FileInfo || (i.LinkTarget is not null && i is not DirectoryInfo)).Select(i => i.Name)]);
    }

    public bool Delete(Guid tenant, string name)
    {
        if (!DeletablePattern().IsMatch(name)) return false;   // exactly <job>.zip or <job>.<attempt>.zip.part: no separator, no "..", no newline (\z)
        var (_, directory) = TenantDirectory(tenant);
        if (directory is null) return false;
        var file = new FileInfo(Path.Combine(directory, name));
        if (!file.Exists && file.LinkTarget is null) return false;
        if (file.LinkTarget is not null) return false;          // a link is refused, never followed (and not removed: it is not ours to judge)
        if (!Path.GetFullPath(file.FullName).StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        try { file.Delete(); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        return true;
    }

    private static void WriteRootMarker(string exportsDirectory)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(exportsDirectory, ExportFiles.RootMarker), new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                UnixCreateMode = OperatingSystem.IsWindows() ? null : PrivateFile,
            });
            stream.Write("Portico export store: written when this directory was created. The retention sweep refuses to purge while it is missing (an unmounted or empty volume). Keep it in backups.\n"u8);
        }
        catch (IOException) { /* another process created it first, or it is already there */ }
    }

    private enum DirectoryState { Ok, Absent, Refused }

    /// <summary>exports/&lt;tenant&gt; under the root: Ok with its path, Absent (exports/ is there and vouched for by the marker, and this tenant never wrote anything), or Refused: exports/ missing, exports/ without the
    /// marker the store writes when it creates it (an unmounted or empty volume), or exports/ or the tenant directory a link (even a broken one). Nothing is listed or deleted through a link,
    /// and a refusal is NOT an empty directory: reading an unmounted volume as "no files" would mark every expired export purged while the real files stay.</summary>
    private (DirectoryState State, string? Path) TenantDirectory(Guid tenant)
    {
        var exports = new DirectoryInfo(Path.Combine(_root, "exports"));
        if (exports.LinkTarget is not null) return (DirectoryState.Refused, null);
        if (!exports.Exists) return (DirectoryState.Refused, null);          // no exports/ at all: the volume is not mounted (or nothing was ever written, in which case nothing is lost by waiting)
        var marker = new FileInfo(Path.Combine(exports.FullName, ExportFiles.RootMarker));
        if (marker.LinkTarget is not null || !marker.Exists) return (DirectoryState.Refused, null);   // exports/ is there but the store did not create it: an empty volume mounted over it
        var directory = new DirectoryInfo(Path.Combine(_root, "exports", tenant.ToString("D")));
        if (directory.LinkTarget is not null) return (DirectoryState.Refused, null);
        if (!directory.Exists) return (DirectoryState.Absent, null);
        return (DirectoryState.Ok, directory.FullName);
    }

    [GeneratedRegex(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(\.zip|\.[0-9]{1,9}\.zip\.part)\z")]
    private static partial Regex DeletablePattern();

    private void EnsurePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path); else Directory.CreateDirectory(path, PrivateDirectory);   // throws IOException when a file is in the way
        if (path != _root && new DirectoryInfo(path).LinkTarget is not null) throw new IOException("An export directory is a link: refused.");   // the root itself may be one (/tmp on macOS)
    }

    private sealed class Writer(FileStream stream, string part, string final, string directory, string key) : IExportFileWriter
    {
        private bool _committed;
        public Stream Stream => stream;
        public string Key => key;

        public async Task CommitAsync(CancellationToken ct)
        {
            await stream.FlushAsync(ct);
            stream.Flush(flushToDisk: true);            // the bytes are on disk before the name appears
            await stream.DisposeAsync();
            File.Move(part, final, overwrite: true);    // atomic on one volume: a reader sees the old complete file or the new one
            _committed = true;
            Startup.UnixOwner.FsyncDirectory(directory); // and the rename itself is on disk: a power loss does not bring back the old name
        }

        public async ValueTask DisposeAsync()
        {
            await stream.DisposeAsync();
            if (_committed) return;
            try { File.Delete(part); } catch (IOException) { /* a killed process leaves it too: the next attempt overwrites it */ } catch (UnauthorizedAccessException) { }
        }
    }

    [GeneratedRegex(@"\Aexports/(?<tenant>[0-9a-fA-F-]{36})/[0-9a-fA-F-]{36}\.zip\z")]
    private static partial Regex KeyPattern();
}
