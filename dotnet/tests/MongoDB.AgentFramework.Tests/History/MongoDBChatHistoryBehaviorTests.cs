using Microsoft.Extensions.AI;
using Microsoft.Agents.AI;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.History;

[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryBehaviorTests : HistoryRealServerTestBase
{
    [Fact]
    public async Task MessagesRoundTripLosslesslyInDeterministicOrder()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        var messages = new[]
        {
            new ChatMessage(
                ChatRole.User,
                [
                    new TextContent("show weather"),
                    new UriContent("https://example.invalid/radar.png", "image/png")
                    {
                        AdditionalProperties = new AdditionalPropertiesDictionary
                        {
                            ["content-extra"] = new Dictionary<string, object?> { ["nested"] = true },
                        },
                    },
                ])
            {
                AuthorName = "Ada",
                MessageId = "message-user",
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["trace"] = new Dictionary<string, object?> { ["attempt"] = 2 },
                    ["unknown_future_property"] = "preserve-me",
                },
            },
            new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent("call-1", "weather", new Dictionary<string, object?> { ["city"] = "London" })])
            {
                MessageId = "message-call",
            },
            new ChatMessage(
                ChatRole.Tool,
                [new FunctionResultContent("call-1", new Dictionary<string, object> { ["temperature"] = 19 })])
            {
                MessageId = "message-result",
            },
        };

        await provider.SaveMessagesAsync(new("session"), messages);
        IReadOnlyList<ChatMessage> restored = await provider.GetMessagesAsync(new("session"));

        Assert.Equal(["message-user", "message-call", "message-result"], restored.Select(m => m.MessageId));
        Assert.IsType<FunctionCallContent>(restored[1].Contents.Single());
        Assert.IsType<FunctionResultContent>(restored[2].Contents.Single());
        Assert.Equal(
            "preserve-me",
            restored[0].AdditionalProperties!["unknown_future_property"]?.ToString());
        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal([1L, 2L, 3L], stored.Select(d => d["sequence"].AsInt64));
        Assert.All(stored, document =>
        {
            Assert.Equal(MongoDBChatHistoryProvider.SchemaVersion, document["schema_version"]);
            Assert.False(document.Contains("framework_version"));
            Assert.IsType<BsonDocument>(document["message"]);
        });
    }

    [Fact]
    public async Task PublicFrameworkContentTypesRemainGroupedAndPolymorphic()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        var approvedCall = new FunctionCallContent("approval-call", "remove", null);
        AIContent[] contents =
        [
            new TextContent("text"),
            new TextReasoningContent("reasoning"),
            new DataContent("data:text/plain;base64,dGVzdA==", "text/plain"),
            new UriContent("https://example.invalid/file", "text/plain"),
            new ErrorContent("error"),
            new FunctionCallContent("call", "tool", null),
            new FunctionResultContent("call", new Dictionary<string, object?> { ["ok"] = true }),
            new UsageContent(),
            new HostedFileContent("file-id"),
            new HostedVectorStoreContent("store-id"),
            new CodeInterpreterToolCallContent("code-call"),
            new CodeInterpreterToolResultContent("code-call"),
            new ImageGenerationToolCallContent("image-call"),
            new ImageGenerationToolResultContent("image-call"),
            new McpServerToolCallContent("mcp-call", "server", "tool"),
            new McpServerToolResultContent("mcp-call"),
            new WebSearchToolCallContent("search-call"),
            new WebSearchToolResultContent("search-call"),
            new ToolApprovalRequestContent("approval", approvedCall),
            new ToolApprovalResponseContent("approval", true, approvedCall),
        ];
        var message = new ChatMessage(ChatRole.Assistant, contents)
        {
            MessageId = "all-content",
        };

        await provider.SaveMessagesAsync(new("session"), [message]);
        ChatMessage restored = Assert.Single(await provider.GetMessagesAsync(new("session")));

        Assert.Equal(
            contents.Select(content => content.GetType()),
            restored.Contents.Select(content => content.GetType()));
        Assert.Equal(contents.Length, restored.Contents.Count);
    }

    [Fact]
    public async Task LatestNIsScopedInMongoThenReturnedChronologically()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBChatHistoryProvider provider = CreateProvider(
            RecordingCollection(recording),
            Options().With(o => o.MaxMessages = 2));
        await provider.SaveMessagesAsync(
            new("session"),
            Enumerable.Range(0, 3).Select(index =>
                new ChatMessage(ChatRole.User, index.ToString()) { MessageId = $"m-{index}" }));
        recorder.Clear();

        IReadOnlyList<ChatMessage> messages = await provider.GetMessagesAsync(new("session"));

        Assert.Equal(["m-1", "m-2"], messages.Select(m => m.MessageId));
        // The latest-N cut happens on the server: the load is one find, newest first, limited to MaxMessages.
        BsonDocument find = Assert.Single(recorder.Documents);
        Assert.Equal("find", find.GetElement(0).Name);
        Assert.Equal(new BsonDocument("sequence", -1), find["sort"]);
        Assert.Equal(2, find["limit"].ToInt32());
        Assert.Equal("app", find["filter"]["application_id"]);
        Assert.Equal("agent", find["filter"]["agent_id"]);
        Assert.Equal("session", find["filter"]["session_id"]);
    }

    [Fact]
    public async Task TenantlessScopeCannotReadOrClearTenantScopedDocuments()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider tenantless = CreateProvider();
        MongoDBChatHistoryProvider tenant = CreateProvider();
        var inTenant = new MongoDBSessionIdentity("session", tenantId: "tenant-a");
        await tenantless.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "tenantless") { MessageId = "tenantless" }]);
        await tenant.SaveMessagesAsync(
            inTenant,
            [new ChatMessage(ChatRole.User, "tenant") { MessageId = "tenant" }]);

        Assert.Equal(
            ["tenantless"],
            (await tenantless.GetMessagesAsync(new("session"))).Select(message => message.MessageId));
        List<BsonDocument> stored = await AllDocumentsAsync();
        BsonDocument tenantlessDocument =
            stored.Single(document => document["_kind"] == "message" && document["message_id"] == "tenantless");
        Assert.True(tenantlessDocument["tenant_id"].IsBsonNull);
        Assert.True(tenantlessDocument["user_id"].IsBsonNull);
        Assert.NotEqual(
            tenantlessDocument["scope_discriminator"],
            stored.Single(document => document["_kind"] == "message" && document["message_id"] == "tenant")[
                "scope_discriminator"]);

        Assert.Equal(1, await tenantless.ClearMessagesAsync(new("session")));
        Assert.Equal(
            ["tenant"],
            (await tenant.GetMessagesAsync(inTenant)).Select(message => message.MessageId));
    }

    [Fact]
    public async Task AgeAndRetentionAreAppliedServerSideAndToStoredEnvelope()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBChatHistoryProvider provider = CreateProvider(
            RecordingCollection(recording),
            Options().With(o =>
            {
                o.MaxAge = TimeSpan.FromDays(7);
                o.Retention = TimeSpan.FromDays(30);
            }));
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "retained") { MessageId = "retained" }]);
        recorder.Clear();

        await provider.GetMessagesAsync(new("session"));

        BsonDocument document = Assert.Single(await MessageDocumentsAsync());
        Assert.True(document.Contains("expires_at"));
        BsonDocument find = Assert.Single(recorder.Documents);
        Assert.True(find["filter"]["created_at"].AsBsonDocument.Contains("$gte"));
    }

    [Fact]
    public async Task StableBatchRetryIsIdempotent()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        ChatMessage[] messages =
        [
            new(ChatRole.User, "same") { MessageId = "stable-1" },
            new(ChatRole.Assistant, "response") { MessageId = "stable-2" },
        ];

        await provider.SaveMessagesAsync(new("session"), messages);
        await provider.SaveMessagesAsync(new("session"), messages);

        Assert.Equal(2, (await MessageDocumentsAsync()).Count);
    }

    [Fact]
    public async Task FailedBatchIsAtomicAndWhenRetriedAfterALaterBatchIsOrderedAfterIt()
    {
        await PrepareAsync();
        // The insert reaches the server inside the transaction and then fails, so only the rollback removes it.
        var injector = FaultInjector.Over(Collection).FailAfter("InsertManyAsync", 1, OfflineException());
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        ChatMessage[] firstBatch =
        [
            new(ChatRole.User, "a") { MessageId = "a" },
            new(ChatRole.Assistant, "b") { MessageId = "b" },
        ];

        MongoDBUnavailableException failure = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => provider.SaveMessagesAsync(new("session"), firstBatch));
        Assert.IsType<MongoConnectionException>(failure.InnerException);
        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        Assert.Empty(await MessageDocumentsAsync());
        Assert.DoesNotContain(await AllDocumentsAsync(), document => document["_kind"] == "sequence");
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "later") { MessageId = "later" }]);
        await provider.SaveMessagesAsync(new("session"), firstBatch);

        Assert.Equal(
            new Dictionary<string, long>
            {
                ["later"] = 1,
                ["a"] = 2,
                ["b"] = 3,
            },
            (await MessageDocumentsAsync()).ToDictionary(
                document => document["message_id"].AsString,
                document => document["sequence"].AsInt64));
        Assert.Equal(
            ["later", "a", "b"],
            (await provider.GetMessagesAsync(new("session"))).Select(message => message.MessageId));
        Assert.DoesNotContain(
            await AllDocumentsAsync(),
            document => document["_kind"] == "reservation");
    }

    [Fact]
    public async Task SeparateIdenticalSuccessfulTurnsReceiveDistinctIds()
    {
        await PrepareAsync();
        var injector = FaultInjector.Over(Collection);
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "same")]);
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "same")]);

        Assert.Equal(2, injector.CallCount("InsertManyAsync"));
        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.NotEqual(stored[0]["stable_message_id"], stored[1]["stable_message_id"]);
    }

    [Fact]
    public async Task ConcurrentIdenticalFrameworkAttemptsUseDistinctIds()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        var session = new TestSession();

        // No barrier: both make several real round trips, so the second attempt always starts while the first is in
        // flight. The two transactions conflict on the counter for real; the driver retries the loser.
        await Task.WhenAll(
            provider.InvokedAsync(Invoked(session, "same"), default).AsTask(),
            provider.InvokedAsync(Invoked(session, "same"), default).AsTask());

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.NotEqual(stored[0]["stable_message_id"], stored[1]["stable_message_id"]);
    }

    [Fact]
    public async Task ACompatibleDuplicateKeyRaceConvergesAndALaterIdenticalSaveIsStoredAgain()
    {
        await PrepareAsync();
        var raced = new List<BsonDocument>();
        // Another writer stores, outside the transaction, exactly the documents this save is about to insert.
        var injector = FaultInjector.Over(Collection).OnCall("InsertManyAsync", 1, async args =>
        {
            BsonDocument[] copies = Pending(args);
            raced.AddRange(copies);
            await Collection.InsertManyAsync(copies);
        });
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "same")]);

        // The server first reports a write conflict (the competing insert committed after the
        // transaction's snapshot), so the driver runs the transaction again; that insert is the duplicate key, and the
        // read after it finds the batch stored.
        Assert.Equal(
            ["FindOneAndUpdateAsync", "InsertManyAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync"],
            injector.Calls);
        string convergedId = Assert.Single(raced)["stable_message_id"].AsString;
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "same")]);

        List<BsonDocument> stored = await MessageDocumentsAsync();
        Assert.Equal(2, stored.Count);
        Assert.Equal(convergedId, stored[0]["stable_message_id"].AsString);
        Assert.NotEqual(convergedId, stored[1]["stable_message_id"].AsString);
    }

    [Fact]
    public async Task AnIncompatibleDuplicateKeyRaceOnAMessageIdFails()
    {
        await PrepareAsync();
        // Another writer stores, outside the transaction, a document with the same identity and a different payload.
        var injector = FaultInjector.Over(Collection).OnCall("InsertManyAsync", 1, async args =>
        {
            BsonDocument[] copies = Pending(args);
            copies[0]["message"] = new BsonDocument("role", "assistant");
            await Collection.InsertManyAsync(copies);
        });
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);

        MongoDBPersistenceException failure = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.SaveMessagesAsync(
                new("session"),
                [new ChatMessage(ChatRole.User, "same") { MessageId = "m-1" }]));

        // As in the compatible race, a write conflict first, then the duplicate key and the read that finds it.
        Assert.Equal(
            ["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindOneAndUpdateAsync", "InsertManyAsync", "FindAsync"],
            injector.Calls);
        Assert.Contains("incompatible stored data", failure.Message, StringComparison.Ordinal);
        Assert.Single(await MessageDocumentsAsync());
    }

    [Fact]
    public async Task ClearDeletesOnlyAuthorizedMessagesAndSequence()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "delete") { MessageId = "delete-me" }]);
        await Collection.InsertOneAsync(
            new BsonDocument
            {
                { "_id", "other" },
                { "_kind", "message" },
                { "application_id", "other-app" },
                { "agent_id", "agent" },
                { "session_id", "session" },
            });

        long count = await provider.ClearMessagesAsync(new("session"));

        Assert.Equal(1, count);
        BsonDocument remaining = Assert.Single(await AllDocumentsAsync());
        Assert.Equal("other", remaining["_id"]);
    }

    // An envelope field with an unknown value, the right value as another BSON number type (mongosh writes a plain 3 as a
    // double), or no value at all fails as a mapping error, not as a raw InvalidCastException.
    [Theory]
    [InlineData("schema_version", "unknown")]
    [InlineData("schema_version", "double")]
    [InlineData("schema_version", "int64")]
    [InlineData("schema_version", "missing")]
    [InlineData("message", "missing")]
    public async Task AnUnreadableEnvelopeIsAMappingFailure(string field, string stored)
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "hello") { MessageId = "m-1" }]);
        BsonValue current = Assert.Single(await MessageDocumentsAsync())[field];
        await UpdateStoredMessageAsync(
            stored switch
            {
                "unknown" => Builders<BsonDocument>.Update.Set(field, 99),
                "double" => Builders<BsonDocument>.Update.Set(field, new BsonDouble(current.AsInt32)),
                "int64" => Builders<BsonDocument>.Update.Set(field, new BsonInt64(current.AsInt32)),
                _ => Builders<BsonDocument>.Update.Unset(field),
            });
        BsonDocument document = Assert.Single(await MessageDocumentsAsync());
        Assert.Equal(
            stored switch
            {
                "unknown" => (BsonType?)BsonType.Int32,
                "double" => BsonType.Double,
                "int64" => BsonType.Int64,
                _ => null,
            },
            document.TryGetValue(field, out BsonValue value) ? value.BsonType : null);

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync(new("session")));

        Assert.Contains(field == "message" ? "payload is invalid" : "schema_version", exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    [FreshDatabase("It asserts the collection has no indexes before it provisions them.")]
    public async Task RegularIndexesAreProvisionedOnlyExplicitly()
    {
        MongoDBChatHistoryProvider provider = CreateProvider(
            options: Options().With(o => o.Retention = TimeSpan.FromDays(30)));
        Assert.Empty(await IndexesAsync());

        await provider.EnsureIndexesAsync();

        Dictionary<string, BsonDocument> indexes = (await IndexesAsync()).ToDictionary(index => index["name"].AsString);
        Assert.Equal(
            ["history_expiration_ttl", "history_scoped_message_unique", "history_scoped_sequence"],
            indexes.Keys.Order(StringComparer.Ordinal));
        Assert.True(indexes["history_scoped_message_unique"]["unique"].ToBoolean());
        Assert.Equal(0, indexes["history_expiration_ttl"]["expireAfterSeconds"].ToDouble());
        // Messages and their session's counter.
        Assert.False(indexes["history_expiration_ttl"]["partialFilterExpression"].AsBsonDocument.Contains("_kind"));
        await provider.ValidateIndexesAsync();
    }

    // The counter carries the user's ids, so it must not outlive the messages it numbered.
    [Fact]
    public async Task TheSequenceCounterExpiresWithTheLastMessage()
    {
        MongoDBChatHistoryProvider provider = CreateProvider(options: Options().With(o => o.Retention = TimeSpan.FromDays(30)));

        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "one")]);
        await Task.Delay(20);
        await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "two")]);

        List<BsonDocument> stored = await AllDocumentsAsync();
        Assert.Equal(
            stored.Where(static d => d["_kind"] == "message").Max(static d => d["expires_at"].ToUniversalTime()),
            stored.Single(static d => d["_kind"] == "sequence")["expires_at"].ToUniversalTime());
    }

    // A counter that went while messages it numbered stayed would give new messages the old numbers again.
    [Theory]
    [InlineData(null, 30)]
    [InlineData(30, null)]
    [InlineData(null, null)]
    public async Task TheSequenceCounterStaysWhileAMessageNeverExpires(int? firstDays, int? thenDays)
    {
        foreach (int? days in new[] { firstDays, thenDays })
        {
            MongoDBChatHistoryProvider provider = CreateProvider(
                options: Options().With(o => o.Retention = days is { } value ? TimeSpan.FromDays(value) : null));
            await provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "hi")]);
        }

        Assert.False((await AllDocumentsAsync()).Single(static d => d["_kind"] == "sequence").Contains("expires_at"));
    }

    [Fact]
    [FreshDatabase("It replaces the provider's indexes with wrong definitions.")]
    public async Task IndexValidationRejectsUniqueAndPartialFilterMismatches()
    {
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.EnsureIndexesAsync();
        await Db.ReplaceIndexAsync(
            CollectionName,
            Index("history_scoped_message_unique", new BsonDocument("wrong", 1), unique: true, HistoryPartialFilter()));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        await Db.ReplaceIndexAsync(
            CollectionName,
            Index("history_scoped_message_unique", ScopedKeys("stable_message_id"), unique: false, HistoryPartialFilter()));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        await Db.ReplaceIndexAsync(
            CollectionName,
            Index("history_scoped_message_unique", ScopedKeys("stable_message_id"), unique: true, HistoryPartialFilter()));
        await Db.ReplaceIndexAsync(
            CollectionName,
            Index("history_scoped_sequence", ScopedKeys("sequence"), unique: true, new BsonDocument("_kind", "wrong")));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());
    }

    [Fact]
    [FreshDatabase("It replaces the TTL index with wrong definitions.")]
    public async Task IndexValidationRejectsCompleteTtlDefinitionMismatches()
    {
        MongoDBChatHistoryProvider provider = CreateProvider(
            options: Options().With(o => o.Retention = TimeSpan.FromDays(1)));
        await provider.EnsureIndexesAsync();
        await Db.ReplaceIndexAsync(
            CollectionName,
            Index("history_expiration_ttl", new BsonDocument("expires_at", 1), unique: true, HistoryPartialFilter(), TimeSpan.Zero));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        await Db.ReplaceIndexAsync(
            CollectionName,
            Index("history_expiration_ttl", new BsonDocument("expires_at", 1), unique: false, new BsonDocument("_kind", "wrong"), TimeSpan.Zero));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        await Db.ReplaceIndexAsync(
            CollectionName,
            Index("history_expiration_ttl", new BsonDocument("expires_at", 1), unique: false, HistoryPartialFilter(), TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());

        // The right keys, uniqueness and partial filter, but a plain index, not a TTL one: nothing would ever expire.
        await Db.ReplaceIndexAsync(
            CollectionName,
            Index("history_expiration_ttl", new BsonDocument("expires_at", 1), unique: false, HistoryPartialFilter()));
        Assert.False(
            (await IndexesAsync()).Single(index => index["name"] == "history_expiration_ttl").Contains("expireAfterSeconds"));
        MongoDBIndexMismatchException plain = await Assert.ThrowsAsync<MongoDBIndexMismatchException>(
            () => provider.ValidateIndexesAsync());
        Assert.Contains("'history_expiration_ttl'", plain.Message, StringComparison.Ordinal);
        Assert.Null(plain.InnerException);
    }

    // A required index that is absent is reported as missing, by name, so a caller can tell it from a mismatch and
    // run EnsureIndexesAsync. "no-collection": nothing was ever created (the driver turns listIndexes' NamespaceNotFound
    // into an empty list); "sequence-dropped": one index was removed; "ttl-not-created": the indexes were created
    // without Retention and the provider now sets it.
    [Theory]
    [FreshDatabase("It needs the collection or an index absent, and drops one.")]
    [InlineData("no-collection", "history_scoped_message_unique")]
    [InlineData("sequence-dropped", "history_scoped_sequence")]
    [InlineData("ttl-not-created", "history_expiration_ttl")]
    public async Task IndexValidationReportsAMissingIndexByName(string setup, string missing)
    {
        if (setup != "no-collection")
        {
            await PrepareAsync();
        }

        if (setup == "sequence-dropped")
        {
            await Collection.Indexes.DropOneAsync("history_scoped_sequence");
        }

        List<string> before = (await IndexesAsync()).Select(static index => index["name"].AsString).ToList();
        MongoDBChatHistoryProvider provider = CreateProvider(
            options: setup == "ttl-not-created" ? Options().With(o => o.Retention = TimeSpan.FromDays(1)) : null);

        MongoDBIndexMissingException exception = await Assert.ThrowsAsync<MongoDBIndexMissingException>(
            () => provider.ValidateIndexesAsync());

        Assert.Contains($"'{missing}'", exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        // Validation creates nothing: not the collection, not an index.
        Assert.Equal(before, (await IndexesAsync()).Select(static index => index["name"].AsString));
        Assert.Equal(
            setup != "no-collection",
            (await (await Db.Database.ListCollectionNamesAsync()).ToListAsync()).Contains(CollectionName));
    }

    // A server failure while creating the indexes is a MongoDBPersistenceException with the server's error inside:
    // "same-name-other-keys" is an index left under a History name by another definition, "view" a view where the
    // collection should be. FaultInjector can't produce this: the index manager is not a Task-returning collection
    // method, so the proxy forwards it unwrapped.
    [Theory]
    [FreshDatabase("It makes the collection a view or adds a conflicting index under a provider index name.")]
    [InlineData("same-name-other-keys")]
    [InlineData("view")]
    public async Task IndexProvisioningFailureIsAPersistenceException(string conflict)
    {
        if (conflict == "view")
        {
            await CreateViewAsync();
        }
        else
        {
            await Collection.Indexes.CreateOneAsync(
                Index("history_scoped_message_unique", new BsonDocument("wrong", 1), unique: true, HistoryPartialFilter()));
        }

        MongoDBChatHistoryProvider provider = CreateProvider();

        MongoDBPersistenceException exception = await Assert.ThrowsAsync<MongoDBPersistenceException>(
            () => provider.EnsureIndexesAsync());

        Assert.Contains("index provisioning failed", exception.Message, StringComparison.Ordinal);
        MongoCommandException inner = Assert.IsAssignableFrom<MongoCommandException>(exception.InnerException);
        if (conflict == "view")
        {
            Assert.Equal("CommandNotSupportedOnView", inner.CodeName);
            Assert.Equal("view", await CollectionTypeAsync());
        }
        else
        {
            // createIndexes is all or nothing: the conflicting index is left as it was and no other is created.
            BsonDocument left = Assert.Single(await IndexesAsync());
            Assert.Equal(new BsonDocument("wrong", 1), left["key"]);
        }
    }

    // A server failure while listing the indexes (the collection is a view) is a MongoDBRetrievalException with the
    // server's error inside, not a raw driver exception and not "missing".
    [Fact]
    [FreshDatabase("It replaces the collection with a view.")]
    public async Task IndexValidationFailureIsARetrievalException()
    {
        await CreateViewAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();

        MongoDBRetrievalException exception = await Assert.ThrowsAsync<MongoDBRetrievalException>(
            () => provider.ValidateIndexesAsync());

        Assert.Contains("index validation failed", exception.Message, StringComparison.Ordinal);
        MongoCommandException inner = Assert.IsAssignableFrom<MongoCommandException>(exception.InnerException);
        Assert.Equal("CommandNotSupportedOnView", inner.CodeName);
        Assert.Equal("view", await CollectionTypeAsync());
    }

    [Theory]
    [InlineData(5, "An older version of the package wrote it, and there is no migration. Clear the session's history with ClearMessagesAsync")]
    [InlineData(7, "update the package")]
    public async Task AMessageOfAnotherSchemaVersionSaysWhatToDo(int stored, string remedy)
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "legacy") { MessageId = "legacy" }]);
        await UpdateStoredMessageAsync(Builders<BsonDocument>.Update.Set("schema_version", stored));

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync(new("session")));

        Assert.Contains($"has schema_version {stored}, but this version of MongoDB.AgentFramework reads 6", exception.Message, StringComparison.Ordinal);
        Assert.Contains(remedy, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LosslessFixturesReadBackExactly()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        ChatMessage[] messages = LosslessMessageFixtures.Create();

        await provider.SaveMessagesAsync(new("session"), messages);
        IReadOnlyList<ChatMessage> restored = await provider.GetMessagesAsync(new("session"));

        LosslessMessageFixtures.AssertExact(messages, restored);
    }

    [Theory]
    [InlineData("ulong-max")]
    [InlineData("decimal-max")]
    [InlineData("decimal-trailing-zero")]
    [InlineData("decimal-28-digits")]
    [InlineData("decimal-tiny")]
    [InlineData("negative-zero")]
    [InlineData("double-epsilon")]
    [InlineData("double-1e300")]
    [InlineData("long-beyond-double")]
    [InlineData("long-min")]
    [InlineData("nested-decimals")]
    [InlineData("emoji-and-nul")]
    public async Task EachNumberAndTextShapeReadsBackExactlyOnItsOwn(string shape)
    {
        // One value per case, so a regression in one shape names itself instead of hiding in a combined failure.
        object? value = shape switch
        {
            "ulong-max" => ulong.MaxValue,
            "decimal-max" => decimal.MaxValue,
            "decimal-trailing-zero" => 1.50m,
            "decimal-28-digits" => 12345678901234567890.123456789m,
            "decimal-tiny" => 0.0000000000000000000000000001m,
            "negative-zero" => -0.0,
            "double-epsilon" => double.Epsilon,
            "double-1e300" => 1e300,
            "long-beyond-double" => 9007199254740993L,
            "long-min" => long.MinValue,
            "nested-decimals" => new Dictionary<string, object?> { ["l"] = new object?[] { 2.0m, 3.10m } },
            "emoji-and-nul" => "héllo 🌍 😀 \u0000 \t\n\"\\",
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
        var message = new ChatMessage(ChatRole.User, "x")
        {
            MessageId = "m",
            AdditionalProperties = new AdditionalPropertiesDictionary { ["v"] = value },
        };
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(new("session"), [message]);

        LosslessMessageFixtures.AssertExact([message], await provider.GetMessagesAsync(new("session")));
    }

    [Fact]
    public async Task StoredPayloadGivesBackTheExactSerializerBytes()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        ChatMessage[] messages = LosslessMessageFixtures.Create();

        await provider.SaveMessagesAsync(new("session"), messages);

        Dictionary<string, BsonValue> stored = (await MessageDocumentsAsync())
            .ToDictionary(d => d["message_id"].AsString, d => d["message"]);
        foreach (ChatMessage message in messages)
        {
            // "numbers" holds a decimal so small that no BSON number spells it the same way, so it is stored as text.
            Assert.Equal(
                message.MessageId == "numbers" ? BsonType.String : BsonType.Document,
                stored[message.MessageId!].BsonType);
            Assert.Equal(
                LosslessMessageFixtures.ExpectedBytes(message),
                JsonPayload.ReadUtf8Json(stored[message.MessageId!]));
        }
    }

    // R-052: what an operator or a support tool sees and can ask of the collection.
    [Fact]
    public async Task StoredMessagesCanBeReadAndQueriedByTheirContent()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(
            new("session"),
            [
                new ChatMessage(ChatRole.User, "Where is my order?") { MessageId = "ask" },
                new ChatMessage(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-1", "find_order", new Dictionary<string, object?> { ["amount"] = 489.00m })])
                {
                    MessageId = "call",
                },
            ]);

        async Task<string> FindAsync(string filter) =>
            (await Collection.Find(BsonDocument.Parse(filter)).SingleAsync())["message_id"].AsString;

        Assert.Equal("ask", await FindAsync("""{ "message.contents.text": /order/ }"""));
        Assert.Equal("call", await FindAsync("""{ "message.contents.name": "find_order" }"""));
        Assert.Equal("call", await FindAsync("""{ "message.contents.arguments.amount": { $gt: 100, $lte: 489 } }"""));
    }

    [Fact]
    public async Task RetryWithSeparateEqualMessageInstancesConverges()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(new("session"), LosslessMessageFixtures.Create());
        await provider.SaveMessagesAsync(new("session"), LosslessMessageFixtures.Create());

        Assert.Equal(LosslessMessageFixtures.Create().Length, (await MessageDocumentsAsync()).Count);
    }

    [Fact]
    public async Task APayloadOfAnotherTypeIsRejected()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "text") { MessageId = "m-1" }]);
        await UpdateStoredMessageAsync(
            Builders<BsonDocument>.Update.Set(
                "message",
                new BsonBinaryData("""{"role":"user"}"""u8.ToArray(), BsonBinarySubType.Binary)));

        MongoDBMappingException exception = await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync(new("session")));

        Assert.Contains("invalid", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConcurrentBatchesReceiveUniqueMonotonicSequences()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();

        await Task.WhenAll(
            provider.SaveMessagesAsync(
                new("session"),
                [
                    new ChatMessage(ChatRole.User, "a") { MessageId = "a" },
                    new ChatMessage(ChatRole.Assistant, "b") { MessageId = "b" },
                ]),
            provider.SaveMessagesAsync(
                new("session"),
                [
                    new ChatMessage(ChatRole.User, "c") { MessageId = "c" },
                    new ChatMessage(ChatRole.Assistant, "d") { MessageId = "d" },
                ]));

        Assert.Equal([1L, 2L, 3L, 4L], (await MessageDocumentsAsync()).Select(d => d["sequence"].AsInt64));
    }

    [Fact]
    public async Task BaseProviderOwnsFilteringMergingAndSourceAttribution()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "old") { MessageId = "old" }]);
        var session = new TestSession();
        var input = new ChatMessage(ChatRole.User, "new") { MessageId = "new" };

        ChatMessage[] request = (await provider.InvokingAsync(
            new ChatHistoryProvider.InvokingContext(new StubAgent(), session, [input]),
            default)).ToArray();

        Assert.Equal(["old", "new"], request.Select(message => message.MessageId));
        Assert.Equal(
            AgentRequestMessageSourceType.ChatHistory,
            request[0].GetAgentRequestMessageSourceType());

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                session,
                request,
                [new ChatMessage(ChatRole.Assistant, "answer") { MessageId = "answer" }]),
            default);

        Assert.Equal(
            ["old", "new", "answer"],
            (await MessageDocumentsAsync()).Select(d => d["message_id"].AsString));
    }

    [Fact]
    public async Task CancellationAndStableOperationalErrorsPropagate()
    {
        await PrepareAsync();
        using var cancellation = new CancellationTokenSource();
        var injector = FaultInjector.Over(Collection)
            .FailBefore("FindAsync", 1, OfflineException())
            .FailBefore("FindAsync", 2, OfflineException())
            .FailBefore("FindAsync", 3, new OperationCanceledException())
            .OnCall(
                "FindAsync",
                4,
                () =>
                {
                    cancellation.Cancel();
                    return Task.CompletedTask;
                });
        // Without deadlines: under one, a cancellation that nobody asked for is reported as the deadline passing.
        MongoDBChatHistoryProviderOptions options = Options();
        options.RetrievalTimeout = options.PersistenceTimeout = null;
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection, options);

        MongoDBUnavailableException retrieval = await Assert.ThrowsAsync<MongoDBUnavailableException>(
            () => provider.GetMessagesAsync(new("session")));
        Assert.IsType<MongoConnectionException>(retrieval.InnerException);

        // The save's first call is its pre-check read.
        MongoDBUnavailableException persistence =
            await Assert.ThrowsAsync<MongoDBUnavailableException>(
                () => provider.SaveMessagesAsync(
                    new("session"),
                    [new ChatMessage(ChatRole.User, "message") { MessageId = "m" }]));
        Assert.IsType<MongoConnectionException>(persistence.InnerException);

        // A cancellation raised by the driver is not wrapped.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetMessagesAsync(new("session")));

        // The caller's token, cancelled while the read is on its way to the server: the driver itself cancels it.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetMessagesAsync(new("session"), cancellation.Token));

        // An already-cancelled token stops the load before any call.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.GetMessagesAsync(new("session"), cancellation.Token));

        Assert.Equal(["FindAsync", "FindAsync", "FindAsync", "FindAsync"], injector.Calls);
        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact]
    public async Task ACancelAfterTheInsertSucceededPersistsNothingAndTheNextSaveWorks()
    {
        await PrepareAsync();
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        // Its own client, so its own server-session pool: another instance's save can't end the interrupted
        // transaction by reusing its server session.
        using MongoClient interruptedApplication = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        using var cts = new CancellationTokenSource();
        // The insert has reached the server inside the transaction; the cancel lands before the commit.
        var injector = FaultInjector.Over(RecordingCollection(interruptedApplication)).OnCallCompleted(
            "InsertManyAsync",
            1,
            () =>
            {
                cts.Cancel();
                return Task.CompletedTask;
            });
        MongoDBChatHistoryProvider provider = CreateProvider(injector.Collection);
        ChatMessage[] batch = [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SaveMessagesAsync(new("session"), batch, cts.Token));

        Assert.Equal(["FindAsync", "FindOneAndUpdateAsync", "InsertManyAsync"], injector.Calls);
        // The load-bearing check: the provider aborts the transaction on the server and never commits it.
        Assert.Contains("abortTransaction", recorder.Commands);
        Assert.DoesNotContain("commitTransaction", recorder.Commands);
        Assert.Empty(await AllDocumentsAsync());

        // Follow-up smoke check (the abort assertion above is what proves the cleanup): another instance can save,
        // and the interrupted provider's own retry then works too.
        MongoDBChatHistoryProvider other = CreateProvider(
            options: Options().With(o => o.PersistenceTimeout = TimeSpan.FromSeconds(20)));
        await other.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, "b") { MessageId = "b" }]);
        await provider.SaveMessagesAsync(new("session"), batch);
        Assert.Equal(
            ["b", "a"],
            (await MessageDocumentsAsync()).Select(document => document["message_id"].AsString));
    }

    [Fact]
    public async Task DefaultStoreFilterKeepsOnlyExternalRequestMessages()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [
                    new ChatMessage(ChatRole.User, "question"),
                    new ChatMessage(ChatRole.User, "injected context")
                        .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag"),
                    new ChatMessage(ChatRole.User, "replayed history")
                        .WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory, "history"),
                ],
                [new ChatMessage(ChatRole.Assistant, "answer")]),
            default);

        IReadOnlyList<ChatMessage> stored = await provider.GetMessagesAsync(new("session"));
        Assert.Equal(["question", "answer"], stored.Select(message => message.Text));
    }

    [Fact]
    public async Task InjectedContextWithUnserializablePropertiesDoesNotFailTheStore()
    {
        // R-047: provider output can carry values System.Text.Json cannot write (a BsonDocument). The default
        // filter drops it before serialization, so the run does not fail.
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        var context = new ChatMessage(ChatRole.User, "injected context")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["raw"] = new BsonDocument("a", 1) },
        }.WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag");

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [new ChatMessage(ChatRole.User, "question"), context],
                [new ChatMessage(ChatRole.Assistant, "answer")]),
            default);

        Assert.Equal(2, (await MessageDocumentsAsync()).Count);
    }

    [Fact]
    public async Task ExplicitStoreFilterReplacesTheDefault()
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider(
            options: Options().With(o => o.StorageInputRequestMessageFilter = static messages => messages));

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [
                    new ChatMessage(ChatRole.User, "question"),
                    new ChatMessage(ChatRole.User, "injected context")
                        .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag"),
                ],
                [new ChatMessage(ChatRole.Assistant, "answer")]),
            default);

        IReadOnlyList<ChatMessage> stored = await provider.GetMessagesAsync(new("session"));
        Assert.Equal(["question", "injected context", "answer"], stored.Select(message => message.Text));
    }

    [Theory]
    [InlineData("document", """{"role":"user","contents":[{"$type":"data","uri":"data:bad"}]}""")]
    [InlineData("text", """{"role":"user","contents":[{"$type":"data","uri":"data:bad"}]}""")]
    [InlineData("document", """{"role":"user","contents":[{"$type":"functionCall"}]}""")]
    [InlineData("text", """{"role":"user","contents":[{"$type":"functionCall"}]}""")]
    [InlineData("document", """{"role":"","contents":[]}""")]
    [InlineData("text", """{"role":"","contents":[]}""")]
    public async Task CorruptStoredPayloadFailsWithAMappingException(string form, string json)
    {
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.SaveMessagesAsync(
            new("session"),
            [new ChatMessage(ChatRole.User, "text") { MessageId = "m-1" }]);
        await UpdateStoredMessageAsync(
            Builders<BsonDocument>.Update.Set("message", form == "text" ? new BsonString(json) : (BsonValue)BsonDocument.Parse(json)));

        await Assert.ThrowsAsync<MongoDBMappingException>(
            () => provider.GetMessagesAsync(new("session")));
    }

    [Fact]
    public async Task SaveMessagesAsyncStoresInjectedMessagesVerbatim()
    {
        // The default filter applies to the framework's store path only. A direct save is the caller's explicit,
        // exact batch.
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.SaveMessagesAsync(
            new("session"),
            [
                new ChatMessage(ChatRole.User, "injected context")
                    .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "rag"),
            ]);

        IReadOnlyList<ChatMessage> stored = await provider.GetMessagesAsync(new("session"));
        Assert.Equal(["injected context"], stored.Select(message => message.Text));
    }

    [Fact]
    public async Task OnlyTheExternalSourceTypeIsStoredByDefault()
    {
        // Any other source type is excluded, including custom ones that third-party context providers stamp.
        await PrepareAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();

        await provider.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                new StubAgent(),
                new TestSession(),
                [
                    new ChatMessage(ChatRole.User, "question"),
                    new ChatMessage(ChatRole.User, "custom")
                        .WithAgentRequestMessageSource(new AgentRequestMessageSourceType("MyCustomMemory"), "mine"),
                ],
                []),
            default);

        IReadOnlyList<ChatMessage> stored = await provider.GetMessagesAsync(new("session"));
        Assert.Equal(["question"], stored.Select(message => message.Text));
    }

    private Task UpdateStoredMessageAsync(UpdateDefinition<BsonDocument> update) =>
        Collection.UpdateOneAsync(Builders<BsonDocument>.Filter.Eq("_kind", "message"), update);

    private async Task<List<BsonDocument>> IndexesAsync() =>
        (await (await Collection.Indexes.ListAsync()).ToListAsync())
            .Where(index => index["name"] != "_id_")
            .ToList();

    // Makes the History collection a view (of a collection that need not exist), so index commands on it fail on the server.
    private Task CreateViewAsync() =>
        Db.Database.CreateViewAsync<BsonDocument, BsonDocument>(
            CollectionName,
            "source",
            new EmptyPipelineDefinition<BsonDocument>());

    private async Task<string> CollectionTypeAsync() =>
        (await (await Db.Database.ListCollectionsAsync(
                new ListCollectionsOptions { Filter = new BsonDocument("name", CollectionName) }))
            .SingleAsync())["type"].AsString;

    // The History index definitions, built here so a test can put back or alter one on the real collection.
    private static BsonDocument ScopedKeys(string last) =>
        new() { { "scope_discriminator", 1 }, { "session_id", 1 }, { last, 1 } };

    private static BsonDocument HistoryPartialFilter() =>
        new() { { "_kind", "message" }, { "scope_discriminator", new BsonDocument("$type", "string") } };

    private static CreateIndexModel<BsonDocument> Index(
        string name,
        BsonDocument keys,
        bool unique,
        BsonDocument partialFilter,
        TimeSpan? expireAfter = null) =>
        new(
            new BsonDocumentIndexKeysDefinition<BsonDocument>(keys),
            new CreateIndexOptions<BsonDocument>
            {
                Name = name,
                Unique = unique,
                PartialFilterExpression = partialFilter,
                ExpireAfter = expireAfter,
            });

    // The documents an InsertManyAsync call is about to insert, copied.
    private static BsonDocument[] Pending(object?[] args) =>
        args.OfType<IEnumerable<BsonDocument>>().First().Select(d => d.DeepClone().AsBsonDocument).ToArray();

    private static ChatHistoryProvider.InvokedContext Invoked(
        AgentSession session,
        string text) =>
        new(
            new StubAgent(),
            session,
            [new ChatMessage(ChatRole.User, text)],
            []);

    private static MongoConnectionException OfflineException() =>
        new(
            new ConnectionId(
                new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))),
            "offline");

    private sealed class TestSession : AgentSession
    {
        public TestSession() => this.SetMongoDBIdentity(new("session"));

        public TestSession(AgentSessionStateBag stateBag)
            : base(stateBag)
        {
        }
    }

    private sealed class StubAgent : AIAgent
    {
        protected override ValueTask<AgentSession> CreateSessionCoreAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedSession,
            JsonSerializerOptions? jsonSerializerOptions,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session,
            AgentRunOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
