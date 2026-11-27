// Argon2id password hashing, PHC string format.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Auth/Pbkdf2PasswordHasher.cs
// took the shape (self-describing encoded hash, fixed-time compare, Verify never
// throws on a malformed stored value). Changed: the algorithm is Argon2id, not
// PBKDF2, per the Portico contract, and Verify refuses stored parameters weaker
// than policy so a tampered or legacy row cannot downgrade the work factor.
//
// Parameters follow the OWASP Password Storage Cheat Sheet minimum for Argon2id:
// m = 19 MiB, t = 2, p = 1.
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Portico.Api.Infrastructure.Auth;

public interface IPasswordHasher
{
    string Hash(string password);
    bool Verify(string password, string storedHash);
}

public sealed class Argon2idPasswordHasher : IPasswordHasher
{
    private const int MemoryKib = 19_456;
    private const int Iterations = 2;
    private const int Parallelism = 1;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    // Upper bounds on stored parameters, so a hostile row cannot make Verify burn the CPU or memory.
    private const int MaxMemoryKib = 262_144;
    private const int MaxIterations = 10;
    private const int MaxParallelism = 8;

    public string Hash(string password)
    {
        // A hash of an empty password could never be verified (Verify answers false for one): refuse to make it, with a clear error,
        // rather than let the library fail deep inside Argon2. Callers enforce a minimum length first; this is the last line.
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("A password must not be empty.", nameof(password));
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(password, salt, MemoryKib, Iterations, Parallelism, HashBytes);
        return $"$argon2id$v=19$m={MemoryKib},t={Iterations},p={Parallelism}${B64(salt)}${B64(hash)}";
    }

    public bool Verify(string password, string storedHash)
    {
        if (!TryParse(storedHash, out var m, out var t, out var p, out var salt, out var expected)) return false;
        // Argon2 refuses an empty password. An empty sign-in password must be an ordinary rejection (the same
        // 401 and the same cost as any other), never a 500, so derive from a placeholder and say no.
        var empty = password.Length == 0;
        var actual = Derive(empty ? "\0" : password, salt, m, t, p, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected) && !empty;
    }

    private static bool TryParse(string encoded, out int m, out int t, out int p, out byte[] salt, out byte[] hash)
    {
        m = t = p = 0;
        salt = hash = [];
        if (string.IsNullOrEmpty(encoded)) return false;

        // "", "argon2id", "v=19", "m=..,t=..,p=..", salt, hash
        var parts = encoded.Split('$');
        if (parts.Length != 6 || parts[0] != "" || parts[1] != "argon2id" || parts[2] != "v=19") return false;

        foreach (var kv in parts[3].Split(','))
        {
            var pair = kv.Split('=', 2);
            if (pair.Length != 2 || !int.TryParse(pair[1], out var value)) return false;
            switch (pair[0])
            {
                case "m": m = value; break;
                case "t": t = value; break;
                case "p": p = value; break;
                default: return false;
            }
        }

        if (m < MemoryKib || m > MaxMemoryKib || t < Iterations || t > MaxIterations || p < Parallelism || p > MaxParallelism)
            return false;

        try
        {
            salt = FromB64(parts[4]);
            hash = FromB64(parts[5]);
        }
        catch (FormatException)
        {
            return false;
        }

        return salt.Length >= 8 && hash.Length >= 16;
    }

    private static byte[] Derive(string password, byte[] salt, int memoryKib, int iterations, int parallelism, int length)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memoryKib,
            Iterations = iterations,
            DegreeOfParallelism = parallelism,
        };
        return argon.GetBytes(length);
    }

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=');

    private static byte[] FromB64(string s) => Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
}
