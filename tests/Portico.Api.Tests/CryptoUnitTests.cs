// Unit tests for the two primitives auth rests on.
using Portico.Api.Infrastructure.Auth;

namespace Portico.Api.Tests;

public sealed class TotpServiceTests
{
    // RFC 6238 Appendix B, SHA-1 seed "12345678901234567890", truncated to 6 digits.
    private const string Rfc6238Seed = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    public void Matches_rfc6238_test_vectors(long unixSeconds, string expected)
    {
        Assert.Equal(expected, TotpService.ComputeCode(Rfc6238Seed, DateTimeOffset.FromUnixTimeSeconds(unixSeconds)));
    }

    [Fact]
    public void Accepts_one_step_of_clock_skew_and_no_more()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var previous = TotpService.ComputeCode(Rfc6238Seed, now.AddSeconds(-30));
        var twoBack = TotpService.ComputeCode(Rfc6238Seed, now.AddSeconds(-60));

        Assert.True(TotpService.Verify(Rfc6238Seed, previous, now));
        Assert.False(TotpService.Verify(Rfc6238Seed, twoBack, now));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("abcdef")]
    [InlineData("1234567")]
    public void Rejects_malformed_codes(string code)
    {
        Assert.False(TotpService.Verify(Rfc6238Seed, code, DateTimeOffset.UtcNow));
    }
}

public sealed class Argon2idPasswordHasherTests
{
    private readonly Argon2idPasswordHasher _hasher = new();

    [Fact]
    public void Hash_is_phc_encoded_argon2id_with_owasp_parameters()
    {
        var hash = _hasher.Hash("pw");

        Assert.StartsWith("$argon2id$v=19$m=19456,t=2,p=1$", hash);
    }

    [Fact]
    public void Verifies_the_right_password_and_rejects_the_wrong_one()
    {
        var hash = _hasher.Hash("correct horse");

        Assert.True(_hasher.Verify("correct horse", hash));
        Assert.False(_hasher.Verify("correct horsE", hash));
    }

    [Fact]
    public void An_empty_password_is_rejected_not_thrown_and_never_hashed()
    {
        var hash = _hasher.Hash("correct horse");

        Assert.False(_hasher.Verify("", hash));
        Assert.Throws<ArgumentException>(() => _hasher.Hash(""));
    }

    [Fact]
    public void Same_password_hashes_differently_each_time()
    {
        Assert.NotEqual(_hasher.Hash("pw"), _hasher.Hash("pw"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("PBKDF2$100000$abc$def")]
    [InlineData("$argon2i$v=19$m=19456,t=2,p=1$AAAA$AAAA")]
    [InlineData("$argon2id$v=19$m=1,t=1,p=1$AAAA$AAAA")]
    public void Rejects_foreign_or_weakened_hashes(string stored)
    {
        Assert.False(_hasher.Verify("pw", stored));
    }
}
