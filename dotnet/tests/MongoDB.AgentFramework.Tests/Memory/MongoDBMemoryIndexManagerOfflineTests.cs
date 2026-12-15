using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// How <see cref="MongoDBMemoryIndexManager"/> maps server errors, without a server, so it runs in the Docker-free loop.
/// The collection is a real one with nothing behind it (<see cref="LazyCollection"/>) wrapped in a
/// <see cref="FaultInjector"/> that fails the first index call before it leaves the process. Calls that must first read
/// a real index listing (create, update, ensure) are in <see cref="MongoDBMemoryIndexManagerFaultTests"/>.
/// </summary>
public sealed class MongoDBMemoryIndexManagerOfflineTests
{
    private const string List = "SearchIndexes.ListAsync";
    private const string Drop = "SearchIndexes.DropOneAsync";

    private static (MongoDBMemoryIndexManager Manager, FaultInjector Injector) Create(string method, Exception failure)
    {
        FaultInjector injector = FaultInjector.Over(LazyCollection.Create()).FailBefore(method, 1, failure);
        return (new MongoDBMemoryIndexManager(
            injector.Collection, new MongoDBVectorSearchIndexDefinition("facade_vector", "embedding", 3)), injector);
    }

    private static MongoCommandException Unauthorized() => ServerErrors.CommandFailed(13, "Unauthorized", "not authorized");

    private static MongoCommandException ServerError() => ServerErrors.CommandFailed(999, "InternalError", "boom");

    [Fact]
    public async Task ListMapsAnAuthorizationFailureToAPrivilegeError()
    {
        MongoCommandException failure = Unauthorized();
        (MongoDBMemoryIndexManager manager, _) = Create(List, failure);

        MongoDBIndexPrivilegeException exception =
            await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.ListIndexesAsync());

        Assert.Same(failure, exception.InnerException);
        Assert.Contains("facade_vector", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListMapsAnyOtherServerFailureToARetrievalError()
    {
        MongoCommandException failure = ServerError();
        (MongoDBMemoryIndexManager manager, _) = Create(List, failure);

        MongoDBRetrievalException exception =
            await Assert.ThrowsAsync<MongoDBRetrievalException>(() => manager.ListIndexesAsync());

        Assert.Same(failure, exception.InnerException);
    }

    [Fact]
    public async Task ListLetsCancellationThroughUnmapped()
    {
        (MongoDBMemoryIndexManager manager, _) = Create(List, new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => manager.ListIndexesAsync());
    }

    [Fact]
    public async Task ValidateMapsAnAuthorizationFailureToAPrivilegeError()
    {
        (MongoDBMemoryIndexManager manager, _) = Create(List, Unauthorized());

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.ValidateIndexAsync());
    }

    [Fact]
    public async Task WaitUntilReadyDoesNotRetryAnAuthorizationFailure()
    {
        (MongoDBMemoryIndexManager manager, FaultInjector injector) = Create(List, Unauthorized());

        await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(
            () => manager.WaitUntilReadyAsync(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(10)));

        Assert.Equal(1, injector.CallCount(List));
    }

    [Fact]
    public async Task DropMapsAnAuthorizationFailureToAPrivilegeError()
    {
        MongoCommandException failure = Unauthorized();
        (MongoDBMemoryIndexManager manager, _) = Create(Drop, failure);

        MongoDBIndexPrivilegeException exception =
            await Assert.ThrowsAsync<MongoDBIndexPrivilegeException>(() => manager.DropIndexAsync());

        Assert.Same(failure, exception.InnerException);
    }

    [Fact]
    public async Task DropMapsAnyOtherServerFailureToAPersistenceError()
    {
        MongoCommandException failure = ServerError();
        (MongoDBMemoryIndexManager manager, _) = Create(Drop, failure);

        MongoDBPersistenceException exception =
            await Assert.ThrowsAsync<MongoDBPersistenceException>(() => manager.DropIndexAsync());

        Assert.Same(failure, exception.InnerException);
    }

    [Theory]
    [InlineData("IndexNotFound", "x")]
    [InlineData("NamespaceNotFound", "ns not found")]
    [InlineData("Other", "index does not exist")]
    public async Task DropTreatsAnAlreadyMissingIndexAsSuccess(string codeName, string message)
    {
        (MongoDBMemoryIndexManager manager, FaultInjector injector) =
            Create(Drop, ServerErrors.CommandFailed(26, codeName, message));

        await manager.DropIndexAsync();

        Assert.Equal(1, injector.CallCount(Drop));
    }
}
