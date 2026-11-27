// W3.2 round 2, before-merge item 2 (docs/reviews/W3.2-round2.md): "refuses to start" must be true.
// The invitation cooldown, the staff ceiling and the business ceiling each refuse a value that a test host lifts when the environment is not
// Development or Testing. The refusal sits in each class's constructor, and a singleton is built on first use, so a lifted value in a real
// deployment used to boot and fail at the first request, or never. These tests boot the WHOLE host under ASPNETCORE_ENVIRONMENT=Production
// and require the lifted value to stop it at startup, and a control with no lifted value to start.
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ProductionBootTests(PorticoFixture fx)
{
    /// <summary>The app as a real deployment boots it: Production, its own key ring and outbox directories, the settings the host requires.</summary>
    private sealed class ProductionFactory(string appConnection, string authConnection, IReadOnlyDictionary<string, string> lifted) : WebApplicationFactory<Program>
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "portico-prod-boot-" + Guid.NewGuid().ToString("N"));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:App", appConnection);
            builder.UseSetting("ConnectionStrings:Auth", authConnection);
            builder.UseSetting("Public:BaseUrlTemplate", "https://{tenant}.portico.test");
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(_dir, "keys"));
            builder.UseSetting("Mail:OutboxPath", Path.Combine(_dir, "outbox"));
            foreach (var (key, value) in lifted) builder.UseSetting(key, value);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
    }

    private static string Flatten(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException) parts.Add(e.Message);
        return string.Join(" | ", parts);
    }

    private ProductionFactory Host(params (string Key, string Value)[] lifted) =>
        new(fx.AppConnectionString, fx.AuthConnectionString, lifted.ToDictionary(l => l.Key, l => l.Value));

    [Fact]
    public void A_host_with_no_lifted_value_starts_under_Production()
    {
        using var host = Host();

        using var client = host.CreateClient();                                            // starts the host: a throw here would fail the test

        Assert.NotNull(host.Services);
    }

    [Theory]
    [InlineData("Invitations:PerBusinessCooldownSeconds", "0", "Invitations:PerBusinessCooldownSeconds")]
    [InlineData("Limits:StaffRequestsPerMinute", "100000", "Limits:StaffRequestsPerMinute")]
    [InlineData("Limits:BusinessRequestsPerMinute", "100000", "Limits:BusinessRequestsPerMinute")]
    public void A_lifted_ceiling_stops_the_host_at_startup_under_Production_before_any_request(string key, string value, string named)
    {
        using var host = Host((key, value));

        var ex = Assert.ThrowsAny<Exception>(() => host.CreateClient());

        Assert.Contains(named, Flatten(ex));
        Assert.Contains("Production", Flatten(ex));
    }
}
