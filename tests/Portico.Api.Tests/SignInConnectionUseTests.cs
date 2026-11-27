// A sign-in must not hold more database connections than it uses, and running out of connections must
// not look like a server bug.
//
// Found by the slow-hasher burst (StaffAuthConcurrencyTests): 30 parallel sign-ins, each holding a connection for the
// whole of a 1.5 s password check, died with 500 "53300: remaining connection slots are reserved for roles with the
// SUPERUSER attribute". Two causes, both fixed with these tests:
//   1. MapAuthApiGroup committed the portico_app transaction before opening AuthDb but kept the portico_app CONNECTION
//      checked out for the whole request, so a sign-in held two server connections while it hashed and used one.
//   2. Out of connections (the server's 53300, or this host's own pool exhausted) fell through to the exception handler
//      as a 500. It is a capacity condition the caller can retry: 503 with Retry-After, same error shape, nothing saved.
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class SignInConnectionUseTests(PorticoFixture fx)
{
    private const string UnknownStaff = "nobody-at-all@lakeforest.test";

    /// <summary>
    /// Wraps the real hasher; while a password is being checked it asks the portico_app pool for a connection. The pool
    /// has room for exactly one, so the answer is "yes" only if the request has given its own back.
    /// </summary>
    private sealed class ProbeHasher(IPasswordHasher inner, IServiceProvider sp, TimeSpan delay) : IPasswordHasher
    {
        public bool? AppConnectionWasFree;

        public string Hash(string password) => inner.Hash(password);

        public bool Verify(string password, string storedHash)
        {
            try { using var c = sp.GetRequiredService<NpgsqlDataSource>().OpenConnection(); AppConnectionWasFree = true; }
            catch (Exception) { AppConnectionWasFree = false; }
            Thread.Sleep(delay);
            return inner.Verify(password, storedHash);
        }
    }

    private string OneConnectionAppString => new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = 1, Timeout = 1 }.ConnectionString;

    private static HttpClient ClientFor(PorticoApiFactory host) => host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    [Fact]
    public async Task A_sign_in_gives_back_its_portico_app_connection_before_the_password_is_checked()
    {
        ProbeHasher? probe = null;
        using var host = new PorticoApiFactory(OneConnectionAppString)
        {
            ExtraServices = services =>
            {
                services.Remove(services.Single(d => d.ServiceType == typeof(IPasswordHasher)));
                services.AddSingleton<IPasswordHasher>(sp => probe = new ProbeHasher(new Argon2idPasswordHasher(), sp, TimeSpan.Zero));
            },
        };
        using var client = ClientFor(host);

        var (response, _) = await StaffLogin.PasswordStepAsync(client, UnknownStaff, "not the password");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotNull(probe);
        Assert.True(probe!.AppConnectionWasFree, "the portico_app connection that resolved the tenant is given back before the password is checked");
    }

    [Fact]
    public async Task When_the_pool_has_no_free_connection_sign_in_says_503_and_try_again_not_500()
    {
        // One portico_auth connection and a 1 s wait for it; the first sign-in holds it for 1.5 s while it checks the password.
        var authCs = new NpgsqlConnectionStringBuilder(fx.AuthConnectionString) { MaxPoolSize = 1, Timeout = 1 }.ConnectionString;
        using var host = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["ConnectionStrings:Auth"] = authCs })
        {
            ExtraServices = services =>
            {
                services.Remove(services.Single(d => d.ServiceType == typeof(IPasswordHasher)));
                services.AddSingleton<IPasswordHasher>(sp => new ProbeHasher(new Argon2idPasswordHasher(), sp, TimeSpan.FromMilliseconds(1500)));
            },
        };
        using var client = ClientFor(host);

        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(async i =>
            (await StaffLogin.PasswordStepAsync(client, UnknownStaff, $"wrong {i}")).Response));

        var statuses = responses.Select(r => (int)r.StatusCode).Order().ToArray();
        Assert.True(statuses.SequenceEqual([401, 503]),
            $"one sign-in gets the connection (401), the other is told to try again (503); got {string.Join(",", statuses)}; host logged: "
            + string.Join(" || ", host.CapturedLogs().Where(l => l.Contains(" Error:")).Select(l => l[..Math.Min(l.Length, 400)]).Take(2)));

        var busy = responses.Single(r => r.StatusCode == HttpStatusCode.ServiceUnavailable);
        Assert.True(busy.Headers.RetryAfter is not null, "503 carries Retry-After");
        var body = await busy.Content.ReadAsStringAsync();
        Assert.Contains("\"code\":\"temporarily_unavailable\"", body);
        Assert.DoesNotContain("Npgsql", body);
        Assert.DoesNotContain("pool", body, StringComparison.OrdinalIgnoreCase);
        Assert.Null(StaffLogin.CookieHeader(busy));
    }
}
