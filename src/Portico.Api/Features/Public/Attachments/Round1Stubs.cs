// STUBS for the red run (W2.2 round 1). Replaced by the real types in the next commit.
using Microsoft.AspNetCore.Hosting;

namespace Portico.Api.Features.Public.Attachments;

public static class ZipCentralDirectory
{
    public static bool TryReadEntryCount(ReadOnlySpan<byte> bytes, out int count) { count = 0; return false; }
}

public static class IpHasher
{
    public static string Hash(string secret, Guid tenant, string ip) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(tenant + "|" + ip))).ToLowerInvariant();
    public static string RequireSecret(string? secret) => secret ?? "";
}
