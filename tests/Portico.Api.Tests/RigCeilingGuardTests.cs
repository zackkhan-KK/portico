// W3.2 round 1, item 27: the two ceilings the served test app lifts (the invitation cooldown and the staff request ceiling) cannot be lifted
// in a real deployment. Outside Development and Testing a cooldown under 60 seconds or a staff ceiling over 600 a minute refuses to start, so
// a test override that leaks into production configuration is a startup failure, not a silently removed limit.
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Portico.Api.Features.Staff;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Tests;

public sealed class RigCeilingGuardTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Config(string key, string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

    [Theory]
    [InlineData("Production", "0", true)]
    [InlineData("Production", "59", true)]
    [InlineData("Production", "60", false)]
    [InlineData("Production", "600", false)]
    [InlineData("Staging", "0", true)]
    [InlineData("Development", "0", false)]
    [InlineData("Testing", "0", false)]
    public void An_invitation_cooldown_under_a_minute_is_refused_outside_development_and_testing(string environment, string seconds, bool refused)
    {
        var make = () => new InvitationThrottle(Config("Invitations:PerBusinessCooldownSeconds", seconds), TimeProvider.System, new Env(environment));

        if (refused) Assert.Throws<InvalidOperationException>(make);
        else make();
    }

    [Theory]
    [InlineData("Production", "5000", true)]
    [InlineData("Production", "601", true)]
    [InlineData("Production", "600", false)]
    [InlineData("Production", "60", false)]
    [InlineData("Staging", "5000", true)]
    [InlineData("Development", "5000", false)]
    [InlineData("Testing", "5000", false)]
    public void A_staff_ceiling_over_600_a_minute_is_refused_outside_development_and_testing(string environment, string perMinute, bool refused)
    {
        var make = () => new StaffRequestLimiter(Config("Limits:StaffRequestsPerMinute", perMinute), null, new Env(environment));

        if (refused) Assert.Throws<InvalidOperationException>(make);
        else make();
    }
}
