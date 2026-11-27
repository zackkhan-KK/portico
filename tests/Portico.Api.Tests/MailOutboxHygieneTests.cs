// The file outbox holds one-time claim links, so it is as sensitive as the tokens in it. Review W1.1c round 1, item 5 (security F3):
// the directory is 0700 and files 0600, the directory is git-ignored, Production refuses to guess where it is, and nothing lingers
// beyond 24 hours.
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Portico.Api.Infrastructure.Mail;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

public sealed class MailOutboxHygieneTests
{
    private sealed class Env(string name, string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), "portico-outbox-hyg-" + Guid.NewGuid().ToString("N"));

    private static OutboxLocation Location(string? path, string env = "Testing", string? root = null)
    {
        var data = new Dictionary<string, string?>();
        if (path is not null) data["Mail:OutboxPath"] = path;
        return new OutboxLocation(new ConfigurationBuilder().AddInMemoryCollection(data).Build(), new Env(env, root ?? NewDir()));
    }

    private static ClaimInvitationMessage Message() =>
        new("lakeforest", Guid.NewGuid(), "owner@example.test", "Bakery", "https://lakeforest.portico.test/account/claim?token=t", DateTimeOffset.UtcNow.AddHours(24));

    [Fact]
    public async Task The_directory_is_0700_and_each_message_file_0600()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = NewDir();
        await new FileOutboxClaimMailer(Location(dir)).SendAsync(Message(), CancellationToken.None);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
        var file = Assert.Single(Directory.GetFiles(dir));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task A_directory_that_already_exists_with_wider_permissions_is_tightened_before_anything_is_written()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = NewDir();
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        await new FileOutboxClaimMailer(Location(dir)).SendAsync(Message(), CancellationToken.None);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Outside_development_and_testing_an_unset_outbox_path_refuses_to_start(string env)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Location(null, env));
        Assert.Contains("Mail:OutboxPath", ex.Message);
        Assert.Throws<InvalidOperationException>(() => Location("  ", env));
        _ = Location(NewDir(), env);   // a configured path is accepted
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void In_development_and_testing_the_default_is_an_outbox_directory_under_the_content_root(string env)
    {
        var root = NewDir();
        Assert.Equal(Path.Combine(root, "outbox"), Location(null, env, root).Directory);
    }

    [Fact]
    public void The_sweep_removes_message_files_older_than_the_age_limit_and_nothing_else()
    {
        var dir = NewDir();
        Directory.CreateDirectory(dir);
        var now = DateTimeOffset.UtcNow;
        string Make(string name, TimeSpan age) { var p = Path.Combine(dir, name); File.WriteAllText(p, "{}"); File.SetLastWriteTimeUtc(p, (now - age).UtcDateTime); return p; }
        var old = Make("old.json", TimeSpan.FromHours(25));
        var fresh = Make("fresh.json", TimeSpan.FromHours(23));
        var other = Make("notes.txt", TimeSpan.FromDays(30));

        var removed = Location(dir).Sweep(now, TimeSpan.FromHours(24));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(other));   // it only ever touches the .json messages
    }

    [Fact]
    public void The_sweep_of_a_directory_that_does_not_exist_yet_is_a_no_op() =>
        Assert.Equal(0, Location(NewDir()).Sweep(DateTimeOffset.UtcNow, TimeSpan.FromHours(24)));

    [Collection(PorticoCollection.Name)]
    public sealed class Hosted(PorticoFixture fx)
    {
        [Fact]
        public void The_host_runs_the_sweeper_so_the_check_happens_at_startup_and_every_hour()
        {
            using var host = new PorticoApiFactory(fx.AppConnectionString);
            using var _ = host.CreateClient();
            Assert.Single(host.Services.GetServices<IHostedService>().OfType<OutboxSweeper>());
        }
    }

    [Fact]
    public void The_outbox_directory_is_git_ignored()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;   // the repository root, as ArchitectureTests finds it
        Assert.NotNull(dir);
        var lines = File.ReadAllLines(Path.Combine(dir!.FullName, ".gitignore")).Select(l => l.Trim()).ToList();
        Assert.Contains("outbox/", lines);
    }
}
