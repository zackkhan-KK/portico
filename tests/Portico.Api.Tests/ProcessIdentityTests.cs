// PILOT-READINESS gap 23, items 1 and 2.
//   1. The process refuses to start as euid 0 outside Development and Testing (a service that runs as root takes any directory and defeats every
//      "owned by the service user" rule below; W6's image runs as uid 10001).
//   2. The export store and the mail outbox must be OWNED by the effective uid: an explicit comparison of the directory's owner with geteuid(), not
//      the side effect of a chmod that happens to fail. A directory some other account owns (a shared /var/tmp, someone else's home) can be read or
//      swapped by that account, and both directories hold personal data or bearer credentials.
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Portico.Api.Infrastructure.Export;
using Portico.Api.Infrastructure.Mail;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Startup;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

public sealed class ProcessIdentityTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static string FreshDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "portico-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    // ---- item 1: euid 0 ----

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    public void A_process_running_as_root_refuses_to_start_outside_development_and_testing(string environment)
    {
        var guard = new RunAsRootGuard(new Env(environment), isPrivileged: () => true);

        var ex = Assert.Throws<InvalidOperationException>(() => guard.Check());

        Assert.Contains("euid 0", ex.Message);
        Assert.Contains("unprivileged", ex.Message);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void Root_is_allowed_in_development_and_testing(string environment)
    {
        var guard = new RunAsRootGuard(new Env(environment), isPrivileged: () => true);

        guard.Check();
    }

    [Fact]
    public void An_unprivileged_process_starts_in_production()
    {
        var guard = new RunAsRootGuard(new Env("Production"), isPrivileged: () => false);

        guard.Check();
    }

    [Fact]
    public void The_real_check_asks_the_operating_system_and_the_test_run_is_not_root_unless_it_says_so()
    {
        // Not an assertion about the machine: it proves the default is wired to the real euid, by agreeing with the explicit comparison.
        var guard = new RunAsRootGuard(new Env("Production"));
        Assert.NotNull(UnixOwner.EffectiveUid());
        var asRoot = UnixOwner.EffectiveUid() == 0;

        if (asRoot) Assert.Throws<InvalidOperationException>(() => guard.Check());
        else guard.Check();
    }

    // ---- item 2: the owner comparison ----

    [Fact]
    public void A_directory_owned_by_the_effective_uid_passes()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = FreshDirectory();

        UnixOwner.RequireOwnedByService(dir, "Export:StoragePath");   // does not throw
    }

    [Fact]
    public void A_directory_another_account_owns_is_refused_naming_both_uids()
    {
        if (OperatingSystem.IsWindows()) return;
        var me = UnixOwner.EffectiveUid()!.Value;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            UnixOwner.RequireOwnedByService("/anywhere", "Export:StoragePath", ownerOf: _ => me + 1, effectiveUid: () => me));

        Assert.Contains($"owned by uid {me + 1}", ex.Message);
        Assert.Contains($"uid {me}", ex.Message);
        Assert.Contains("Export:StoragePath", ex.Message);
    }

    [Fact]
    public void An_owner_that_cannot_be_determined_is_refused_not_assumed()
    {
        if (OperatingSystem.IsWindows()) return;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            UnixOwner.RequireOwnedByService("/anywhere", "Mail:OutboxPath", ownerOf: _ => null, effectiveUid: () => 1000));

        Assert.Contains("could not be determined", ex.Message);
    }

    [Fact]
    public void The_real_owner_lookup_agrees_with_the_real_effective_uid_for_a_directory_this_process_just_made()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = FreshDirectory();

        Assert.NotNull(UnixOwner.EffectiveUid());   // the real lookups answer on this platform (a stub that says null for both would otherwise agree with itself)
        Assert.Equal(UnixOwner.EffectiveUid(), UnixOwner.OwnerOf(dir));
    }

    [Fact]
    public void A_real_directory_owned_by_root_is_refused_when_this_process_is_not_root()
    {
        if (OperatingSystem.IsWindows() || UnixOwner.EffectiveUid() == 0) return;   // as root there is no foreign directory to find, and nothing to prove

        Assert.Equal(0u, UnixOwner.OwnerOf("/"));   // the real lookup sees a real foreign owner
        var ex = Assert.Throws<InvalidOperationException>(() => UnixOwner.RequireOwnedByService("/", "Export:StoragePath"));
        Assert.Contains("owned by uid 0", ex.Message);
    }

    // ---- item 2: the two directories use it ----

    [Fact]
    public async Task The_export_store_refuses_a_storage_path_another_account_owns_BEFORE_it_touches_the_mode()
    {
        if (OperatingSystem.IsWindows() || UnixOwner.EffectiveUid() == 0) return;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Export:StoragePath"] = "/usr" }).Build();
        var startup = new ExportStoreStartup(config, new Env("Production"), NullLogger<ExportStoreStartup>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => startup.StartAsync(CancellationToken.None));

        Assert.Contains("owned by uid 0", ex.Message);   // the explicit comparison, not "it could not be made private"
        Assert.Contains("Export:StoragePath", ex.Message);
    }

    [Fact]
    public async Task The_export_store_accepts_a_directory_the_service_owns()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = FreshDirectory();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Export:StoragePath"] = dir }).Build();

        await new ExportStoreStartup(config, new Env("Production"), NullLogger<ExportStoreStartup>.Instance).StartAsync(CancellationToken.None);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));   // and made private
    }

    [Fact]
    public void The_mail_outbox_refuses_a_directory_another_account_owns_BEFORE_it_touches_the_mode()
    {
        if (OperatingSystem.IsWindows() || UnixOwner.EffectiveUid() == 0) return;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Mail:OutboxPath"] = "/usr" }).Build();
        var location = new OutboxLocation(config, new Env("Production"));

        var ex = Assert.Throws<InvalidOperationException>(() => location.Ensure());

        Assert.Contains("owned by uid 0", ex.Message);
        Assert.Contains("Mail:OutboxPath", ex.Message);
    }

    [Fact]
    public void The_mail_outbox_accepts_a_new_directory_and_one_the_service_already_owns()
    {
        if (OperatingSystem.IsWindows()) return;
        var fresh = Path.Combine(Path.GetTempPath(), "portico-outbox-" + Guid.NewGuid().ToString("N"));
        var existing = FreshDirectory();

        foreach (var path in new[] { fresh, existing })
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Mail:OutboxPath"] = path }).Build();
            new OutboxLocation(config, new Env("Production")).Ensure();
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
        }
    }
}

[Collection(PorticoCollection.Name)]
public sealed class ProcessIdentityWiringTests(PorticoFixture fx)
{
    [Fact]
    public void The_real_Program_registers_the_root_guard()
    {
        // Deleting the registration in Program.cs would leave a host that starts as root in Production, and no other test would notice.
        Assert.Single(fx.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<RunAsRootGuard>());
    }
}
