using Microsoft.Agents.AI;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.EndToEnd;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>Adding chunks to a retriever's collection and deleting a source's chunks.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-rag")]
public sealed class MongoDBRetrieverChunkTests : RAGRealServerTestBase
{
    private const int Timeout = 90_000;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    public static TheoryData<MongoDBSearchMode> Modes =>
    [
        MongoDBSearchMode.VectorAnn, MongoDBSearchMode.VectorEnn, MongoDBSearchMode.FullText, MongoDBSearchMode.HybridRrf,
    ];

    [Theory(Timeout = Timeout)]
    [MemberData(nameof(Modes))]
    [FreshDatabase("It creates and waits for search indexes.")]
    public async Task AnAddedChunkIsFoundWithItsSourceAndMetadata(MongoDBSearchMode mode)
    {
        if (mode == MongoDBSearchMode.HybridRrf)
        {
            await TestServerVersion.SkipWithoutRankFusionAsync();
        }

        MongoDBRetriever rag = Retriever(mode, static options =>
        {
            options.MetadataFieldNames = ["section", "page.number"];
            options.FilterFieldNames = ["section"];
        });
        await rag.EnsureIndexesAsync();

        await rag.AddChunksAsync(
        [
            new MongoDBChunk
            {
                Id = "manual#1",
                SourceId = "manual",
                Text = "blue widgets ship flat",
                SourceName = "Widget manual",
                SourceUrl = "https://example.com/manual",
                Metadata = new Dictionary<string, BsonValue> { ["section"] = "shipping", ["page.number"] = 4 },
            },
            new MongoDBChunk { Id = "notes#1", SourceId = "notes", Text = "blue widgets come with a key" },
        ]);

        IReadOnlyList<MongoDBSearchResult> results = await RAGSearchHelpers.SearchUntilCountAsync(rag, "blue widgets", 2, Deadline);
        MongoDBSearchResult manual = Assert.Single(results, static result => result.Id == "manual#1");
        Assert.Equal("blue widgets ship flat", manual.Text);
        Assert.Equal("Widget manual", manual.SourceName);
        Assert.Equal("https://example.com/manual", manual.SourceUrl);
        Assert.Equal("shipping", manual.Metadata["section"]);
        Assert.Equal(4, manual.Metadata["page.number"]);
        Assert.Equal(
            "manual#1",
            Assert.Single(await rag.SearchAsync("blue widgets", session: null, MongoDBSearchFilter.Equal("section", "shipping"))).Id);

        BsonDocument stored = await StoredAsync("manual#1");
        Assert.Equal("manual", stored["source"]["id"]);
        Assert.Equal(mode != MongoDBSearchMode.FullText, stored.Contains("embedding"));
        BsonDocument bare = await StoredAsync("notes#1");
        Assert.Equal(new BsonDocument("id", "notes"), bare["source"]);
    }

    // A model can write half of an emoji. MongoDB takes only whole characters.
    [Fact(Timeout = Timeout)]
    public async Task HalfACharacterDoesNotFailTheSearch() =>
        Assert.Empty(await Retriever(MongoDBSearchMode.FullText).SearchAsync("blue widgets \ud83d"));

    // A splitter that cuts by length leaves it.
    [Fact(Timeout = Timeout)]
    public async Task HalfACharacterInAChunkIsReplaced()
    {
        await Retriever(MongoDBSearchMode.VectorEnn).AddChunksAsync([Chunk("a", "blue \ud83d")]);

        Assert.Equal("blue \ufffd", (await StoredAsync("a"))["text"]);
    }

    // With another collation than the collection's, MongoDB 8.0 looks up each result by a scan.
    [Theory(Timeout = Timeout)]
    [InlineData(MongoDBSearchMode.FullText, true, true)]
    [InlineData(MongoDBSearchMode.FullText, false, false)]
    [InlineData(MongoDBSearchMode.VectorAnn, true, false)]
    [InlineData(MongoDBSearchMode.VectorEnn, true, false)]
    public async Task OnlyATextSearchWithAFilterAsksForACollation(MongoDBSearchMode mode, bool filtered, bool asks)
    {
        var recorder = new CommandRecorder { DatabaseName = Collection.Database.DatabaseNamespace.DatabaseName };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions
            {
                SearchMode = mode,
                MandatoryFilter = filtered ? MongoDBSearchFilter.Equal("section", "a") : null,
            },
            collection: client.GetDatabase(recorder.DatabaseName)
                .GetCollection<BsonDocument>(Collection.CollectionNamespace.CollectionName));

        await rag.SearchAsync("blue");

        // Finding nothing, it also lists the search indexes with an aggregation.
        BsonDocument search = Assert.Single(
            recorder.Documents,
            static command => command.TryGetValue("pipeline", out BsonValue stages) &&
                stages[0].AsBsonDocument.GetElement(0).Name is "$search" or "$vectorSearch");
        Assert.Equal(asks, search.Contains("collation"));
    }

    [Fact(Timeout = Timeout)]
    public async Task AddingAChunkAgainReplacesIt()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn);

        await rag.AddChunksAsync([Chunk("a", "old", name: "Manual")]);
        await rag.AddChunksAsync([Chunk("a", "new")]);

        BsonDocument stored = Assert.Single(await Collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync());
        Assert.Equal("new", stored["text"]);
        Assert.Equal(new BsonDocument("id", "manual"), stored["source"]);
    }

    [Fact(Timeout = Timeout)]
    public async Task DeletingASourceDeletesItsChunksAndNoOthers()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn);
        await rag.AddChunksAsync(
            [Chunk("a"), Chunk("b"), new MongoDBChunk { Id = "c", SourceId = "other", Text = "kept" }]);

        Assert.Equal(2, await rag.DeleteSourceAsync("manual"));
        Assert.Equal(0, await rag.DeleteSourceAsync("manual"));

        AssertIds(await StoredIdsAsync(), "c");
    }

    [Fact(Timeout = Timeout)]
    public async Task ARetrieverThatIsLimitedToATenantWritesAndDeletesForTheTenantItIsGiven()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn, static options => options.TenantFieldName = "tenant_id");

        await rag.AddChunksAsync([Chunk("a1")], tenantId: "tenant-a");
        await rag.AddChunksAsync([Chunk("b1")], tenantId: "tenant-b");

        Assert.Equal("tenant-a", (await StoredAsync("a1"))["tenant_id"]);
        // An id that another tenant has cannot be taken over.
        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => rag.AddChunksAsync([Chunk("a1", "taken over")], tenantId: "tenant-b"));
        Assert.Equal("tenant-a", (await StoredAsync("a1"))["tenant_id"]);
        Assert.Equal("text of a1", (await StoredAsync("a1"))["text"]);

        Assert.Equal(1, await rag.DeleteSourceAsync("manual", tenantId: "tenant-b"));
        AssertIds(await StoredIdsAsync(), "a1");
    }

    [Fact(Timeout = Timeout)]
    public async Task WritesAndDeletesStayWithinTheMandatoryFilter()
    {
        MongoDBRetriever published = Retriever(
            MongoDBSearchMode.VectorEnn,
            static options => options.MandatoryFilter = MongoDBSearchFilter.Equal("status", "published"));
        MongoDBRetriever everything = Retriever(MongoDBSearchMode.VectorEnn);
        await everything.AddChunksAsync([Chunk("draft", metadata: new() { ["status"] = "draft" })]);
        await published.AddChunksAsync([Chunk("live", metadata: new() { ["status"] = "published" })]);

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => published.AddChunksAsync([Chunk("draft", "overwritten", metadata: new() { ["status"] = "published" })]));
        Assert.Equal("text of draft", (await StoredAsync("draft"))["text"]);

        Assert.Equal(1, await published.DeleteSourceAsync("manual"));
        AssertIds(await StoredIdsAsync(), "draft");
    }

    // Embedding models take only so many texts at once, and a failure part way must not leave half a source behind.
    [Fact(Timeout = Timeout)]
    public async Task ManyChunksAreEmbeddedInBatchesAndAllBeforeAnyIsWritten()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn, embeddings: embeddings);
        MongoDBChunk[] chunks = [.. Enumerable.Range(0, 250).Select(static index => Chunk($"c{index}"))];

        await rag.AddChunksAsync(chunks);

        Assert.Equal([100, 100, 50], embeddings.Calls.Select(static call => call.Length));
        Assert.Equal(250, await Collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));

        await Collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        embeddings.EmbeddingFactory = static text =>
            text == "text of c200" ? throw new InvalidOperationException("model down") : [0.1f, 0.1f, 0.1f];
        await Assert.ThrowsAsync<MongoDBEmbeddingException>(() => rag.AddChunksAsync(chunks));

        Assert.Empty(await StoredIdsAsync());
    }

    // Two replicas of an application that load the same documents when they start.
    [Theory(Timeout = Timeout)]
    [InlineData(null)]
    [InlineData("tenant-a")]
    public async Task TwoProcessesCanAddTheSameNewChunksAtOnce(string? tenant)
    {
        MongoDBRetriever Process() => Retriever(MongoDBSearchMode.FullText, options =>
        {
            options.TenantFieldName = tenant is null ? null : "tenant_id";
            // Without a tenant this brings the same race: a filter of more than the id.
            options.MandatoryFilter = MongoDBSearchFilter.NotEqual("status", "draft");
        });

        for (int round = 0; round < 10; round++)
        {
            int number = round;
            // Each also has some that the other does not add, after the ones that collide.
            MongoDBChunk[] Chunks(string own) =>
            [
                .. Enumerable.Range(0, 200).Select(index => Chunk($"r{number}-{index}")),
                .. Enumerable.Range(0, 5).Select(index => Chunk($"r{number}-{own}{index}")),
            ];

            await Task.WhenAll(
                Task.Run(() => Process().AddChunksAsync(Chunks("a"), tenant)),
                Task.Run(() => Process().AddChunksAsync(Chunks("b"), tenant)));
        }

        Assert.Equal(2100, await Collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [Fact(Timeout = Timeout)]
    public async Task AnIdThatAnotherTenantHasIsNamedAsTheReason()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.FullText, static options => options.TenantFieldName = "tenant_id");
        await rag.AddChunksAsync([Chunk("a")], tenantId: "tenant-a");

        MongoDBAgentFrameworkException taken = await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => rag.AddChunksAsync([Chunk("a"), Chunk("b")], tenantId: "tenant-b"));

        Assert.Contains("taken by a chunk outside", taken.Message, StringComparison.Ordinal);
        Assert.Equal("tenant-a", (await StoredAsync("a"))["tenant_id"]);
    }

    [Fact(Timeout = Timeout)]
    public async Task ReplacingASourceLeavesItsNewChunksAndNothingElseOfIt()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorEnn);
        await rag.AddChunksAsync(
            [Chunk("a", "old"), Chunk("b", "old"), new MongoDBChunk { Id = "c", SourceId = "other", Text = "kept" }]);

        await rag.ReplaceSourceAsync("manual", [Chunk("b", "new"), Chunk("d", "new")]);
        await rag.ReplaceSourceAsync("manual", [Chunk("b", "new"), Chunk("d", "new")]);

        AssertIds(await StoredIdsAsync(), "b", "c", "d");
        BsonDocument stored = await StoredAsync("b");
        Assert.Equal("new", stored["text"]);
        Assert.Equal(3, stored["embedding"].AsBsonArray.Count);
    }

    // With an index that embeds the text itself, a new document is embedded again, and paid for.
    [Fact(Timeout = Timeout)]
    public async Task AChunkThatStaysIsNotDeletedAndStoredAnew()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.FullText);
        await rag.AddChunksAsync([Chunk("a"), Chunk("b"), Chunk("c")]);
        (BsonValue A, BsonValue B) before = (await PlaceAsync("a"), await PlaceAsync("b"));

        await rag.ReplaceSourceAsync("manual", [Chunk("a"), Chunk("b", "new")]);

        Assert.Equal(before, (await PlaceAsync("a"), await PlaceAsync("b")));

        // Where the server keeps the document: another one if it was deleted in between.
        async Task<BsonValue> PlaceAsync(string id) =>
            (await Collection.Find(new BsonDocument("_id", id), new FindOptions { ShowRecordId = true }).SingleAsync())["$recordId"];
    }

    [Fact(Timeout = Timeout)]
    public async Task ASourceThatIsNotStoredYetCanBeReplaced()
    {
        await Retriever(MongoDBSearchMode.FullText).ReplaceSourceAsync("manual", [Chunk("a")]);

        AssertIds(await StoredIdsAsync(), "a");
    }

    [Fact(Timeout = Timeout)]
    public async Task ReplacingASourceStaysWithinTheTenantAndTheMandatoryFilter()
    {
        var published = new Dictionary<string, BsonValue> { ["status"] = "published" };
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.FullText, static options =>
        {
            options.TenantFieldName = "tenant_id";
            options.MandatoryFilter = MongoDBSearchFilter.Equal("status", "published");
        });
        MongoDBRetriever drafts = Retriever(MongoDBSearchMode.FullText, static options => options.TenantFieldName = "tenant_id");
        await rag.AddChunksAsync([Chunk("a-old", metadata: published)], tenantId: "tenant-a");
        await rag.AddChunksAsync([Chunk("b-old", metadata: published)], tenantId: "tenant-b");
        await drafts.AddChunksAsync([Chunk("a-draft")], tenantId: "tenant-a");

        await rag.ReplaceSourceAsync("manual", [Chunk("a-new", metadata: published)], tenantId: "tenant-a");

        AssertIds(await StoredIdsAsync(), "a-draft", "a-new", "b-old");
    }

    // What a delete and an add would lose.
    [Fact(Timeout = Timeout)]
    public async Task ASourceIsAsItWasWhenItsReplacementFails()
    {
        var embeddings = new RecordingEmbeddingGenerator();
        MongoDBRetriever rag = Retriever(
            MongoDBSearchMode.VectorEnn, static options => options.TenantFieldName = "tenant_id", embeddings);
        await rag.AddChunksAsync([Chunk("a", "old"), Chunk("b", "old")], tenantId: "tenant-a");
        await rag.AddChunksAsync([Chunk("taken", "theirs")], tenantId: "tenant-b");
        List<BsonDocument> before = await StoredDocumentsAsync();

        MongoDBAgentFrameworkException taken = await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => rag.ReplaceSourceAsync("manual", [Chunk("a", "new"), Chunk("taken", "ours")], tenantId: "tenant-a"));
        Assert.Contains("taken by a chunk outside", taken.Message, StringComparison.Ordinal);
        Assert.Equal(before, await StoredDocumentsAsync());

        embeddings.EmbeddingFactory = static _ => throw new InvalidOperationException("model down");
        await Assert.ThrowsAsync<MongoDBEmbeddingException>(
            () => rag.ReplaceSourceAsync("manual", [Chunk("a", "new")], tenantId: "tenant-a"));
        Assert.Equal(before, await StoredDocumentsAsync());
    }

    // Two replicas during a deployment, one with the old documents and one with the new.
    [Fact(Timeout = Timeout)]
    public async Task OfTwoReplacementsAtOnceOneWinsWhole()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.FullText);
        for (int round = 0; round < 20; round++)
        {
            await rag.ReplaceSourceAsync("manual", [Chunk("1", "v0"), Chunk("2", "v0"), Chunk("3", "v0")]);

            await Task.WhenAll(
                Task.Run(() => rag.ReplaceSourceAsync("manual", [Chunk("1", "v1"), Chunk("4", "v1")])),
                Task.Run(() => rag.ReplaceSourceAsync("manual", [Chunk("2", "v2"), Chunk("3", "v2"), Chunk("5", "v2")])));

            string stored = string.Join(
                ",", (await StoredDocumentsAsync()).Select(static document => $"{document["_id"]}:{document["text"]}"));
            Assert.Contains(stored, new[] { "1:v1,4:v1", "2:v2,3:v2,5:v2" });
        }
    }

    // The server writes nothing for a chunk that is replaced by itself, so such a write keeps nobody else out.
    [Fact(Timeout = Timeout)]
    public async Task OfTwoReplacementsAtOnceOneWinsWholeAlsoWhenMostChunksStayAsTheyAre()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.FullText);
        for (int round = 0; round < 20; round++)
        {
            await rag.ReplaceSourceAsync("manual", [Chunk("1", "same"), Chunk("2", "same")]);

            await Task.WhenAll(
                Task.Run(() => rag.ReplaceSourceAsync("manual", [Chunk("1", "same"), Chunk("2", "same"), Chunk("3", "v1")])),
                Task.Run(() => rag.ReplaceSourceAsync("manual", [Chunk("1", "same"), Chunk("2", "same"), Chunk("4", "v2")])));
            Assert.Contains(string.Join(",", await StoredIdsAsync()), new[] { "1,2,3", "1,2,4" });

            await rag.ReplaceSourceAsync("manual", [Chunk("1", "same"), Chunk("2", "same")]);
            await Task.WhenAll(
                Task.Run(() => rag.ReplaceSourceAsync("manual", [Chunk("1", "same")])),
                Task.Run(() => rag.ReplaceSourceAsync("manual", [Chunk("1", "changed"), Chunk("2", "same")])));
            string stored = string.Join(
                ",", (await StoredDocumentsAsync()).Select(static document => $"{document["_id"]}:{document["text"]}"));
            Assert.Contains(stored, new[] { "1:same", "1:changed,2:same" });
            Assert.All(await StoredDocumentsAsync(), static document => Assert.Equal(["_id", "text", "source"], document.Names));
        }
    }

    // Before MongoDB 7.1 a sharded collection refuses to change one document without its shard key or its _id.
    [Fact(Timeout = Timeout)]
    public async Task AReplacementChangesSingleChunksByTheirId()
    {
        await Retriever(MongoDBSearchMode.FullText).AddChunksAsync([Chunk("b"), Chunk("a")]);
        BsonDocument? filter = null;
        FaultInjector injector = FaultInjector.Over(Collection).OnCall("UpdateOneAsync", 1, arguments =>
        {
            filter = arguments.OfType<FilterDefinition<BsonDocument>>().Single().Render(new(
                Collection.DocumentSerializer, Collection.Settings.SerializerRegistry));
            return Task.CompletedTask;
        });
        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.FullText }, collection: injector.Collection);

        await rag.ReplaceSourceAsync("manual", [Chunk("a")]);

        Assert.Equal("a", filter?["_id"]);
        Assert.DoesNotContain(injector.Calls, static call => call.StartsWith("FindOneAnd", StringComparison.Ordinal));
        Assert.Equal(["_id", "text", "source"], Assert.Single(await StoredDocumentsAsync()).Names);
    }

    // With "local", two replacements at once can both win on a sharded cluster: each shard shows its chunks as of another moment.
    [Fact(Timeout = Timeout)]
    public async Task AReplacementReadsTheWholeSourceAsOfOneMoment()
    {
        var recorder = new CommandRecorder { DatabaseName = Collection.Database.DatabaseNamespace.DatabaseName };
        using MongoClient client = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.FullText },
            collection: client.GetDatabase(recorder.DatabaseName)
                .GetCollection<BsonDocument>(Collection.CollectionNamespace.CollectionName));

        await rag.ReplaceSourceAsync("manual", [Chunk("a")]);

        BsonDocument first = Assert.Single(recorder.Documents, static command => command.Contains("startTransaction"));
        Assert.Equal("snapshot", first["readConcern"]["level"]);
    }

    [Fact(Timeout = Timeout)]
    [FreshDatabase("It needs a collection that does not exist.")]
    public async Task ASourceCanBeReplacedInACollectionThatDoesNotExistYet()
    {
        IMongoCollection<BsonDocument> missing = Collection.Database.GetCollection<BsonDocument>("not_created_yet");
        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.FullText }, collection: missing);

        await rag.ReplaceSourceAsync("manual", [Chunk("a")]);

        Assert.Equal(1, await missing.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    [Fact(Timeout = Timeout)]
    public async Task TwoProcessesCanReplaceTheSameNewSourceAtOnce()
    {
        MongoDBRetriever Process() => Retriever(
            MongoDBSearchMode.FullText, static options => options.TenantFieldName = "tenant_id");

        for (int round = 0; round < 10; round++)
        {
            int number = round;
            MongoDBChunk[] chunks =
                [.. Enumerable.Range(0, 50).Select(index => Chunk($"r{number}-{index}") with { SourceId = $"s{number}" })];

            await Task.WhenAll(
                Task.Run(() => Process().ReplaceSourceAsync($"s{number}", chunks, "tenant-a")),
                Task.Run(() => Process().ReplaceSourceAsync($"s{number}", chunks, "tenant-a")));
        }

        Assert.Equal(500, await Collection.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
    }

    // The strict client cannot kill its session, so there only the abort helps.
    [Theory(Timeout = Timeout)]
    [InlineData(false)]
    [InlineData(true)]
    [FreshDatabase("A cancelled replacement that is not aborted would block the next test's reset.")]
    public async Task ACancelledReplacementChangesNothingAndHoldsNothingUp(bool strictApi)
    {
        // Its own client: the next call would otherwise reuse its server session, which ends what it left open.
        using MongoClient interrupted = RecordingClients.Unshared(strictApi);
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.FullText);
        await rag.AddChunksAsync([Chunk("a", "old"), Chunk("b", "old")]);
        List<BsonDocument> before = await StoredDocumentsAsync();
        using var cancellation = new CancellationTokenSource();
        // The delete has been done in the transaction by then.
        IMongoCollection<BsonDocument> same = interrupted
            .GetDatabase(Collection.Database.DatabaseNamespace.DatabaseName)
            .GetCollection<BsonDocument>(Collection.CollectionNamespace.CollectionName);
        FaultInjector injector = FaultInjector.Over(same).OnCall("BulkWriteAsync", 1, () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        });
        MongoDBRetriever cancelled = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.FullText }, collection: injector.Collection);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelled.ReplaceSourceAsync("manual", [Chunk("a", "new")], cancellationToken: cancellation.Token));
        Assert.Equal(before, await StoredDocumentsAsync());

        // The server itself would end a transaction that was left open after a minute.
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await rag.ReplaceSourceAsync("manual", [Chunk("a", "newer")], cancellationToken: soon.Token);
        Assert.Equal("newer", Assert.Single(await StoredDocumentsAsync())["text"]);
    }

    [Fact(Timeout = Timeout)]
    public async Task ReplacingASourceOnAServerWithoutTransactionsSaysWhatIsMissing()
    {
        Assert.SkipWhen(
            MongoTestEnvironment.IsExternalDeployment,
            "A standalone mongod can't be created when MONGODB_URI points at an existing deployment");
        using var client = new MongoClient(await StandaloneMongoFixture.GetUriAsync());
        string databaseName = MongoTestEnvironment.CreateDatabaseName("rag_standalone_replace");
        try
        {
            IMongoCollection<BsonDocument> standalone = client.GetDatabase(databaseName).GetCollection<BsonDocument>("chunks");
            MongoDBRetriever rag = CreateProvider(
                new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.FullText }, collection: standalone);
            await rag.AddChunksAsync([Chunk("a", "old")]);

            MongoDBCapabilityException missing = await Assert.ThrowsAsync<MongoDBCapabilityException>(
                () => rag.ReplaceSourceAsync("manual", [Chunk("b", "new")]));

            Assert.Contains("replica set", missing.Message, StringComparison.Ordinal);
            Assert.Equal("a", (await standalone.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync())["_id"]);
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName);
        }
    }

    // The README's quickstart, on a database that has nothing in it.
    [Fact(Timeout = Timeout)]
    [FreshDatabase("It creates and waits for a vector search index.")]
    public async Task AnAgentAnswersFromChunksAddedToACollectionTheRetrieverSetUp()
    {
        MongoDBRetriever rag = Retriever(MongoDBSearchMode.VectorAnn);
        await rag.EnsureIndexesAsync();
        await rag.AddChunksAsync(
        [
            new MongoDBChunk
            {
                Id = "returns#1",
                SourceId = "returns",
                SourceName = "Returns policy",
                SourceUrl = "https://example.com/returns",
                Text = "You can return anything within 30 days.",
            },
        ]);
        await RAGSearchHelpers.SearchUntilCountAsync(rag, "returns", 1, Deadline);
        var model = new RecordingChatClient("30 days");
        ChatClientAgent agent = new(
            model, new ChatClientAgentOptions { AIContextProviders = [rag.CreateTextSearchProvider()] });

        await agent.RunAsync("How long do I have to return something?");

        Assert.Contains(
            Assert.Single(model.Requests),
            static message => message.Text.Contains("within 30 days", StringComparison.Ordinal) &&
                message.Text.Contains("https://example.com/returns", StringComparison.Ordinal));
    }

    // What AddChunksAsync accepts has to be what a search would then find.
    [Fact(Timeout = Timeout)]
    public async Task TheCheckOfTheMandatoryFilterAgreesWithTheServer()
    {
        var date = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var owner = new ObjectId("65a1b2c3d4e5f60718293a4b");
        var batch = new Guid("5f0c1f0e-5b7c-4a0a-9d43-0a9b4a8b2b11");
        BsonValue[] values =
        [
            "a", "b", "A", "", 1, 2L, 1.0, 2.5, true, false, BsonNull.Value, date.UtcDateTime, owner,
            new BsonBinaryData(batch, GuidRepresentation.Standard), new BsonArray { "a", "c" }, new BsonArray(),
            new BsonArray { 1, 5 }, new BsonArray { 0, 3 }, new BsonDocument("x", "a"),
            new BsonArray { new BsonDocument("x", "a"), new BsonDocument("x", "b") },
        ];
        BsonDocument[] documents =
        [
            new("_id", "missing"),
            .. values.Select(static (value, index) => new BsonDocument { { "_id", $"v{index}" }, { "f", value } }),
        ];
        await Collection.InsertManyAsync(documents);
        MongoDBSearchFilter[] filters =
        [
            MongoDBSearchFilter.Equal("f", "a"),
            MongoDBSearchFilter.NotEqual("f", "a"),
            MongoDBSearchFilter.Equal("f", 1),
            MongoDBSearchFilter.NotEqual("f", 2),
            MongoDBSearchFilter.Equal("f", true),
            MongoDBSearchFilter.Equal("f", date),
            MongoDBSearchFilter.Equal("f", owner),
            MongoDBSearchFilter.Equal("f", batch),
            MongoDBSearchFilter.In("f", ["b", "c"]),
            MongoDBSearchFilter.NotIn("f", ["b", "c"]),
            MongoDBSearchFilter.Range("f", 1.0, 2.0),
            MongoDBSearchFilter.Range("f", 1.0, null, minimumInclusive: false),
            MongoDBSearchFilter.Range("f", null, 2.0, maximumInclusive: false),
            MongoDBSearchFilter.Range("f", date.AddDays(-1), null),
            MongoDBSearchFilter.Equal("f.x", "a"),
            MongoDBSearchFilter.NotEqual("f.x", "b"),
            MongoDBSearchFilter.Or(MongoDBSearchFilter.Equal("f", "a"), MongoDBSearchFilter.Range("f", 2.0, null)),
            MongoDBSearchFilter.And(MongoDBSearchFilter.NotEqual("f", "a"), MongoDBSearchFilter.NotEqual("f", 1)),
        ];

        var disagreements = new List<string>();
        foreach (MongoDBSearchFilter filter in filters)
        {
            BsonDocument match = RAGFilterTranslator.TranslateVectorFilter(filter)!;
            HashSet<string> found =
                [.. (await Collection.Find(match).ToListAsync()).Select(static document => document["_id"].AsString)];
            disagreements.AddRange(documents
                .Where(document => RAGFilterMatcher.Matches(document, filter) != found.Contains(document["_id"].AsString))
                .Select(document => $"{match.ToJson()} on {document.ToJson()}"));
        }

        Assert.Empty(disagreements);
    }

    [Theory(Timeout = Timeout)]
    [InlineData("add", "BulkWriteAsync")]
    [InlineData("replace", "BulkWriteAsync")]
    [InlineData("delete", "DeleteManyAsync")]
    [FreshDatabase("A replacement that is not aborted would block the next test's reset.")]
    public async Task AWriteStopsAtThePersistenceDeadline(string write, string call)
    {
        await Retriever(MongoDBSearchMode.FullText).AddChunksAsync([Chunk("a", "old"), Chunk("b", "old")]);
        List<BsonDocument> before = await StoredDocumentsAsync();
        var clock = new FakeTimeProvider();
        FaultInjector injector = FaultInjector.Over(Collection).Hang(call, 1);
        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.FullText, PersistenceTimeout = Deadline },
            collection: injector.Collection,
            clock: clock);

        Task writing = write switch
        {
            "add" => rag.AddChunksAsync([Chunk("a", "new")]),
            "replace" => rag.ReplaceSourceAsync("manual", [Chunk("a", "new")]),
            _ => rag.DeleteSourceAsync("manual"),
        };
        await injector.WaitUntilReachedAsync(call, 1, writing);
        clock.Advance(Deadline + TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => HangGuard.WaitAsync(writing, "the write to stop"));
        Assert.Equal(before, await StoredDocumentsAsync());

        // Nothing is left open that the next write would wait for.
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await rag.ReplaceSourceAsync("manual", [Chunk("a", "newer")], cancellationToken: soon.Token);
        Assert.Equal("newer", Assert.Single(await StoredDocumentsAsync())["text"]);
    }

    [Theory(Timeout = Timeout)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmbeddingModelThatHangsStopsAtThePersistenceDeadline(bool replace)
    {
        var clock = new FakeTimeProvider();
        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorEnn, PersistenceTimeout = Deadline },
            new RecordingEmbeddingGenerator { Delay = TimeSpan.FromMinutes(5), Clock = clock },
            clock: clock);

        // The model is all that is waited for, so the clock can run.
        await Assert.ThrowsAsync<MongoDBTimeoutException>(() => clock.RunAsync(
            () => replace ? rag.ReplaceSourceAsync("manual", [Chunk("a")]) : rag.AddChunksAsync([Chunk("a")])));

        Assert.Empty(await StoredIdsAsync());
    }

    // A large document takes longer than any one request to the model should.
    [Theory(Timeout = Timeout)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachBatchAndTheWriteHaveTheWholeDeadline(bool replace)
    {
        var clock = new FakeTimeProvider();
        var embeddings = new RecordingEmbeddingGenerator
        {
            EmbeddingFactory = text =>
            {
                if (text is "text of c0" or "text of c100" or "text of c200")
                {
                    clock.Advance(Deadline - TimeSpan.FromSeconds(1));
                }

                return [0.1f, 0.1f, 0.1f];
            },
        };
        FaultInjector injector = FaultInjector.Over(Collection).OnCall("BulkWriteAsync", 1, () =>
        {
            clock.Advance(Deadline - TimeSpan.FromSeconds(1));
            return Task.CompletedTask;
        });
        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorEnn, PersistenceTimeout = Deadline },
            embeddings,
            injector.Collection,
            clock);
        MongoDBChunk[] chunks = [.. Enumerable.Range(0, 250).Select(static index => Chunk($"c{index}"))];

        await (replace ? rag.ReplaceSourceAsync("manual", chunks) : rag.AddChunksAsync(chunks));

        Assert.Equal(250, (await StoredIdsAsync()).Length);
    }

    [Fact(Timeout = Timeout)]
    public async Task ManyChunksAreStoredInBatchesThatEachHaveTheWholeDeadline()
    {
        var clock = new FakeTimeProvider();
        FaultInjector injector = FaultInjector.Over(Collection);
        foreach (int call in new[] { 1, 2, 3 })
        {
            injector.OnCall("BulkWriteAsync", call, () =>
            {
                clock.Advance(Deadline - TimeSpan.FromSeconds(1));
                return Task.CompletedTask;
            });
        }

        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.FullText, PersistenceTimeout = Deadline },
            collection: injector.Collection,
            clock: clock);

        await rag.AddChunksAsync(Enumerable.Range(0, 2500).Select(static index => Chunk($"c{index}")));

        Assert.Equal(3, injector.CallCount("BulkWriteAsync"));
        Assert.Equal(2500, (await StoredIdsAsync()).Length);
    }

    // A collection can compare strings without regard to case; a tenant is not that.
    [Fact(Timeout = Timeout)]
    [FreshDatabase("It creates a collection with a collation.")]
    public async Task WritesAndDeletesCompareExactlyWhateverTheCollectionsCollation()
    {
        await Db.Database.CreateCollectionAsync(
            "caseless", new CreateCollectionOptions { Collation = new Collation("en", strength: CollationStrength.Secondary) });
        IMongoCollection<BsonDocument> caseless = Db.Database.GetCollection<BsonDocument>("caseless");
        MongoDBRetriever rag = CreateProvider(
            new MongoDBRetrieverOptions { SearchMode = MongoDBSearchMode.VectorEnn, TenantFieldName = "tenant_id" },
            collection: caseless);
        await rag.AddChunksAsync([Chunk("a1")], tenantId: "acme");

        Assert.Equal(0, await rag.DeleteSourceAsync("manual", tenantId: "ACME"));
        Assert.Equal(0, await rag.DeleteSourceAsync("MANUAL", tenantId: "acme"));
        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => rag.AddChunksAsync([Chunk("a1", "taken over")], tenantId: "ACME"));

        BsonDocument stored = await caseless.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync();
        Assert.Equal("text of a1", stored["text"]);
    }

    private static void AssertIds(string[] actual, params string[] expected) => Assert.Equal(expected, actual);

    private static MongoDBChunk Chunk(
        string id, string? text = null, string? name = null, Dictionary<string, BsonValue>? metadata = null) =>
        new() { Id = id, SourceId = "manual", Text = text ?? $"text of {id}", SourceName = name, Metadata = metadata };

    private MongoDBRetriever Retriever(
        MongoDBSearchMode mode,
        Action<MongoDBRetrieverOptions>? configure = null,
        RecordingEmbeddingGenerator? embeddings = null)
    {
        var options = new MongoDBRetrieverOptions { SearchMode = mode, MaxResults = 10 };
        configure?.Invoke(options);
        return CreateProvider(options, embeddings);
    }

    private async Task<BsonDocument> StoredAsync(string id) =>
        await Collection.Find(new BsonDocument("_id", id)).SingleAsync();

    private async Task<List<BsonDocument>> StoredDocumentsAsync() =>
        await Collection.Find(FilterDefinition<BsonDocument>.Empty).SortBy(static document => document["_id"]).ToListAsync();

    private async Task<string[]> StoredIdsAsync() =>
        [.. (await Collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync())
            .Select(static document => document["_id"].AsString)
            .Order(StringComparer.Ordinal)];
}
