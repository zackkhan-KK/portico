// PILOT-READINESS gap 23: who the process is, and whom the directories it writes personal data and bearer credentials to belong to.
//
//   RunAsRootGuard   refuses to start as euid 0 outside Development and Testing. A service that runs as root takes any directory and can read any
//                    file, so every "owned by the service user" rule below would be decoration (W6's image runs as uid 10001; run the service unprivileged).
//   UnixOwner        the owner of a path and the effective uid, and the comparison of the two. Used for the export store and the mail outbox: the
//                    directory must be OWNED by the account the service runs as. Before this, "owned" was only the side effect of a chmod that
//                    happened to fail for anyone else, which a root process, or a capability, would not have failed.
//
// No Unix owner API exists in .NET, so the lookup calls libc: stat() on macOS (st_uid at offset 16 of the 64-bit-inode struct) and statx() on Linux
// (stx_uid at offset 20, the same on every architecture). Any other Unix reports "cannot be determined", which the comparison REFUSES rather than
// assumes: an owner we cannot read is not an owner we have checked. Windows has no owner-uid model and is skipped (its directory ACL is the operator's job).
using System.Reflection;
using System.Runtime.InteropServices;

namespace Portico.Api.Infrastructure.Startup;

public sealed class RunAsRootGuard(IHostEnvironment env, Func<bool>? isPrivileged = null) : IHostedService
{
    /// <summary>Throws when this process is privileged (euid 0) and the environment is not Development or Testing.</summary>
    public void Check()
    {
        var local = env.IsDevelopment() || env.IsEnvironment("Testing");
        if (!local && (isPrivileged ?? (() => Environment.IsPrivilegedProcess))())
            throw new InvalidOperationException(
                "This process is running as euid 0 (root). Outside Development and Testing the service must run as an unprivileged user: as root it can read and replace any file, " +
                "so the rules that its export and mail directories belong to the service account mean nothing. Run it as an unprivileged user (the container image runs as uid 10001).");
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Check();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class UnixOwner
{
    private const string Libc = "portico_libc";   // resolved below: the C library is named differently on macOS, glibc and musl

    static UnixOwner()
    {
        if (!OperatingSystem.IsWindows()) NativeLibrary.SetDllImportResolver(typeof(UnixOwner).Assembly, Resolve);
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Libc) return IntPtr.Zero;
        string[] candidates = OperatingSystem.IsMacOS()
            ? ["libSystem.dylib", "/usr/lib/libSystem.B.dylib"]
            : ["libc.so.6", "libc", "libc.musl-x86_64.so.1", "libc.musl-aarch64.so.1", "libc.so"];
        foreach (var candidate in candidates)
            if (NativeLibrary.TryLoad(candidate, out var handle)) return handle;
        return IntPtr.Zero;
    }

    [DllImport(Libc, EntryPoint = "geteuid")]
    private static extern uint GetEuid();

    [DllImport(Libc, EntryPoint = "stat", SetLastError = true)]
    private static extern int StatPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buffer);

    [DllImport(Libc, EntryPoint = "statx", SetLastError = true)]
    private static extern int StatxPath(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);

    [DllImport(Libc, EntryPoint = "open", SetLastError = true)]
    private static extern int OpenPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport(Libc, EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int fd);

    [DllImport(Libc, EntryPoint = "close")]
    private static extern int Close(int fd);

    /// <summary>
    /// Flushes a DIRECTORY to disk (fsync on its descriptor), so a rename inside it survives a power loss. .NET cannot open a directory as a file, hence libc.
    /// A no-op on Windows. Throws IOException when the directory cannot be opened or flushed.
    /// </summary>
    public static void FsyncDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var fd = OpenPath(path, 0);   // O_RDONLY is 0 everywhere
        if (fd < 0) throw new IOException($"Could not open the directory {path} to flush it (errno {Marshal.GetLastPInvokeError()}).");
        try { if (Fsync(fd) != 0) throw new IOException($"Could not flush the directory {path} (errno {Marshal.GetLastPInvokeError()})."); }
        finally { Close(fd); }
    }

    /// <summary>The effective uid of this process, or null where there is none (Windows) or libc could not be called.</summary>
    public static uint? EffectiveUid()
    {
        if (OperatingSystem.IsWindows()) return null;
        try { return GetEuid(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    /// <summary>The owner uid of <paramref name="path"/> (following links), or null when it cannot be determined on this platform.</summary>
    public static uint? OwnerOf(string path)
    {
        try
        {
            var buffer = new byte[512];
            if (OperatingSystem.IsMacOS())
                return StatPath(path, buffer) == 0 ? BitConverter.ToUInt32(buffer, 16) : null;
            if (OperatingSystem.IsLinux())
            {
                const int AtFdcwd = -100;
                const uint StatxUid = 0x8;
                if (StatxPath(AtFdcwd, path, 0, StatxUid, buffer) != 0) return null;
                var mask = BitConverter.ToUInt32(buffer, 0);
                return (mask & StatxUid) == 0 ? null : BitConverter.ToUInt32(buffer, 20);
            }
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    /// <summary>
    /// Throws when <paramref name="path"/> is not owned by the effective uid, or when either uid cannot be determined. The two lookups can be
    /// replaced so the comparison itself is testable without a foreign account. Nothing is changed on disk here: call it BEFORE any chmod.
    /// </summary>
    public static void RequireOwnedByService(string path, string setting, Func<string, uint?>? ownerOf = null, Func<uint?>? effectiveUid = null)
    {
        if (OperatingSystem.IsWindows() && ownerOf is null) return;
        var euid = (effectiveUid ?? EffectiveUid)();
        var owner = (ownerOf ?? OwnerOf)(path);
        if (euid is null || owner is null)
            throw new InvalidOperationException(
                $"{setting} ({path}): the owner of the directory or the uid this service runs as could not be determined on this platform, so the directory cannot be shown to belong to the service. Refusing to use it.");
        if (owner != euid)
            throw new InvalidOperationException(
                $"{setting} ({path}) is owned by uid {owner}, but this service runs as uid {euid}: another account could read or replace what is kept there (personal data, or one-time credentials). " +
                "Use a directory this service account owns, or change its owner.");
    }
}
