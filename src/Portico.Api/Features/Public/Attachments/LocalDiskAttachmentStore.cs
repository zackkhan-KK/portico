// Where uploaded files live. ONE interface and ONE implementation: local disk. Which storage and which
// scanner the City uses is an owner decision; swapping it means writing another IAttachmentStore.
//
// Layout:  <root>/_staging/<random 128-bit hex>          while a file is being received
//          <root>/<tenant id>/<key part 1>/<key part 2>   after the database has issued its key
// Every name on disk is random or database-issued. The visitor's file name never reaches a path, and the
// stored files have no extension, so nothing can ever be served or run by name. The root must be an
// absolute path OUTSIDE the application's content root (so never under wwwroot), and files are created
// owner-only (0600) in an owner-only (0700) tree on Unix.
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Portico.Api.Features.Public.Attachments;

/// <param name="Id">Random hex name in the staging area. Not a path.</param>
public sealed record StagedFile(string Id, long Length, string Sha256);

public interface IAttachmentStore
{
    string Root { get; }

    /// <summary>Copies the stream into staging, hashing as it goes. At most AttachmentRules.HardMaxBytes.</summary>
    Task<StagedFile> StageAsync(Stream content, CancellationToken ct);

    /// <summary>Moves a staged file to its final place under the tenant and the database-issued key.</summary>
    Task CommitAsync(StagedFile staged, Guid tenantId, string storageKey, CancellationToken ct);

    Task DiscardAsync(StagedFile staged);
    Task DeleteAsync(Guid tenantId, string storageKey);

    /// <summary>Removes staging files older than the age (a request died mid-upload). Returns how many.</summary>
    Task<int> SweepStagingAsync(TimeSpan olderThan);

    /// <summary>The path for a key. Throws ArgumentException for any key the database does not issue.</summary>
    string PathFor(Guid tenantId, string storageKey);
}

public sealed partial class LocalDiskAttachmentStore : IAttachmentStore
{
    private const string StagingDir = "_staging";
    private static readonly UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public string Root { get; }

    public LocalDiskAttachmentStore(string root, string contentRoot)
    {
        if (!Path.IsPathRooted(root)) throw new InvalidOperationException("Attachments:RootPath must be an absolute path.");
        Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);

        var content = Path.GetFullPath(contentRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (Root.Equals(content, StringComparison.Ordinal) || Root.StartsWith(content + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Attachments:RootPath must be outside the application's content root, so a file can never be served by the web server.");

        // On Unix the root must be private to the process's user: created 0700 here, and one that already exists must BE 0700
        // (group or other access to uploaded files is a startup failure, never a warning).
        var existed = Directory.Exists(Root);
        MakeDir(Root);
        if (!OperatingSystem.IsWindows() && existed && File.GetUnixFileMode(Root) != DirMode)
            throw new InvalidOperationException(
                $"Attachments:RootPath '{Root}' must have mode 0700 (owner only), but it is {Convert.ToString((int)File.GetUnixFileMode(Root), 8)}. Run: chmod 700 '{Root}'");
        MakeDir(Path.Combine(Root, StagingDir));
    }

    public async Task<StagedFile> StageAsync(Stream content, CancellationToken ct)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var path = StagingPath(id);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        try
        {
            await using var file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            var buffer = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > AttachmentRules.HardMaxBytes) throw new InvalidDataException("The file is larger than the server limit.");
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        catch
        {
            TryDelete(path);
            throw;
        }
        return new StagedFile(id, total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    public Task CommitAsync(StagedFile staged, Guid tenantId, string storageKey, CancellationToken ct)
    {
        var from = StagingPath(staged.Id);
        var to = PathFor(tenantId, storageKey);
        MakeDir(Path.GetDirectoryName(to)!);
        File.Move(from, to, overwrite: false);
        return Task.CompletedTask;
    }

    public Task DiscardAsync(StagedFile staged)
    {
        TryDelete(StagingPath(staged.Id));
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid tenantId, string storageKey)
    {
        TryDelete(PathFor(tenantId, storageKey));
        return Task.CompletedTask;
    }

    public Task<int> SweepStagingAsync(TimeSpan olderThan)
    {
        var cutoff = DateTime.UtcNow - olderThan;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, StagingDir)))
        {
            if (!StagingIdPattern().IsMatch(Path.GetFileName(file))) continue;      // only names this store issued
            try
            {
                if (File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                File.Delete(file);
                removed++;
            }
            catch (IOException) { /* in use or already gone: next run */ }
        }
        return Task.FromResult(removed);
    }

    public string PathFor(Guid tenantId, string storageKey)
    {
        if (!KeyPattern().IsMatch(storageKey)) throw new ArgumentException("Not a storage key this system issues.", nameof(storageKey));
        var parts = storageKey.Split('/');
        var path = Path.GetFullPath(Path.Combine(Root, tenantId.ToString("D"), parts[0], parts[1]));
        if (!path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("The key resolves outside the storage root.", nameof(storageKey));
        return path;
    }

    private string StagingPath(string id)
    {
        if (!StagingIdPattern().IsMatch(id)) throw new ArgumentException("Not a staging id this store issued.", nameof(id));
        return Path.Combine(Root, StagingDir, id);
    }

    private static void MakeDir(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, DirMode);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* a leftover is swept later; never mask the original failure */ }
    }

    [GeneratedRegex(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"\A[0-9a-f]{32}\z")]
    private static partial Regex StagingIdPattern();
}
