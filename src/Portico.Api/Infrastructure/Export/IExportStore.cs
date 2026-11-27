// Where finished export files are read from. The READ side only: nothing writes a file until the export worker half exists (after 011).
//
// The key arrives from export_download_open, which has already checked that it lies under exports/<this tenant>/. This class does not trust
// that alone: the key must be exactly exports/<guid>/<guid>.csv, and the resolved path must stay inside the store's root, so a stored key
// can never walk out of it.
using System.Text.RegularExpressions;

namespace Portico.Api.Infrastructure.Export;

public interface IExportStore
{
    /// <summary>The file for <paramref name="key"/> opened for reading, or null if the key is malformed or the file is not there.</summary>
    Stream? OpenRead(Guid tenant, string key);
}

public sealed partial class LocalExportStore(IConfiguration config, IHostEnvironment env) : IExportStore
{
    private readonly string _root = Path.GetFullPath(config["Export:StoragePath"] is { Length: > 0 } p ? p : Path.Combine(env.ContentRootPath, "export-store"));

    public Stream? OpenRead(Guid tenant, string key) => OpenRead(key);   // RED STUB: ignores the tenant

    private Stream? OpenRead(string key)
    {
        if (!KeyPattern().IsMatch(key)) return null;
        var path = Path.GetFullPath(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan) : null;
    }

    [GeneratedRegex(@"^exports/[0-9a-fA-F-]{36}/[0-9a-fA-F-]{36}\.csv$")]
    private static partial Regex KeyPattern();
}
