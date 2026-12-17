using System.Globalization;
using Xunit.Sdk;
using Xunit.v3;

[assembly: TestCaseOrderer(typeof(MongoDB.AgentFramework.Tests.Infrastructure.TestOrder))]

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// Orders the tests of each class as the <c>AF_TEST_ORDER</c> environment variable says, so tests that share a class
/// database (<see cref="RealDatabase.ForTestAsync"/>) can be run in other orders to find order dependencies: unset, empty
/// or <c>default</c> keeps xUnit's order; <c>reverse</c> reverses it; <c>shuffle:&lt;seed&gt;</c> shuffles it with that
/// integer seed (the same seed gives the same order). Any other value fails the run.
/// </summary>
public sealed class TestOrder : ITestCaseOrderer
{
    internal const string Variable = "AF_TEST_ORDER";

    public IReadOnlyCollection<TTestCase> OrderTestCases<TTestCase>(IReadOnlyCollection<TTestCase> testCases)
        where TTestCase : notnull, ITestCase =>
        Apply(Parse(Environment.GetEnvironmentVariable(Variable)), DefaultTestCaseOrderer.Instance.OrderTestCases(testCases));

    /// <summary>Parses an <c>AF_TEST_ORDER</c> value (null, empty or <c>default</c> is xUnit's order); anything unknown throws.</summary>
    internal static Mode Parse(string? value)
    {
        string trimmed = value?.Trim() ?? "";
        if (trimmed.Length == 0 || string.Equals(trimmed, "default", StringComparison.OrdinalIgnoreCase))
        {
            return Mode.Default;
        }

        if (string.Equals(trimmed, "reverse", StringComparison.OrdinalIgnoreCase))
        {
            return Mode.Reverse;
        }

        const string shuffle = "shuffle:";
        if (trimmed.StartsWith(shuffle, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(trimmed[shuffle.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed))
        {
            return Mode.Shuffle(seed);
        }

        throw new ArgumentException(
            $"{Variable}='{value}' is not a test order: use default, reverse or shuffle:<integer seed>.", nameof(value));
    }

    internal static IReadOnlyList<T> Apply<T>(Mode mode, IReadOnlyCollection<T> ordered)
    {
        var result = new List<T>(ordered);
        if (mode.Reversed)
        {
            result.Reverse();
        }
        else if (mode.Seed is int seed)
        {
            // Fisher-Yates with a seeded Random: deterministic for a seed (seeded Random keeps its algorithm across runtimes).
            var random = new Random(seed);
            for (int i = result.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (result[i], result[j]) = (result[j], result[i]);
            }
        }

        return result;
    }

    internal readonly record struct Mode(bool Reversed, int? Seed)
    {
        public static Mode Default => default;

        public static Mode Reverse => new(Reversed: true, Seed: null);

        public static Mode Shuffle(int seed) => new(Reversed: false, Seed: seed);
    }
}
