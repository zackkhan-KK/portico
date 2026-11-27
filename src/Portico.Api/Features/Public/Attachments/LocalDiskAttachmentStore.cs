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

    /// <summary>
    /// The files under one tenant's directory whose names are keys this system issues ("uuid/uuid"), with when each was last written.
    /// Anything else in there is not ours and is not listed. The reconcile pass asks the database which of them it still knows about.
    /// </summary>
    IEnumerable<StoredFileInfo> EnumerateTenantFiles(Guid tenantId);

    /// <summary>
    /// The same, in ORDINAL key order, starting after <paramref name="afterKey"/> (null: from the start). The reconcile pass keeps a cursor per tenant so its
    /// per-run cap moves through the files instead of examining the same first ones every time. The default sorts everything; the disk store walks lazily.
    /// </summary>
    IEnumerable<StoredFileInfo> EnumerateTenantFiles(Guid tenantId, string? afterKey) =>
        EnumerateTenantFiles(tenantId).OrderBy(f => f.Key, StringComparer.Ordinal).Where(f => afterKey is null || string.CompareOrdinal(f.Key, afterKey) > 0);
}

public sealed record StoredFileInfo(string Key, DateTime LastWriteUtc);

public sealed partial class LocalDiskAttachmentStore : IAttachmentStore
{
    private const string StagingDir = "_staging";
    private static readonly UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public string Root { get; }

    private readonly Func<string, Stream>? _createProbe;

    public LocalDiskAttachmentStore(string root, string contentRoot) : this(root, contentRoot, null, null) { }

    /// <param name="ownerOf">Who owns a path (a Unix user id). Null: ask the operating system. A seam for tests.</param>
    /// <param name="effectiveUser">The user id this process runs as. Null: ask the operating system.</param>
    public LocalDiskAttachmentStore(string root, string contentRoot, Func<string, uint>? ownerOf, Func<uint>? effectiveUser, Func<string, Stream>? createProbe = null)
    {
        _createProbe = createProbe;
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
        if (!OperatingSystem.IsWindows())
        {
            // The root is private to THIS process's user: a directory somebody else owns (even at 0700) is theirs to read and to change.
            var owner = (ownerOf ?? UnixOwner.Of)(Root);
            var me = (effectiveUser ?? UnixOwner.EffectiveUser)();
            if (owner != me)
                throw new InvalidOperationException($"Attachments:RootPath '{Root}' is owned by user {owner} but this process runs as user {me}. Make this user the owner: chown '{Root}'");
        }
        if (!OperatingSystem.IsWindows()) ProbeOwnership(ownerOf ?? UnixOwner.Of, (effectiveUser ?? UnixOwner.EffectiveUser)());
        var staging = Path.Combine(Root, StagingDir);
        var stagingExisted = Directory.Exists(staging);
        MakeDir(staging);
        if (!OperatingSystem.IsWindows() && stagingExisted && File.GetUnixFileMode(staging) != DirMode)
            throw new InvalidOperationException(
                $"Attachments:RootPath '{Root}': the existing _staging directory must have mode 0700 (owner only), but it is {Convert.ToString((int)File.GetUnixFileMode(staging), 8)}. Run: chmod 700 '{staging}'");
    }

    /// <summary>
    /// Makes a file in the root and asks who owns THAT. The directory's owner and mode say who may create files in it; what the process actually
    /// creates there, and who the filesystem then says owns it, is the fact the rest relies on (a shared or remapped mount can disagree with the
    /// directory). The probe is removed whatever happens.
    /// </summary>
    private void ProbeOwnership(Func<string, uint> ownerOf, uint me)
    {
        var probe = Path.Combine(Root, ".probe-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
        try
        {
            try
            {
                using (_createProbe is null
                    ? new FileStream(probe, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite })
                    : _createProbe(probe)) { }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The WEB process writes here on every upload, and the SCANNER process deletes here (its hourly sweep removes the files of expired upload intents, the leftovers in
                // _staging and the files nothing in the database names), so neither can run on a read-only mount. Say so, rather than the operating system's bare error.
                throw new InvalidOperationException(
                    $"Attachments:RootPath '{Root}' must be writable by this process (it could not create a file there: {e.GetType().Name}). The web process stores every upload there and the scanner's " +
                    "hourly sweep deletes expired and unreferenced files from it, so a read-only mount (or a directory this user cannot write to) is not supported for either. Mount it read-write.", e);
            }
            var owner = ownerOf(probe);
            if (owner != me)
                throw new InvalidOperationException($"Attachments:RootPath '{Root}': a probe file this process created there is owned by user {owner}, not by user {me} (the process). The storage is not private to this process.");
        }
        finally { TryDelete(probe); }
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

    public IEnumerable<StoredFileInfo> EnumerateTenantFiles(Guid tenantId, string? afterKey)
    {
        // Lazily, in order: the first-level directories sorted, and inside each the files sorted. A directory before the cursor's is never opened.
        var dir = Path.Combine(Root, tenantId.ToString("D"));
        if (!Directory.Exists(dir)) yield break;
        var afterDir = afterKey is null ? null : afterKey[..Math.Max(0, afterKey.IndexOf('/'))];
        foreach (var first in Directory.EnumerateDirectories(dir).OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal))
        {
            var a = Path.GetFileName(first);
            if (afterDir is not null && string.CompareOrdinal(a, afterDir) < 0) continue;
            foreach (var file in Directory.EnumerateFiles(first).OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
            {
                var key = a + "/" + Path.GetFileName(file);
                if (afterKey is not null && string.CompareOrdinal(key, afterKey) <= 0) continue;
                if (!KeyPattern().IsMatch(key)) continue;
                DateTime written;
                try { written = File.GetLastWriteTimeUtc(file); } catch (IOException) { continue; }
                yield return new StoredFileInfo(key, written);
            }
        }
    }

    public IEnumerable<StoredFileInfo> EnumerateTenantFiles(Guid tenantId)
    {
        var dir = Path.Combine(Root, tenantId.ToString("D"));
        if (!Directory.Exists(dir)) yield break;
        foreach (var first in Directory.EnumerateDirectories(dir))
        {
            var a = Path.GetFileName(first);
            foreach (var file in Directory.EnumerateFiles(first))
            {
                var key = a + "/" + Path.GetFileName(file);
                if (!KeyPattern().IsMatch(key)) continue;                  // only names this system issued
                DateTime written;
                try { written = File.GetLastWriteTimeUtc(file); } catch (IOException) { continue; }
                yield return new StoredFileInfo(key, written);
            }
        }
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

/// <summary>Who owns a path, and who this process is, asked of the runtime's own native layer (no shelling out). Unix only.</summary>
internal static class UnixOwner
{
    // The leading fields of the runtime's own FileStatus (Interop.Sys.FileStatus); only Uid is read. The layout up to Uid is the runtime's contract
    // with its own native library and has been the same across versions. Fail CLOSED: if the probe cannot run, the store refuses to start.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FileStatus
    {
        public int Flags;
        public int Mode;
        public uint Uid;
        public uint Gid;
        public long Size;
        public long ATime, ATimeNsec, MTime, MTimeNsec, CTime, CTimeNsec, BirthTime, BirthTimeNsec, Dev, RDev, Ino;
        public uint UserFlags;
    }

    [System.Runtime.InteropServices.DllImport("libSystem.Native", EntryPoint = "SystemNative_Stat", SetLastError = true)]
    private static extern int Stat([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, out FileStatus status);

    [System.Runtime.InteropServices.DllImport("libSystem.Native", EntryPoint = "SystemNative_GetEUid")]
    private static extern uint GetEUid();

    public static uint Of(string path)
    {
        try
        {
            if (Stat(path, out var status) != 0) throw new InvalidOperationException($"Cannot read the owner of '{path}'.");
            return status.Uid;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException($"Cannot verify who owns '{path}' on this platform: {e.Message}");
        }
    }

    public static uint EffectiveUser()
    {
        try { return GetEUid(); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException($"Cannot read the user this process runs as: {e.Message}");
        }
    }
}
