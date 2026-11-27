// R2: no test may depend on what ANOTHER class left in a shared tenant, the shared storage root, or the shared database. The one way to show it is to
// run the classes in a different order. xUnit runs the classes of a collection in discovery order and offers no hook to change that, so this
// framework wrapper reorders the test cases it is handed, by class, when PORTICO_TEST_ORDER says so:
//     PORTICO_TEST_ORDER=reverse          the classes in reverse name order
//     PORTICO_TEST_ORDER=shuffle:12345    the classes in an order fixed by that seed
// Unset (the normal run, and CI) it does nothing. PORTICO_TEST_ORDER_LOG=<file> writes the class order that was used.
using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("Portico.Api.Tests.Infrastructure.OrderedTestFramework", "Portico.Api.Tests")]

namespace Portico.Api.Tests.Infrastructure;

public sealed class OrderedTestFramework(IMessageSink diagnosticMessageSink) : XunitTestFramework(diagnosticMessageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new OrderedExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class OrderedExecutor(AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider, IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            var mode = Environment.GetEnvironmentVariable("PORTICO_TEST_ORDER");
            if (!string.IsNullOrWhiteSpace(mode)) testCases = Reorder(testCases, mode);
            using var runner = new XunitTestAssemblyRunner(TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
            await runner.RunAsync();
        }

        internal static IEnumerable<IXunitTestCase> Reorder(IEnumerable<IXunitTestCase> testCases, string mode)
        {
            var byClass = testCases.GroupBy(c => c.TestMethod.TestClass.Class.Name).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            if (mode.Equals("reverse", StringComparison.OrdinalIgnoreCase)) byClass.Reverse();
            else if (mode.StartsWith("shuffle:", StringComparison.OrdinalIgnoreCase) && int.TryParse(mode["shuffle:".Length..], out var seed))
            {
                var random = new Random(seed);
                byClass = [.. byClass.OrderBy(_ => random.Next())];
            }
            else throw new InvalidOperationException($"PORTICO_TEST_ORDER '{mode}' is not 'reverse' or 'shuffle:<seed>'.");

            if (Environment.GetEnvironmentVariable("PORTICO_TEST_ORDER_LOG") is { Length: > 0 } log)
                File.WriteAllLines(log, byClass.Select(g => g.Key));
            return byClass.SelectMany(g => g).ToList();
        }
    }
}
