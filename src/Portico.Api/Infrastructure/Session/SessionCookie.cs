// The one session cookie, for staff and business alike: __Host-portico-session.
//
// The value is 32 random bytes, base64url. The database never sees it: only its SHA-256 (lowercase
// hex) is stored in app_session (migration 010, session_create), so a database read cannot be replayed
// as a cookie. Everything else about the session (actor, expiry, revocation, last seen) lives in that
// row, which is why logout and suspension take effect on the next request: there is nothing in the
// cookie to trust.
//
// __Host- requires Secure, Path=/ and no Domain, so a sibling subdomain cannot set or shadow it.
using System.Security.Cryptography;

namespace Portico.Api.Infrastructure.Session;

public static class SessionCookie
{
    public const string Name = "__Host-portico-session";

    /// <summary>Absolute lifetime and idle timeout are enforced by session_validate; this only bounds the browser's copy.</summary>
    public static readonly TimeSpan BrowserLifetime = TimeSpan.FromHours(8);

    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>What app_session.token_hash stores: sha256 of the token's UTF-8 bytes, lowercase hex.</summary>
    public static string Hash(string token) => Auth.TokenHash.Of(token);

    /// <summary>The cookie value from the request, or null. Length-bounded so a huge value is never hashed.</summary>
    public static string? Read(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(Name, out var value)) return null;
        return string.IsNullOrEmpty(value) || value.Length > 128 ? null : value;
    }

    public static void Append(HttpResponse response, string token) =>
        response.Cookies.Append(Name, token, Options(BrowserLifetime));

    public static void Clear(HttpResponse response) =>
        response.Cookies.Delete(Name, Options(BrowserLifetime));

    private static CookieOptions Options(TimeSpan maxAge) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        MaxAge = maxAge,
        IsEssential = true,
    };

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
