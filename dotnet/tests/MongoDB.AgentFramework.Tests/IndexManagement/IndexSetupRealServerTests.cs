using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.IndexManagement;

/// <summary>One setup call and one validation call, the same for every store.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
[FreshDatabase("Its tests need an empty database.")]
public sealed class IndexSetupRealServerTests : IAsyncLifetime
{
    private RealDatabase Db { get; set; } = null!;

    public async ValueTask InitializeAsync() => Db = await RealDatabase.ForSharedTestAsync(GetType());

    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("history")]
    [InlineData("memory")]
    [InlineData("sessions")]
    [InlineData("checkpoints")]
    public async Task EnsureOnAnEmptyDatabaseMakesValidationPass(string store)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        IMongoDBIndexSetup component = Create(store);

        MongoDBIndexException missing =
            await Assert.ThrowsAnyAsync<MongoDBIndexException>(() => component.ValidateIndexesAsync(token));
        Assert.Equal(MongoDBIndexErrorReason.Missing, missing.Reason);
        Assert.False(missing.IsTransient);
        await component.EnsureIndexesAsync(cancellationToken: token);
        await component.EnsureIndexesAsync(cancellationToken: token);
        await component.ValidateIndexesAsync(token);
    }

    [Fact]
    public async Task MemorySetupAlsoCreatesTheVectorIndexAndSaysWhatItWaitsFor()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var progress = new RecordingProgress();

        await Create("memory").EnsureIndexesAsync(new MongoDBIndexSetupOptions { Progress = progress }, token);

        List<BsonDocument> indexes = await (await Db.Collection("memories").SearchIndexes
            .ListAsync(cancellationToken: token)).ToListAsync(token);
        BsonDocument vector = Assert.Single(indexes);
        Assert.True(vector["queryable"].ToBoolean());
        Assert.All(progress.Reports, report =>
        {
            Assert.Equal("memories", report.CollectionName);
            Assert.Equal(vector["name"].AsString, report.IndexName);
        });
        Assert.Equal("READY", progress.Reports[^1].State);
        // Each state is reported once, not at every look.
        Assert.Equal(progress.Reports.Count, progress.Reports.Select(report => report.State).Distinct().Count());
    }

    [Fact]
    public async Task WithoutWaitingTheIndexesAreCreatedAndNothingIsReported()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var progress = new RecordingProgress();

        await Create("memory").EnsureIndexesAsync(
            new MongoDBIndexSetupOptions { WaitUntilReady = false, Progress = progress }, token);

        Assert.Single(await (await Db.Collection("memories").SearchIndexes.ListAsync(cancellationToken: token))
            .ToListAsync(token));
        Assert.Empty(progress.Reports);
    }

    [Fact]
    public async Task OneCallSetsUpSeveralStoresAndReportsEveryFailure()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        IMongoDBIndexSetup[] components = [Create("history"), Create("sessions"), Create("checkpoints")];

        AggregateException missing = await Assert.ThrowsAsync<AggregateException>(
            () => MongoDBIndexSetup.ValidateIndexesAsync(components, token));
        Assert.Equal(3, missing.InnerExceptions.Count);
        Assert.All(missing.InnerExceptions, error => Assert.IsType<MongoDBIndexMissingException>(error));

        await MongoDBIndexSetup.EnsureIndexesAsync(components, cancellationToken: token);
        await MongoDBIndexSetup.ValidateIndexesAsync(components, token);
    }

    [Fact]
    public async Task ASingleFailureIsThrownAsItIs()
    {
        await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => MongoDBIndexSetup.ValidateIndexesAsync([Create("history")], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MemoryValidationAlsoChecksTheVectorIndex()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        IMongoDBIndexSetup memory = Create("memory");
        await memory.EnsureIndexesAsync(new MongoDBIndexSetupOptions { WaitUntilReady = false }, token);
        IMongoCollection<BsonDocument> collection = Db.Collection("memories");
        BsonDocument vector = Assert.Single(await (await collection.SearchIndexes.ListAsync(cancellationToken: token))
            .ToListAsync(token));
        await collection.SearchIndexes.DropOneAsync(vector["name"].AsString, token);
        while (await (await collection.SearchIndexes.ListAsync(cancellationToken: token)).AnyAsync(token))
        {
            await Task.Delay(200, token);
        }

        MongoDBIndexMissingException missing =
            await Assert.ThrowsAsync<MongoDBIndexMissingException>(() => memory.ValidateIndexesAsync(token));

        Assert.Contains("Vector Search", missing.Message, StringComparison.Ordinal);
    }

    // What a new Atlas Local container answers until its search service is up. It can't be made to happen on demand.
    private static MongoCommandException ServiceStarting() =>
        ServerErrors.CommandFailed(125, "Error connecting to Search Index Management service.");

    [Fact]
    public async Task SetupWaitsForASearchServiceThatIsStillStarting()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var injector = FaultInjector.Over(Db.Collection("memories"))
            .FailBefore("SearchIndexes.ListAsync", 1, ServiceStarting())
            .FailBefore("SearchIndexes.ListAsync", 2, ServiceStarting());
        var progress = new RecordingProgress();

        await Memory(injector.Collection).EnsureIndexesAsync(new MongoDBIndexSetupOptions { Progress = progress }, token);

        Assert.Equal("search service not reachable yet", progress.Reports[0].State);
        Assert.Equal("READY", progress.Reports[^1].State);
        Assert.Single(progress.Reports, report => report.State == "search service not reachable yet");
    }

    [Fact]
    public async Task WithoutWaitingAStartingSearchServiceIsAConnectionFailureNotAnUnsupportedDeployment()
    {
        var injector = FaultInjector.Over(Db.Collection("memories"))
            .FailBefore("SearchIndexes.ListAsync", 1, ServiceStarting());

        MongoDBUnavailableException failure = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => Memory(injector.Collection).EnsureIndexesAsync(
                new MongoDBIndexSetupOptions { WaitUntilReady = false }, TestContext.Current.CancellationToken));

        Assert.Contains("search service is not reachable yet", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupNeverChangesAnIndexThatDiffersAndSaysWhatToDo()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await Create("memory").EnsureIndexesAsync(cancellationToken: token);
        var other = new MongoDBMemoryProvider(
            Db.Database,
            new RecordingEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions { CollectionName = "memories", ApplicationId = "app", VectorDimensions = 4 });

        MongoDBIndexMismatchException mismatch = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => other.EnsureIndexesAsync(cancellationToken: token));

        Assert.Contains("3 dimensions; expected 4", mismatch.Message, StringComparison.Ordinal);
        Assert.Contains("drop it and call EnsureIndexesAsync again", mismatch.Message, StringComparison.Ordinal);
        await Create("memory").ValidateIndexesAsync(token);
    }

    [Fact]
    public async Task SetupGivesUpAtItsTimeout()
    {
        // The server never gets as far as answering with a ready index.
        var injector = FaultInjector.Over(Db.Collection("memories"));
        for (int call = 1; call <= 20; call++)
        {
            injector.FailBefore("SearchIndexes.ListAsync", call, ServiceStarting());
        }

        MongoDBTimeoutException timeout = await Assert.ThrowsAsync<MongoDBTimeoutException>(
            () => Memory(injector.Collection).EnsureIndexesAsync(
                new MongoDBIndexSetupOptions { Timeout = TimeSpan.FromSeconds(3) },
                TestContext.Current.CancellationToken));

        Assert.Contains("was not ready before timeout", timeout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SetupWaitsFiveMinutesByDefault()
    {
        var options = new MongoDBIndexSetupOptions();

        Assert.True(options.WaitUntilReady);
        Assert.Equal(TimeSpan.FromMinutes(5), options.Timeout);
    }

    private static MongoDBMemoryProvider Memory(IMongoCollection<BsonDocument> collection) =>
        new(
            collection,
            new RecordingEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions { ApplicationId = "app", VectorDimensions = 3 });

    private IMongoDBIndexSetup Create(string store) => store switch
    {
        "history" => new MongoDBChatHistoryProvider(
            Db.Database,
            new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent" }),
        "memory" => new MongoDBMemoryProvider(
            Db.Database,
            new RecordingEmbeddingGenerator(),
            new MongoDBMemoryProviderOptions
            {
                CollectionName = "memories",
                ApplicationId = "app",
                VectorDimensions = 3,
            }),
        "sessions" => new MongoDBAgentSessionStore(
            Db.Database, new MongoDBAgentSessionStoreOptions { ApplicationId = "app", AgentId = "agent" }),
        _ => new MongoDBCheckpointStore(Db.Database, new MongoDBCheckpointStoreOptions { WorkflowId = "workflow" }),
    };

    // Progress<T> posts to the thread pool, so a test would have to wait for the reports.
    private sealed class RecordingProgress : IProgress<MongoDBIndexSetupProgress>
    {
        public List<MongoDBIndexSetupProgress> Reports { get; } = [];

        public void Report(MongoDBIndexSetupProgress value) => Reports.Add(value);
    }
}
