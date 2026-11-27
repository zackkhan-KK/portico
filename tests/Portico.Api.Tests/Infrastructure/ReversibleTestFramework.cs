// Runs the suite in REVERSE class order when PORTICO_TEST_ORDER=reverse, in the SAME process (so the one shared database
// sees the classes in the opposite order, which is what exposes tests that depend on rows another class left behind).
// Without the variable nothing changes: the default framework behaviour is untouched.
//
// xUnit v2 groups the test cases of one collection by class in order of first appearance; handing the executor the cases
// reversed therefore reverses the class order. (Method order inside a class is the framework's own deterministic order.)
using System.Reflection;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Portico.Api.Tests.Infrastructure.ReversibleTestFramework", "Portico.Api.Tests")]

namespace Portico.Api.Tests.Infrastructure;

public sealed class ReversibleTestFramework(IMessageSink diagnosticMessageSink) : XunitTestFramework(diagnosticMessageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new ReversibleExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class ReversibleExecutor(AssemblyName assemblyName, ISourceInformationProvider sources, IMessageSink diagnostics)
        : XunitTestFrameworkExecutor(assemblyName, sources, diagnostics)
    {
        protected override async void RunTestCases(
            IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            var reverse = string.Equals(Environment.GetEnvironmentVariable("PORTICO_TEST_ORDER"), "reverse", StringComparison.OrdinalIgnoreCase);
            var cases = reverse ? testCases.Reverse().ToList() : testCases;
            if (reverse) DiagnosticMessageSink.OnMessage(new DiagnosticMessage("PORTICO_TEST_ORDER=reverse: test cases handed to the runner in reverse order"));
            using var runner = new XunitTestAssemblyRunner(TestAssembly, cases, DiagnosticMessageSink, executionMessageSink, executionOptions);
            await runner.RunAsync();
        }
    }
}
