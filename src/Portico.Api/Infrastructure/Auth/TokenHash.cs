// What the database stores in place of a bearer secret (session cookie, claim token, verification
// token): the SHA-256 of its UTF-8 bytes, lowercase hex. The secret itself never reaches Postgres or a log.
using System.Security.Cryptography;
using System.Text;

namespace Portico.Api.Infrastructure.Auth;

public static class TokenHash
{
    public static string Of(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();
}
