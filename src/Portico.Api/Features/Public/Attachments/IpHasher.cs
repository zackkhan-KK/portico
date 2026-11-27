// upload_intent.ip_hash: what the database keeps of the address that asked for an upload key (to count and to investigate
// abuse, never to show). It was an unsalted SHA-256 of "tenant|address": the IPv4 space is small enough to reverse that table
// in minutes, so the "hash" was the address. It is now an HMAC-SHA256 under a server-side secret (Attachments:IpHashKey),
// which an attacker with the database but not the secret cannot reverse or confirm a guess against.
using System.Security.Cryptography;
using System.Text;

namespace Portico.Api.Features.Public.Attachments;

public static class IpHasher
{
    public const int MinSecretLength = 32;

    public static string Hash(string secret, Guid tenant, string ip)
    {
        var key = Encoding.UTF8.GetBytes(RequireSecret(secret));
        var data = Encoding.UTF8.GetBytes(tenant.ToString("D") + "|" + Network(ip));
        return Convert.ToHexString(HMACSHA256.HashData(key, data)).ToLowerInvariant();
    }

    /// <summary>
    /// The unit of "the same source": an IPv4 address whole, an IPv6 address as its /64 (a visitor holds a whole /64 and can change the rest of the
    /// address at will, so hashing it whole would give every request a fresh quota). Anything that does not parse is hashed as given.
    /// </summary>
    public static string Network(string ip)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || address.IsIPv4MappedToIPv6)
            return ip;
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes).ToString() + "/64";
    }

    public static string RequireSecret(string? secret)
    {
        if (secret is null || secret.Length < MinSecretLength)
            throw new InvalidOperationException($"Attachments:IpHashKey must be at least {MinSecretLength} characters.");
        return secret;
    }
}

/// <summary>The configured secret. Outside Development and Testing it must be set; there a per-process random one is used.</summary>
public sealed class IpHashSecret(string value)
{
    public string Value { get; } = IpHasher.RequireSecret(value);
}
