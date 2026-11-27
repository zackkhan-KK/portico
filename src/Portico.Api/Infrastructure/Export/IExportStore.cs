// Where finished export files are read from. The READ side only: nothing writes a file until the export worker half exists (after 011).
//
// The key arrives from export_download_open, which has already checked that it lies under exports/<this tenant>/. This class does not trust that
// alone (W5.1 round 2, security 2 and 3):
//   - OpenRead takes the SESSION tenant and the key's tenant segment must equal it;
//   - the key must be exactly exports/<guid>/<guid>.csv, anchored with \A and \z (a plain $ also matches before a final newline);
//   - the path is resolved under the store's root, and neither the file nor any directory between the root and it may be a symbolic link:
//     a link in the store could point anywhere on the host, and the store's own root is the only thing it is allowed to read from.
using System.Text.RegularExpressions;

namespace Portico.Api.Infrastructure.Export;

public interface IExportStore
{
    /// <summary>The file for <paramref name="key"/> opened for reading, or null if the key is malformed, belongs to another tenant, passes through a link, or the file is not there.</summary>
    Stream? OpenRead(Guid tenant, string key);

    /// <summary>Begins writing a job's ZIP. STUB (W5.2 red): not written yet.</summary>
    IExportFileWriter BeginWrite(Guid tenant, Guid job);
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
}

public sealed partial class LocalExportStore(IConfiguration config, IHostEnvironment env) : IExportStore
{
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
            FileSystemInfo info = segment.EndsWith(".csv", StringComparison.Ordinal) ? new FileInfo(current) : new DirectoryInfo(current);
            if (!info.Exists || info.LinkTarget is not null) return null;
        }
        var full = Path.GetFullPath(current);
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public IExportFileWriter BeginWrite(Guid tenant, Guid job) => throw new NotImplementedException("W5.2 red: the export store does not write yet");

    [GeneratedRegex(@"\Aexports/(?<tenant>[0-9a-fA-F-]{36})/[0-9a-fA-F-]{36}\.csv\z")]
    private static partial Regex KeyPattern();
}
