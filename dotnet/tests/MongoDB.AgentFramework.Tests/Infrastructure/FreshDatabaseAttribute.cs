using System.Reflection;
using Xunit.v3;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// Opts a test (or every test of a class, including derived classes) out of the class's shared database:
/// <see cref="RealDatabase.ForTestAsync"/> then gives it its own database, dropped at the end of the test, as
/// <see cref="RealDatabase.CreateAsync"/> does. For tests that create or drop collections, indexes, search indexes or
/// views, leave a transaction or a lock behind, change collection-wide or server-wide state, or assert listings.
/// </summary>
/// <param name="reason">Why the test can't share the class database: one short sentence.</param>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class FreshDatabaseAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;

    /// <summary>
    /// True when the running test's method (read from <see cref="TestContext.Current"/>), <paramref name="testClass"/>
    /// or one of its base classes carries the attribute. Throws outside a running xUnit test, where the method can't be
    /// read: falling back to the shared database would silently ignore a <c>[FreshDatabase]</c> on the method.
    /// </summary>
    internal static bool AppliesTo(Type testClass)
    {
        if (TestContext.Current.TestMethod is not IXunitTestMethod testMethod)
        {
            throw new InvalidOperationException(
                $"RealDatabase.ForTestAsync({testClass.Name}) was called outside a running xUnit test " +
                "(TestContext.Current.TestMethod is not set), so it can't see whether the test method is marked " +
                "[FreshDatabase]. Call it from the test, its constructor, InitializeAsync or DisposeAsync.");
        }

        MethodInfo method = testMethod.Method;
        return method.GetCustomAttribute<FreshDatabaseAttribute>(inherit: true) is not null
            || testClass.GetCustomAttribute<FreshDatabaseAttribute>(inherit: true) is not null;
    }
}
