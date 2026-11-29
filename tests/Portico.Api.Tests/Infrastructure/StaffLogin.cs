// Drives the two-step staff sign-in over HTTP and returns the session cookie,
// so tests hold a real, server-issued session rather than a forged principal.
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Npgsql;
using Portico.Api.Infrastructure.Auth;

namespace Portico.Api.Tests.Infrastructure;

public static class StaffLogin
{
    public const string LoginPath = "/api/auth/staff/login";
    public const string VerifyPath = "/api/auth/staff/mfa/verify";

    /// <summary>Step one only. Returns the response and the pending-MFA cookie (if any).</summary>
    public static async Task<(HttpResponseMessage Response, string? Cookie)> PasswordStepAsync(
        HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync(LoginPath, new { email, password });
        return (response, CookieHeader(response));
    }

    public static async Task<HttpResponseMessage> VerifyStepAsync(HttpClient client, string pendingCookie, string code)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, VerifyPath)
        {
            Content = JsonContent.Create(new { code }),
        };
        request.Headers.Add("Cookie", pendingCookie);
        return await client.SendAsync(request);
    }

    /// <summary>Full sign-in. Returns the Cookie header value for the established staff session.</summary>
    public static async Task<string> SignInAsync(HttpClient client, StaffSeed staff)
    {
        var (step1, pending) = await PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);

        var step2 = await VerifyStepAsync(client, pending!, CurrentCode(staff));
        Assert.Equal(HttpStatusCode.NoContent, step2.StatusCode);
        var session = CookieHeader(step2);
        Assert.NotNull(session);
        return session!;
    }

    /// <summary>Set by PorticoFixture: the privileged connection used to forget spent TOTP steps.</summary>
    internal static string? PrivilegedConnectionString { get; set; }

    /// <summary>
    /// A code for this account that the server has not seen. A TOTP code is one-time, and a few dozen tests
    /// sign in as the same few accounts inside one 30 s step, so each request for a code first clears the
    /// account's recorded step (staff_user.mfa_last_used_step), as if the clock had moved on. This stands in for
    /// the passage of time between sign-ins and nothing else: a test that wants a REPLAY calls this once and
    /// presents the one code twice, so the server's own rule is what rejects the second use.
    /// </summary>
    // Replay accounts and how many codes each has been handed. CurrentCode clears the account's spent step, so a test that asks for a
    // SECOND code for a replay assertion erases the very step it means to replay, and the "replay" is then accepted or the assertion
    // quietly tests nothing. Such an account may ask once; asking again throws, loudly, naming the account.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> ReplayAccounts = new();

    /// <summary>Marks an account as a replay account: it may ask CurrentCode for ONE code, and a second request throws.</summary>
    public static void MarkReplayAccount(StaffSeed staff) => ReplayAccounts[staff.Id] = 0;

    public static string CurrentCode(StaffSeed staff)
    {
        if (ReplayAccounts.ContainsKey(staff.Id) && ReplayAccounts.AddOrUpdate(staff.Id, 1, (_, asked) => asked + 1) > 1)
            throw new InvalidOperationException(
                $"CurrentCode was asked a second time for the replay account {staff.Email}. It clears the account's spent TOTP step, which would defeat a replay " +
                "assertion: ask for the code ONCE and present that one code twice.");
        ForgetSpentSteps(staff);
        return TotpService.ComputeCode(staff.TotpSecret, DateTimeOffset.UtcNow);
    }

    private static void ForgetSpentSteps(StaffSeed staff)
    {
        var connectionString = PrivilegedConnectionString
            ?? throw new InvalidOperationException("PorticoFixture has not set StaffLogin.PrivilegedConnectionString.");
        using var db = new NpgsqlConnection(connectionString);
        db.Open();
        db.Execute("update staff_user set mfa_last_used_step = null where id = @id", new { id = staff.Id });
    }

    public static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    /// <summary>Collapses Set-Cookie headers into a Cookie request header, dropping cleared cookies.</summary>
    public static string? CookieHeader(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;
        var pairs = values
            .Select(v => v.Split(';', 2)[0])
            .Where(p => !p.EndsWith('='))
            .ToList();
        return pairs.Count == 0 ? null : string.Join("; ", pairs);
    }
}
