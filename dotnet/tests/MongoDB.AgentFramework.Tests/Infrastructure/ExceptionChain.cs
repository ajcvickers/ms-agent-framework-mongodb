namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>Walks an exception and its inner exceptions.</summary>
internal static class ExceptionChain
{
    public static IEnumerable<Exception> Of(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }

    /// <summary>
    /// Asserts a cancellation that ended an operation carries no timeout anywhere in its chain: a caller's own
    /// cancellation must not be reported (or wrapped) as the library's timeout.
    /// </summary>
    public static void AssertNoTimeout(Exception exception) =>
        Assert.DoesNotContain(Of(exception), e => e is MongoDBTimeoutException or TimeoutException);
}
