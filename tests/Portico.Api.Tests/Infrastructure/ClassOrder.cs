// Test CLASS order control. Every integration class shares one database (PorticoFixture), so a class that leaves
// state behind can break another that assumes it is absent, and only some orders show it. xUnit v2 has no class
// orderer, so this replaces the framework's executor to reorder the test cases it is handed.
//
//   PORTICO_TEST_CLASS_ORDER unset | default   discovery order, exactly as before (the default, so nothing changes)
//                            reverse           classes in reverse of discovery order
//                            shuffle:<seed>    classes in a repeatable shuffled order
//   PORTICO_TEST_CLASS_ORDER_LOG=<path>        writes the order actually used, one class per line, so a run's log
//                                              can show which order it proves
//
// Methods keep their order within a class. Only the order of the CLASSES changes.
using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("Portico.Api.Tests.Infrastructure.OrderedTestFramework", "Portico.Api.Tests")]

namespace Portico.Api.Tests.Infrastructure;

public sealed class OrderedTestFramework(IMessageSink diagnosticMessageSink) : XunitTestFramework(diagnosticMessageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new OrderedExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class OrderedExecutor(AssemblyName assemblyName, ISourceInformationProvider source, IMessageSink diagnostics)
        : XunitTestFrameworkExecutor(assemblyName, source, diagnostics)
    {
        protected override async void RunTestCases(
            IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            var ordered = ClassOrder.Apply(testCases.ToList(), Environment.GetEnvironmentVariable("PORTICO_TEST_CLASS_ORDER") ?? Environment.GetEnvironmentVariable("PORTICO_TEST_ORDER"),   // PORTICO_TEST_ORDER=reverse is W1.1b's older name for the same switch
                Environment.GetEnvironmentVariable("PORTICO_TEST_CLASS_ORDER_LOG"));
            using var runner = new XunitTestAssemblyRunner(TestAssembly, ordered, DiagnosticMessageSink, executionMessageSink, executionOptions);
            await runner.RunAsync();
        }
    }
}

public static class ClassOrder
{
    public static IReadOnlyList<IXunitTestCase> Apply(IReadOnlyList<IXunitTestCase> cases, string? mode, string? logPath)
    {
        var byClass = cases
            .GroupBy(c => c.TestMethod.TestClass.Class.Name)
            .Select(g => (Name: g.Key, Cases: g.ToList()))
            .ToList();

        var ordered = (mode ?? "default").Trim().ToLowerInvariant() switch
        {
            "" or "default" => byClass,
            "reverse" => Enumerable.Reverse(byClass).ToList(),
            var m when m.StartsWith("shuffle:", StringComparison.Ordinal) && int.TryParse(m["shuffle:".Length..], out var seed) =>
                byClass.OrderBy(_ => 0).OrderBy(c => Hash(seed, c.Name)).ToList(),
            var other => throw new InvalidOperationException($"PORTICO_TEST_CLASS_ORDER '{other}' is not default, reverse or shuffle:<seed>."),
        };

        if (!string.IsNullOrEmpty(logPath)) File.WriteAllLines(logPath, ordered.Select(c => c.Name));
        return ordered.SelectMany(c => c.Cases).ToList();
    }

    // A stable, seeded, order-independent key: the same seed gives the same shuffle on every machine.
    private static int Hash(int seed, string name)
    {
        unchecked
        {
            var h = 17 + seed * 31;
            foreach (var ch in name) h = h * 31 + ch;
            return h ^ (h >> 15);
        }
    }
}
