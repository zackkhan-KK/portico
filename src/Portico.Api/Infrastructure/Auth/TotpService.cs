// RFC 6238 TOTP (HMAC-SHA1, 30 s step, 6 digits, +/-1 step skew).
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Auth/TotpService.cs.
// Kept: the RFC 4226 truncation, RFC 4648 base32, and encrypting the secret at
// rest with an IDataProtector before it is stored in staff_user.mfa_secret.
// Changed: compute/verify take the clock as a parameter (testable against the
// RFC test vectors), codes must be exactly six ASCII digits (KynexOne's
// int.TryParse accepted "+12345" and " 1234 "), and the comparison is fixed-time.
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace Portico.Api.Infrastructure.Auth;

public sealed class TotpService(IDataProtectionProvider dataProtection)
{
    private const int StepSeconds = 30;
    private const int Digits = 6;
    private const int SkewSteps = 1;

    private readonly IDataProtector _protector = dataProtection.CreateProtector("Portico.Staff.TotpSecret.v1");

    public string GenerateSecret() => ToBase32(RandomNumberGenerator.GetBytes(20));

    public string ProtectSecret(string base32Secret) => _protector.Protect(base32Secret);

    public string UnprotectSecret(string protectedSecret) => _protector.Unprotect(protectedSecret);

    public static string ComputeCode(string base32Secret, DateTimeOffset at) =>
        Compute(FromBase32(base32Secret), at.ToUnixTimeSeconds() / StepSeconds);

    public static bool Verify(string base32Secret, string code, DateTimeOffset now) =>
        TryVerify(base32Secret, code, now, out _);

    /// <summary>
    /// Like <see cref="Verify"/>, and also says WHICH 30 s step the code belongs to. A code is one-time, so the
    /// caller must record that step (MfaStepGuard) and refuse any step it has already seen or passed.
    /// </summary>
    public static bool TryVerify(string base32Secret, string code, DateTimeOffset now, out long matchedStep)
    {
        matchedStep = 0;
        if (code is not { Length: Digits } || !code.All(char.IsAsciiDigit)) return false;

        byte[] key;
        try { key = FromBase32(base32Secret); }
        catch (FormatException) { return false; }

        var current = now.ToUnixTimeSeconds() / StepSeconds;
        var matched = false;
        for (var step = current - SkewSteps; step <= current + SkewSteps; step++)
        {
            // Evaluate every step so timing does not reveal which window matched. Ascending order, so if two
            // steps ever produce the same six digits the later one is reported: the stored step can only rise.
            var hit = CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Compute(key, step)), Encoding.ASCII.GetBytes(code));
            matchedStep = hit ? step : matchedStep;
            matched |= hit;
        }
        return matched;
    }

    private static string Compute(byte[] key, long step)
    {
        var msg = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(msg);
        var hash = HMACSHA1.HashData(key, msg);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
                   | (hash[offset + 1] << 16)
                   | (hash[offset + 2] << 8)
                   | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static string ToBase32(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                sb.Append(Alphabet[(buffer >> bits) & 0x1F]);
            }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 0x1F]);
        return sb.ToString();
    }

    private static byte[] FromBase32(string base32)
    {
        var input = base32.TrimEnd('=').ToUpperInvariant();
        var output = new byte[input.Length * 5 / 8];
        int buffer = 0, bits = 0, index = 0;
        foreach (var c in input)
        {
            var value = Alphabet.IndexOf(c);
            if (value < 0) throw new FormatException("Invalid base32 character.");
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output[index++] = (byte)((buffer >> bits) & 0xFF);
            }
        }
        return output;
    }
}
