// The IPv6-loopback precondition of the cap tests. RED STUB (round 2): no opt-out yet.
namespace Portico.Api.Tests.Infrastructure;

public static class Ipv6Precondition
{
    public const string OptOutVariable = "PORTICO_ALLOW_NO_IPV6";
    public const string LedgerVariable = "PORTICO_SKIP_LEDGER";

    /// <summary>True when the test may go on. Without IPv6 it throws (the stub has no opt-out).</summary>
    public static bool CanProceed(bool ipv6Works, string testName, string? optOut = null, string? ledgerPath = null) =>
        ipv6Works ? true : throw new Xunit.Sdk.XunitException($"PRECONDITION: the IPv6 loopback (::1) is not available ({testName}).");
}
