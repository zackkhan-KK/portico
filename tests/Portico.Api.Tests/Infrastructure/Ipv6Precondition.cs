// The IPv6-loopback precondition of the cap tests (W1.1e round 2, QA).
//
// Two of the Kestrel tests need TWO distinct loopback clients (127.0.0.1 and ::1) to be two different cap keys. A machine without an IPv6 loopback
// cannot give that, and a test that quietly passes there proves nothing. So by default the precondition FAILS LOUDLY. An environment that really has
// no ::1 (a CI image) may opt out with PORTICO_ALLOW_NO_IPV6=1, which turns the failure into a LEDGERED SKIP: the test returns without proving anything
// and a line naming it and why is appended to the file named by PORTICO_SKIP_LEDGER (run-evidence.sh sets it and copies it into the log; without the
// variable the ledger is skip-ledger.txt beside the test binary). Only the value "1" opts out. A pass with a ledger line is a skip, not a pass.
using Xunit.Sdk;

namespace Portico.Api.Tests.Infrastructure;

public static class Ipv6Precondition
{
    public const string OptOutVariable = "PORTICO_ALLOW_NO_IPV6";
    public const string LedgerVariable = "PORTICO_SKIP_LEDGER";

    /// <summary>True when the test may go on; false when the opt-out skipped it (and the skip is in the ledger); throws when IPv6 is missing and nobody opted out.</summary>
    public static bool CanProceed(bool ipv6Works, string testName) =>
        CanProceed(ipv6Works, testName, Environment.GetEnvironmentVariable(OptOutVariable), Environment.GetEnvironmentVariable(LedgerVariable));

    /// <summary>The same with the opt-out value and the ledger path given (so a test of this helper does not depend on the environment it runs in).</summary>
    public static bool CanProceed(bool ipv6Works, string testName, string? optOut, string? ledgerPath)
    {
        if (ipv6Works) return true;
        if (optOut == "1")
        {
            var path = string.IsNullOrEmpty(ledgerPath) ? Path.Combine(AppContext.BaseDirectory, "skip-ledger.txt") : ledgerPath;
            File.AppendAllText(path, $"SKIPPED {testName}: the IPv6 loopback (::1) is not available on this machine and {OptOutVariable}=1 opted out of the precondition\n");
            return false;
        }
        throw new XunitException($"PRECONDITION: the IPv6 loopback (::1) is not available, and {testName} needs two distinct loopback clients (127.0.0.1 and ::1). Enable IPv6 loopback, run it elsewhere, or set {OptOutVariable}=1 to skip it with a ledger line.");
    }
}
