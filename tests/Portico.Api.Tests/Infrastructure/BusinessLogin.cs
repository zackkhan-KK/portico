// Drives the business endpoints over HTTP with a hand-held Cookie header, like StaffLogin.
using System.Net.Http.Json;
using Dapper;
using Portico.Api.Infrastructure.Auth;

namespace Portico.Api.Tests.Infrastructure;

public static class BusinessLogin
{
    public const string SessionCookieName = "__Host-portico-session";

    public static string NewEmail(string prefix = "biz") => $"{prefix}-{Guid.NewGuid():N}@lakeforest.test";

    public static async Task<(HttpResponseMessage Response, string? Cookie)> LoginAsync(HttpClient client, string email, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/business/login", new { email, password });
        return (response, StaffLogin.CookieHeader(response));
    }

    public static async Task<string> SignInAsync(HttpClient client, BusinessSeed account)
    {
        var (response, cookie) = await LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        Assert.NotNull(cookie);
        Assert.StartsWith(SessionCookieName + "=", cookie);
        return cookie!;
    }

    public static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object? body, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    /// <summary>The hash app_session stores for a cookie value: sha256 hex.</summary>
    public static string HashOf(string cookieHeader) =>
        TokenHash.Of(cookieHeader[(cookieHeader.IndexOf('=') + 1)..]);

    public static async Task<string?> ErrorCodeAsync(HttpResponseMessage response) => await StaffBusinessesTests.ErrorCode(response);

    /// <summary>The audit rows an action wrote for this actor id (business or staff), as the privileged role.</summary>
    public static async Task<long> AuditCountAsync(PorticoFixture fx, string action, Guid? actorId = null)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = @action and (@actor::uuid is null or actor_id = @actor)",
            new { t = fx.LakeForestId, action, actor = actorId });
    }
}
