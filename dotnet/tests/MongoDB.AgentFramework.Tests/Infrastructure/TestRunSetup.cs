using System.Reflection;
using Xunit.Sdk;
using Xunit.v3;

[assembly: TestFramework(typeof(MongoDB.AgentFramework.Tests.Infrastructure.TestRunSetup))]

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// xUnit's own test framework with two decisions that need the whole run: how many tests run at once, and whether
/// <see cref="AtlasLocalFixture"/> starts its container before the first test.
/// </summary>
/// <remarks>
/// xUnit runs as many tests at once as the machine has logical CPUs. All of them share one Atlas Local container, whose
/// search service builds only a few indexes at a time, so on a machine with many CPUs the tests queued for an index
/// longer than their timeouts allow (R-084). Also compiled into IngestionSamples.Tests, so keep it self-contained.
/// </remarks>
public sealed class TestRunSetup : XunitTestFramework
{
    private const int MaxTestsAtOnce = 16;
    private const string MaxParallelThreadsOption = "xunit.execution.MaxParallelThreads";

    /// <summary>True once a run that includes a test of category <c>Integration</c> has started.</summary>
    internal static bool IntegrationTestsSelected { get; private set; }

    /// <summary>The limit for a run: what the run asked for, otherwise the CPU count, but no more than 16.</summary>
    internal static int MaxParallelThreads(int? requested, int processors) =>
        requested is { } value and not 0 ? value : Math.Min(processors, MaxTestsAtOnce);

    protected override ITestFrameworkExecutor CreateExecutor(Assembly assembly) =>
        new Executor(new XunitTestAssembly(assembly, configFileName: null, assembly.GetName().Version));

    private sealed class Executor(IXunitTestAssembly assembly) : XunitTestFrameworkExecutor(assembly)
    {
        public override ValueTask RunTestCases(
            IReadOnlyCollection<IXunitTestCase> testCases,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions,
            CancellationToken cancellationToken)
        {
            IntegrationTestsSelected = testCases.Any(static test =>
                test.Traits.TryGetValue("Category", out IReadOnlyCollection<string>? values) && values.Contains("Integration"));
            executionOptions.SetValue<int?>(
                MaxParallelThreadsOption,
                MaxParallelThreads(executionOptions.MaxParallelThreads(), Environment.ProcessorCount));
            return base.RunTestCases(testCases, executionMessageSink, executionOptions, cancellationToken);
        }
    }
}
