// W1.1e.2 round 2 (security 3): ASPNETCORE_FORWARDEDHEADERS_ENABLED (config key ForwardedHeaders_Enabled).
//
// WHAT IT DOES (dotnet/aspnetcore, src/DefaultBuilder/src/ForwardedHeadersOptionsSetup.cs and ForwardedHeadersStartupFilter.cs): when the key is "true" (case-insensitive) the
// default web host adds a startup filter that runs app.UseForwardedHeaders() FIRST, with ForwardedHeaders = XForwardedFor | XForwardedProto and
// options.KnownIPNetworks.Clear(); options.KnownProxies.Clear() ("Only loopback proxies are allowed by default. Clear that restriction because forwarders are being enabled by
// explicit configuration."). With both lists empty the middleware believes the headers of EVERY peer: any client could choose its own address (and so its rate-limit and cap
// key) and its own scheme. That defeats Http:TrustedProxies, and runs before our middleware, so this file proves it on a real host and then pins the refusal to start.
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portico.Api.Infrastructure.Http;
using Xunit;

namespace Portico.Api.Tests;

/// <summary>Tests that change the PROCESS environment run alone: no other test class runs while one of them does.</summary>
[CollectionDefinition("process-environment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection;

/// <summary>W1.1e.3: the REAL environment variables, through the real WebApplication.CreateBuilder, as an operator would set them.</summary>
[Collection("process-environment")]
public sealed class FrameworkForwardedHeadersEnvironmentTests
{
    private static T WithEnvironment<T>(IDictionary<string, string?> variables, Func<T> body)
    {
        var before = variables.Keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k));
        try
        {
            foreach (var (k, v) in variables) Environment.SetEnvironmentVariable(k, v);
            return body();
        }
        finally { foreach (var (k, v) in before) Environment.SetEnvironmentVariable(k, v); }
    }

    [Fact]
    public void ASPNETCORE_FORWARDEDHEADERS_ENABLED_true_in_a_Production_process_refuses_to_start()
    {
        var ex = WithEnvironment<InvalidOperationException>(
            new Dictionary<string, string?> { ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true", ["ASPNETCORE_ENVIRONMENT"] = "Production" },
            () =>
            {
                var builder = WebApplication.CreateBuilder();                       // reads the two variables exactly as Program.cs does
                Assert.Equal("Production", builder.Environment.EnvironmentName);
                return Assert.Throws<InvalidOperationException>(() => FrameworkForwardedHeaders.Check(builder.Configuration, builder.Environment));
            });

        Assert.Contains("ASPNETCORE_FORWARDEDHEADERS_ENABLED", ex.Message);
    }

    [Fact]
    public void The_same_variable_in_a_Development_process_is_allowed_and_a_Production_process_without_it_starts()
    {
        WithEnvironment<int>(new Dictionary<string, string?> { ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true", ["ASPNETCORE_ENVIRONMENT"] = "Development" }, () =>
        {
            var builder = WebApplication.CreateBuilder();
            FrameworkForwardedHeaders.Check(builder.Configuration, builder.Environment);
            return 0;
        });
        WithEnvironment<int>(new Dictionary<string, string?> { ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = null, ["ASPNETCORE_ENVIRONMENT"] = "Production" }, () =>
        {
            var builder = WebApplication.CreateBuilder();
            FrameworkForwardedHeaders.Check(builder.Configuration, builder.Environment);
            return 0;
        });
    }
}

public sealed class FrameworkForwardedHeadersTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static IConfiguration Cfg(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    [Fact]
    public async Task The_framework_switch_makes_the_host_believe_a_peer_that_Http_TrustedProxies_does_not_name()
    {
        // The peer is 127.0.0.1; Http:TrustedProxies names ANOTHER address, so our own middleware would not believe it. With the framework's switch on, it does.
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ForwardedHeaders_Enabled"] = "true", ["Http:TrustedProxies:0"] = "10.1.2.3" });
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UsePorticoForwardedHeaders(builder.Configuration);
        app.MapGet("/seen", (HttpContext c) => Results.Text(c.Request.Scheme + "|" + c.Connection.RemoteIpAddress));
        await app.StartAsync();
        var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/seen");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.77");

        var seen = await client.SendAsync(request);

        Assert.Equal("https|203.0.113.77", await seen.Content.ReadAsStringAsync());   // believed from a peer nobody trusted: this is why it must not be on outside development
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("anything-else")]
    public void Outside_Development_and_Testing_the_switch_refuses_to_start(string environment)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => FrameworkForwardedHeaders.Check(Cfg(("ForwardedHeaders_Enabled", "true")), new Env(environment)));

        Assert.Contains("ForwardedHeaders_Enabled", ex.Message);
        Assert.Contains("ASPNETCORE_FORWARDEDHEADERS_ENABLED", ex.Message);
        Assert.Contains("Http:TrustedProxies", ex.Message);
    }

    [Theory]
    [InlineData("ForwardedHeaders_Enabled", "true")]
    [InlineData("FORWARDEDHEADERS_ENABLED", "true")]       // the environment variable ASPNETCORE_FORWARDEDHEADERS_ENABLED arrives with its prefix stripped
    [InlineData("forwardedheaders_enabled", "TRUE")]
    [InlineData("ForwardedHeaders_Enabled", "True")]
    public void Every_spelling_the_framework_reads_is_refused(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => FrameworkForwardedHeaders.Check(Cfg((key, value)), new Env("Production")));

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void In_Development_and_Testing_it_is_allowed(string environment) =>
        FrameworkForwardedHeaders.Check(Cfg(("ForwardedHeaders_Enabled", "true")), new Env(environment));

    [Theory]
    [InlineData("false")]
    [InlineData("")]
    [InlineData("1")]          // the framework compares with "true" only
    [InlineData("yes")]
    public void A_value_the_framework_does_not_read_as_true_is_not_refused(string value) =>
        FrameworkForwardedHeaders.Check(Cfg(("ForwardedHeaders_Enabled", value)), new Env("Production"));

    [Fact]
    public void The_switch_absent_is_not_refused() => FrameworkForwardedHeaders.Check(Cfg(), new Env("Production"));

    [Fact]
    public void The_real_Program_makes_the_check_before_it_builds_the_host()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        var program = ConcurrencyCapPipelineTests.StripComments(File.ReadAllText(Path.Combine(dir!.FullName, "src", "Portico.Api", "Program.cs")));

        var check = program.IndexOf("FrameworkForwardedHeaders.Check(", StringComparison.Ordinal);
        var build = program.IndexOf("builder.Build()", StringComparison.Ordinal);

        Assert.True(check >= 0, "Program.cs does not call FrameworkForwardedHeaders.Check");
        Assert.True(check < build, "the check must run before the host is built");
    }
}
