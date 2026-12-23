using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using MongoDB.Driver.Search;
using System.Net;

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// The shared index helper (<see cref="MongoDBSearchIndexes"/>) the Memory and RAG index code both call, without a
/// server: classification of server errors and index documents is pure, and the helper's own call-and-map logic runs
/// over a <see cref="FaultInjector"/> that fails each search-index call before it leaves the process.
/// </summary>
public sealed class MongoDBSearchIndexesTests
{
    private static readonly CreateSearchIndexModel Model = new("idx", SearchIndexType.VectorSearch, new BsonDocument());

    private static Func<MongoException, Exception> Map { get; } = exception => new InvalidOperationException("mapped", exception);

    private static Func<MongoException, Exception> MapNeverCalled { get; } =
        _ => throw new Xunit.Sdk.XunitException("the map delegate must not be called");

    private static FaultInjector InjectorFailing(string method, Exception failure) =>
        FaultInjector.Over(LazyCollection.Create()).FailBefore("SearchIndexes." + method, 1, failure);

    private static IMongoSearchIndexManager ManagerFailing(string method, Exception failure) =>
        InjectorFailing(method, failure).Collection.SearchIndexes;

    private static MongoConnectionException Offline() =>
        new(new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))), "offline");

    // ---- Error classification ----

    [Theory]
    [InlineData(13, "Unauthorized", "x")]
    [InlineData(13, null, "x")]
    [InlineData(999, "Unauthorized", "x")]
    [InlineData(999, "unauthorized", "x")]
    [InlineData(999, "Other", "user is NOT AUTHORIZED to do that")]
    public void IsUnauthorizedRecognisesTheCodeTheCodeNameOrTheMessage(int code, string? codeName, string message) =>
        Assert.True(MongoDBSearchIndexes.IsUnauthorized(Command(code, codeName, message)));

    [Theory]
    [InlineData(999, "InternalError", "boom")]
    [InlineData(18, "AuthenticationFailed", "bad credentials")]
    [InlineData(999, null, "")]
    public void IsUnauthorizedIsFalseForOtherServerErrors(int code, string? codeName, string message) =>
        Assert.False(MongoDBSearchIndexes.IsUnauthorized(Command(code, codeName, message)));

    [Fact]
    public void IsUnauthorizedIsFalseForAFailureThatIsNotACommandFailure() =>
        Assert.False(MongoDBSearchIndexes.IsUnauthorized(Offline()));

    [Theory]
    [InlineData(68, null, "x")]
    [InlineData(999, "IndexAlreadyExists", "x")]
    [InlineData(999, "indexalreadyexists", "x")]
    [InlineData(999, "Other", "Index Already Exists with a different definition")]
    // What Atlas Local answers to the loser of two overlapping creates of one index (not code 68, no "already exists").
    [InlineData(999, "Other", "duplicate index names for the same collection: 6b1ffbba7c826f365dcb93fa.")]
    public void IsAlreadyExistsRecognisesTheCodeTheCodeNameOrTheMessage(int code, string? codeName, string message) =>
        Assert.True(MongoDBSearchIndexes.IsAlreadyExists(Command(code, codeName, message)));

    [Fact]
    public void IsAlreadyExistsIsFalseForOtherServerErrorsAndForNonCommandFailures()
    {
        Assert.False(MongoDBSearchIndexes.IsAlreadyExists(Command(999, "InternalError", "boom")));
        Assert.False(MongoDBSearchIndexes.IsAlreadyExists(Offline()));
    }

    [Theory]
    [InlineData(999, "IndexNotFound", "x")]
    [InlineData(999, "NamespaceNotFound", "x")]
    [InlineData(999, "Other", "Index NOT FOUND")]
    [InlineData(999, "Other", "the index does not exist")]
    public void IsNotFoundRecognisesTheCodeNameOrTheMessage(int code, string? codeName, string message) =>
        Assert.True(MongoDBSearchIndexes.IsNotFound(Command(code, codeName, message)));

    [Fact]
    public void IsNotFoundIsFalseForOtherServerErrorsAndForNonCommandFailures()
    {
        Assert.False(MongoDBSearchIndexes.IsNotFound(Command(999, "InternalError", "boom")));
        Assert.False(MongoDBSearchIndexes.IsNotFound(Offline()));
    }

    [Theory]
    [InlineData(26, null, "x")]
    [InlineData(999, "NamespaceNotFound", "x")]
    [InlineData(999, "Other", "caused by :: Collection 'db.memories' does not exist.")]
    public void IsCollectionMissingRecognisesTheCodeTheCodeNameOrTheMessage(int code, string? codeName, string message) =>
        Assert.True(MongoDBSearchIndexes.IsCollectionMissing(Command(code, codeName, message)));

    // Any other missing thing must not lead to creating a collection.
    [Fact]
    public void IsCollectionMissingIsFalseForOtherServerErrorsAndForNonCommandFailures()
    {
        Assert.False(MongoDBSearchIndexes.IsCollectionMissing(Command(27, "IndexNotFound", "the index does not exist")));
        Assert.False(MongoDBSearchIndexes.IsCollectionMissing(Command(999, "Other", "collection is locked")));
        Assert.False(MongoDBSearchIndexes.IsCollectionMissing(Offline()));
    }

    // ---- Index documents ----

    [Fact]
    public void ClassifyReportsAMissingIndexForNull() =>
        Assert.Equal(MongoDBIndexStatus.Missing, MongoDBSearchIndexes.Classify(null));

    [Theory]
    [InlineData("FAILED", false, MongoDBIndexStatus.Failed)]
    [InlineData("failed", true, MongoDBIndexStatus.Failed)]
    [InlineData("BUILDING", false, MongoDBIndexStatus.Building)]
    [InlineData("PENDING", true, MongoDBIndexStatus.Building)]
    [InlineData("", false, MongoDBIndexStatus.Building)]
    [InlineData("READY", true, MongoDBIndexStatus.Ready)]
    [InlineData("ready", true, MongoDBIndexStatus.Ready)]
    [InlineData("READY", false, MongoDBIndexStatus.ReadyNotQueryable)]
    public void ClassifyMapsTheStatusAndQueryableFlag(string status, bool queryable, MongoDBIndexStatus expected) =>
        Assert.Equal(
            expected,
            MongoDBSearchIndexes.Classify(new BsonDocument { { "status", status }, { "queryable", queryable } }));

    [Fact]
    public void ClassifyTreatsAMissingStatusAsBuildingAndAMissingQueryableFlagAsNotQueryable()
    {
        Assert.Equal(MongoDBIndexStatus.Building, MongoDBSearchIndexes.Classify(new BsonDocument()));
        Assert.Equal(
            MongoDBIndexStatus.ReadyNotQueryable,
            MongoDBSearchIndexes.Classify(new BsonDocument("status", "READY")));
    }

    [Fact]
    public void GetDefinitionPrefersTheLatestDefinitionThenTheDefinitionThenAnEmptyDocument()
    {
        var latest = new BsonDocument("v", "latest");
        var current = new BsonDocument("v", "current");

        Assert.Equal(
            latest,
            MongoDBSearchIndexes.GetDefinition(new BsonDocument { { "latestDefinition", latest }, { "definition", current } }));
        Assert.Equal(current, MongoDBSearchIndexes.GetDefinition(new BsonDocument("definition", current)));
        Assert.Equal(new BsonDocument(), MongoDBSearchIndexes.GetDefinition(new BsonDocument()));
    }

    [Fact]
    public void CanReconcileNeedsTheExpectedTypeAndAnIndexThatHasNotFailed()
    {
        BsonDocument building = new("status", "BUILDING");
        BsonDocument failed = new("status", "FAILED");

        Assert.True(MongoDBSearchIndexes.CanReconcile(building, _ => null));
        Assert.False(MongoDBSearchIndexes.CanReconcile(building, _ => "wrong type"));
        Assert.False(MongoDBSearchIndexes.CanReconcile(failed, _ => null));
    }

    // ---- Calling the server: what is swallowed, what is mapped, what passes through ----

    [Theory]
    [InlineData(68, null, "x")]
    [InlineData(999, "IndexAlreadyExists", "x")]
    [InlineData(999, "Other", "index already exists")]
    public async Task CreateTreatsAnAlreadyExistsFailureAsSuccess(int code, string? codeName, string message)
    {
        FaultInjector injector = InjectorFailing("CreateOneAsync", Command(code, codeName, message));

        await MongoDBSearchIndexes.CreateAsync(injector.Collection, Model, MapNeverCalled, default);

        // The failure was swallowed because the driver call was made (once) and failed, not because it never ran.
        Assert.Equal(1, injector.CallCount("SearchIndexes.CreateOneAsync"));
    }

    [Fact]
    public async Task CreateMapsAnyOtherServerFailure()
    {
        MongoCommandException failure = Command(999, "InternalError", "boom");
        IMongoCollection<BsonDocument> collection = InjectorFailing("CreateOneAsync", failure).Collection;

        InvalidOperationException mapped = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MongoDBSearchIndexes.CreateAsync(collection, Model, Map, default));

        Assert.Same(failure, mapped.InnerException);
    }

    [Fact]
    public async Task CreateMapsAFailureToCreateTheMissingCollection()
    {
        MongoCommandException failure = Command(999, "InternalError", "boom");
        FaultInjector injector = InjectorFailing("CreateOneAsync", Command(26, "NamespaceNotFound", "x"))
            .FailBefore("Database.CreateCollectionAsync", 1, failure);

        InvalidOperationException mapped = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MongoDBSearchIndexes.CreateAsync(injector.Collection, Model, Map, default));

        Assert.Same(failure, mapped.InnerException);
        Assert.Equal(1, injector.CallCount("SearchIndexes.CreateOneAsync"));
    }

    [Fact]
    public async Task CreateMapsTheSecondMissingCollectionFailureInsteadOfLooping()
    {
        // Simulates the collection being dropped again between the two creates.
        MongoCommandException failure = Command(26, "NamespaceNotFound", "again");
        FaultInjector injector = InjectorFailing("CreateOneAsync", Command(26, "NamespaceNotFound", "x"))
            .FailBefore("SearchIndexes.CreateOneAsync", 2, failure)
            .FailBefore("Database.CreateCollectionAsync", 1, Command(48, "NamespaceExists", "x"));

        InvalidOperationException mapped = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MongoDBSearchIndexes.CreateAsync(injector.Collection, Model, Map, default));

        Assert.Same(failure, mapped.InnerException);
    }

    [Fact]
    public async Task CreateLetsCancellationThroughWithoutMapping()
    {
        IMongoCollection<BsonDocument> collection =
            InjectorFailing("CreateOneAsync", new OperationCanceledException()).Collection;

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => MongoDBSearchIndexes.CreateAsync(collection, Model, MapNeverCalled, default));
    }

    [Theory]
    [InlineData(999, "IndexNotFound", "x")]
    [InlineData(999, "Other", "index not found")]
    [InlineData(999, "Other", "index does not exist")]
    public async Task DropTreatsANotFoundFailureAsSuccess(int code, string? codeName, string message)
    {
        FaultInjector injector = InjectorFailing("DropOneAsync", Command(code, codeName, message));

        await MongoDBSearchIndexes.DropAsync(injector.Collection.SearchIndexes, "idx", MapNeverCalled, default);

        // The failure was swallowed because the driver call was made (once) and failed, not because it never ran.
        Assert.Equal(1, injector.CallCount("SearchIndexes.DropOneAsync"));
    }

    [Fact]
    public async Task DropMapsAnyOtherServerFailure()
    {
        MongoCommandException failure = Command(999, "InternalError", "boom");
        IMongoSearchIndexManager manager = ManagerFailing("DropOneAsync", failure);

        InvalidOperationException mapped = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MongoDBSearchIndexes.DropAsync(manager, "idx", Map, default));

        Assert.Same(failure, mapped.InnerException);
    }

    [Fact]
    public async Task DropLetsCancellationThroughWithoutMapping()
    {
        IMongoSearchIndexManager manager = ManagerFailing("DropOneAsync", new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => MongoDBSearchIndexes.DropAsync(manager, "idx", MapNeverCalled, default));
    }

    [Fact]
    public async Task UpdateMapsAServerFailureEvenWhenItLooksLikeNotFoundBecauseAMissingIndexIsAnError()
    {
        MongoCommandException failure = Command(999, "IndexNotFound", "index not found");
        IMongoSearchIndexManager manager = ManagerFailing("UpdateAsync", failure);

        InvalidOperationException mapped = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MongoDBSearchIndexes.UpdateAsync(manager, "idx", new BsonDocument(), Map, default));

        Assert.Same(failure, mapped.InnerException);
    }

    [Fact]
    public async Task UpdateLetsCancellationThroughWithoutMapping()
    {
        IMongoSearchIndexManager manager = ManagerFailing("UpdateAsync", new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => MongoDBSearchIndexes.UpdateAsync(manager, "idx", new BsonDocument(), MapNeverCalled, default));
    }

    [Fact]
    public async Task ListAllMapsAServerFailure()
    {
        MongoCommandException failure = Command(999, "InternalError", "boom");
        IMongoSearchIndexManager manager = ManagerFailing("ListAsync", failure);

        InvalidOperationException mapped = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MongoDBSearchIndexes.ListAllAsync(manager, Map, default));

        Assert.Same(failure, mapped.InnerException);
    }

    [Fact]
    public async Task ListAllLetsCancellationThroughWithoutMapping()
    {
        IMongoSearchIndexManager manager = ManagerFailing("ListAsync", new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => MongoDBSearchIndexes.ListAllAsync(manager, MapNeverCalled, default));
    }

    [Fact]
    public async Task FindMapsAServerFailure()
    {
        MongoCommandException failure = Command(999, "InternalError", "boom");
        IMongoSearchIndexManager manager = ManagerFailing("ListAsync", failure);

        InvalidOperationException mapped = await Assert.ThrowsAsync<InvalidOperationException>(
            () => MongoDBSearchIndexes.FindAsync(manager, "idx", Map, default));

        Assert.Same(failure, mapped.InnerException);
    }

    [Fact]
    public async Task FindLetsCancellationThroughWithoutMapping()
    {
        IMongoSearchIndexManager manager = ManagerFailing("ListAsync", new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => MongoDBSearchIndexes.FindAsync(manager, "idx", MapNeverCalled, default));
    }

    // An outage says nothing about the index or the deployment, so the callers' own mapping never sees it.
    [Theory]
    [MemberData(nameof(Outages))]
    public async Task EveryCallReportsAnUnreachableServerAsAConnectionFailure(string method, string kind)
    {
        Exception outage = kind == "lost" ? Offline() : new TimeoutException("no server selected");
        FaultInjector injector = method == "Database.CreateCollectionAsync"
            ? InjectorFailing("CreateOneAsync", Command(26, "NamespaceNotFound", "x")).FailBefore(method, 1, outage)
            : FaultInjector.Over(LazyCollection.Create()).FailBefore(method, 1, outage);
        IMongoSearchIndexManager manager = injector.Collection.SearchIndexes;
        Func<Task>[] calls = method switch
        {
            "SearchIndexes.ListAsync" =>
            [
                () => MongoDBSearchIndexes.FindAsync(manager, "idx", MapNeverCalled, default),
                () => MongoDBSearchIndexes.ListAllAsync(manager, MapNeverCalled, default),
            ],
            "SearchIndexes.DropOneAsync" => [() => MongoDBSearchIndexes.DropAsync(manager, "idx", MapNeverCalled, default)],
            "SearchIndexes.UpdateAsync" =>
                [() => MongoDBSearchIndexes.UpdateAsync(manager, "idx", new BsonDocument(), MapNeverCalled, default)],
            _ => [() => MongoDBSearchIndexes.CreateAsync(injector.Collection, Model, MapNeverCalled, default)],
        };
        if (calls.Length == 2)
        {
            injector.FailBefore(method, 2, outage);
        }

        foreach (Func<Task> call in calls)
        {
            MongoDBConnectionException failure = await Assert.ThrowsAsync<MongoDBConnectionException>(call);
            Assert.Same(outage, failure.InnerException);
        }
    }

    public static TheoryData<string, string> Outages()
    {
        var data = new TheoryData<string, string>();
        foreach (string kind in new[] { "lost", "unselected" })
        {
            data.Add("SearchIndexes.ListAsync", kind);
            data.Add("SearchIndexes.CreateOneAsync", kind);
            data.Add("Database.CreateCollectionAsync", kind);
            data.Add("SearchIndexes.UpdateAsync", kind);
            data.Add("SearchIndexes.DropOneAsync", kind);
        }

        return data;
    }

    private static MongoCommandException Command(int code, string? codeName, string message) =>
        codeName is null ? ServerErrors.CommandFailed(code, message) : ServerErrors.CommandFailed(code, codeName, message);
}
