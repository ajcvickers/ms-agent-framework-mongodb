using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;

namespace CustomerSupport.Stores;

public sealed record MongoSupportStoreOptions
{
    public string DatabaseName { get; init; } = "customer_support";

    /// <summary>
    /// The embedding model's name. When it or the dimensions change, <see cref="MongoSupportStore.InitializeAsync"/> embeds
    /// the articles and the memories again: vectors of two models cannot be compared.
    /// </summary>
    public required string EmbeddingModel { get; init; }

    public required int EmbeddingDimensions { get; init; }

    /// <summary>At least 32 random bytes, the same on every replica. Signs the checkpoint store's page tokens.</summary>
    public required byte[] CheckpointSigningKey { get; init; }

    public TimeSpan ConversationRetention { get; init; } = TimeSpan.FromDays(90);

    /// <summary>
    /// How close, from 0 to 1, what a customer said earlier must be to what they say now to be recalled. It depends on the
    /// embedding model. Null recalls the closest ones however far they are.
    /// </summary>
    public double? MinMemoryScore { get; init; }
}

/// <summary>
/// The whole app on one MongoDB deployment: orders and refunds, help articles with their embeddings, chat history, memories,
/// agent sessions and paused workflows.
/// </summary>
public sealed class MongoSupportStore : ISupportStore
{
    private const string ApplicationId = "customer-support";
    private const string AgentId = "support";
    private const string VectorIndex = "help_vector";
    private const string TextIndex = "help_text";
    private const string MemoryVectorIndex = "agent_framework_memory";
    private const string MemoryVectorField = "content_embedding";
    private static readonly string[] SearchedFields = ["text", "source.name"];

    private readonly IMongoDatabase _database;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddings;
    private readonly MongoSupportStoreOptions _options;
    private readonly IMongoCollection<Customer> _customers;
    private readonly IMongoCollection<Order> _orders;
    private readonly IMongoCollection<Refund> _refunds;
    private readonly IMongoCollection<BsonDocument> _articles;
    private readonly IMongoCollection<BsonDocument> _memories;
    private readonly IMongoCollection<BsonDocument> _settings;
    private readonly MongoDBRAGProvider _help;
    private readonly MongoDBCheckpointStore _checkpoints;
    private readonly MongoDBChatHistoryProvider _history;
    private readonly MongoDBMemoryProvider _memory;
    private readonly MongoDBAgentSessionStore _sessions;

    static MongoSupportStore()
    {
        var date = new DateTimeOffsetSerializer(BsonType.DateTime);
        var money = new DecimalSerializer(BsonType.Decimal128);
        BsonClassMap.RegisterClassMap<OrderLine>(map =>
        {
            map.AutoMap();
            map.MapMember(line => line.UnitPrice).SetSerializer(money);
        });
        BsonClassMap.RegisterClassMap<Order>(map =>
        {
            map.AutoMap();
            map.MapIdMember(order => order.Number);
            map.MapMember(order => order.PlacedAt).SetSerializer(date);
        });
        BsonClassMap.RegisterClassMap<Refund>(map =>
        {
            map.AutoMap();
            map.MapMember(refund => refund.Amount).SetSerializer(money);
            map.MapMember(refund => refund.RequestedAt).SetSerializer(date);
            map.MapMember(refund => refund.Status).SetSerializer(new EnumSerializer<RefundStatus>(BsonType.String));
        });
    }

    public MongoSupportStore(
        IMongoClient client, IEmbeddingGenerator<string, Embedding<float>> embeddings, MongoSupportStoreOptions options)
    {
        _database = client.GetDatabase(options.DatabaseName);
        _embeddings = embeddings;
        _options = options;
        _customers = _database.GetCollection<Customer>("customers");
        _orders = _database.GetCollection<Order>("orders");
        _refunds = _database.GetCollection<Refund>("refunds");
        _articles = _database.GetCollection<BsonDocument>("help_articles");
        _memories = _database.GetCollection<BsonDocument>("memories");
        _settings = _database.GetCollection<BsonDocument>("settings");
        _help = new MongoDBRAGProvider(_articles, embeddings, options.EmbeddingDimensions, new MongoDBRAGProviderOptions
        {
            // Vector and full-text results are fused by the server, in one query.
            SearchMode = MongoDBSearchMode.HybridRrf,
            VectorIndexName = VectorIndex,
            SearchIndexName = TextIndex,
            SearchTextFieldNames = SearchedFields,
            // A model that also sees a URL may cite that instead of the title.
            SourceUrlFieldName = null,
            TopK = 3,
        });
        Help = _help.CreateTextSearchProvider(static search =>
        {
            search.SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling;
            search.FunctionToolName = "search_help";
            search.FunctionToolDescription = "Searches the help centre.";
            search.CitationsPrompt = "Cite each passage you use by its source, in square brackets.";
        });
        _checkpoints = new MongoDBCheckpointStore(_database, "workflow_checkpoints", new MongoDBCheckpointStoreOptions
        {
            WorkflowId = "refund",
            ContinuationTokenSigningKey = options.CheckpointSigningKey,
        });

        // One of each serves every customer: whose conversation a run belongs to comes from the identity on its session.
        _history = new MongoDBChatHistoryProvider(_database, "chat_history", new MongoDBChatHistoryProviderOptions
        {
            ApplicationId = ApplicationId,
            AgentId = AgentId,
            Retention = options.ConversationRetention,
        });
        _memory = new MongoDBMemoryProvider(_memories, embeddings, options.EmbeddingDimensions, new MongoDBMemoryProviderOptions
        {
            ApplicationId = ApplicationId,
            Retention = TimeSpan.FromDays(365),
            MinScore = options.MinMemoryScore,
            IndexName = MemoryVectorIndex,
            VectorFieldName = MemoryVectorField,
            // Only what the customer says: a model that recalls its own old answer repeats it instead of searching again.
            StorageInputResponseMessageFilter = static _ => [],
        });
        _sessions = new MongoDBAgentSessionStore(_database, "agent_sessions", new MongoDBAgentSessionStoreOptions
        {
            ApplicationId = ApplicationId,
            AgentId = AgentId,
            DefaultExpiration = options.ConversationRetention,
        });
    }

    public ICheckpointStore<JsonElement> RefundCheckpoints => _checkpoints;

    public ChatHistoryProvider History => _history;

    public AIContextProvider Memory => _memory;

    public RecalledMemory? AsRecalledMemory(AIContent content) =>
        content is TextContent { AdditionalProperties: { } properties } text &&
        properties.TryGetValue("_memory_score", out object? score) && score is double value
            ? new RecalledMemory(text.Text.TrimStart('\n', '-', ' '), value)
            : null;

    public AIContextProvider Help { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await SeedAsync(cancellationToken).ConfigureAwait(false);
        await EmbedForThisModelAsync(cancellationToken).ConfigureAwait(false);
        await using var helpIndexes = new MongoDBRAGIndexManager(
            _articles,
            new MongoDBVectorSearchIndexDefinition(VectorIndex, "embedding", _options.EmbeddingDimensions, "cosine"),
            new MongoDBSearchIndexDefinition(TextIndex, SearchedFields));
        await Task.WhenAll(
            helpIndexes.EnsureHybridAsync(waitUntilReady: true, cancellationToken: cancellationToken),
            _checkpoints.EnsureIndexesAsync(cancellationToken),
            _history.EnsureIndexesAsync(cancellationToken),
            _memory.EnsureIndexesAsync(cancellationToken),
            _memory.EnsureVectorSearchIndexAsync(waitUntilReady: true, cancellationToken: cancellationToken),
            _sessions.EnsureIndexesAsync(cancellationToken),
            _orders.Indexes.CreateOneAsync(
                new CreateIndexModel<Order>(Builders<Order>.IndexKeys.Ascending(order => order.CustomerId).Descending(order => order.PlacedAt)),
                cancellationToken: cancellationToken),
            _refunds.Indexes.CreateOneAsync(
                new CreateIndexModel<Refund>(
                    Builders<Refund>.IndexKeys.Ascending(refund => refund.OrderNumber),
                    new CreateIndexOptions<Refund>
                    {
                        Name = "one_refund_per_order",
                        Unique = true,
                        PartialFilterExpression = Builders<Refund>.Filter.In(
                            refund => refund.Status, [RefundStatus.Requested, RefundStatus.AwaitingApproval, RefundStatus.Approved, RefundStatus.Refunded]),
                    }),
                cancellationToken: cancellationToken),
            _refunds.Indexes.CreateOneAsync(
                new CreateIndexModel<Refund>(Builders<Refund>.IndexKeys.Ascending(refund => refund.CustomerId).Descending(refund => refund.RequestedAt)),
                cancellationToken: cancellationToken),
            _refunds.Indexes.CreateOneAsync(
                new CreateIndexModel<Refund>(Builders<Refund>.IndexKeys.Ascending(refund => refund.Status).Ascending(refund => refund.RequestedAt)),
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        // The documents, not the collections: search indexes take a while to build.
        foreach (string collection in (string[])["refunds", "workflow_checkpoints", "chat_history", "agent_sessions", "memories", "orders"])
        {
            await _database.GetCollection<BsonDocument>(collection).DeleteManyAsync(new BsonDocument(), cancellationToken).ConfigureAwait(false);
        }

        await SeedAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Customer>> GetCustomersAsync(CancellationToken cancellationToken = default) =>
        await _customers.Find(FilterDefinition<Customer>.Empty).SortBy(customer => customer.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Order>> GetOrdersAsync(string customerId, CancellationToken cancellationToken = default) =>
        await _orders.Find(order => order.CustomerId == customerId).SortByDescending(order => order.PlacedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<Order?> GetOrderAsync(
        string customerId, string orderNumber, CancellationToken cancellationToken = default) =>
        await _orders.Find(order => order.Number == orderNumber && order.CustomerId == customerId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> TryAddRefundAsync(Refund refund, CancellationToken cancellationToken = default)
    {
        try
        {
            await _refunds.InsertOneAsync(refund, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async Task<Refund?> GetRefundAsync(string refundId, CancellationToken cancellationToken = default) =>
        await _refunds.Find(refund => refund.Id == refundId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Refund>> GetRefundsAsync(RefundStatus status, CancellationToken cancellationToken = default) =>
        await _refunds.Find(refund => refund.Status == status).SortBy(refund => refund.RequestedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Refund>> GetCustomerRefundsAsync(string customerId, CancellationToken cancellationToken = default) =>
        await _refunds.Find(refund => refund.CustomerId == customerId).SortByDescending(refund => refund.RequestedAt)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    public Task PauseRefundAsync(
        string refundId, string workflowSessionId, string checkpointId, CancellationToken cancellationToken = default) =>
        _refunds.UpdateOneAsync(
            refund => refund.Id == refundId && refund.Status == RefundStatus.Requested,
            Builders<Refund>.Update
                .Set(refund => refund.Status, RefundStatus.AwaitingApproval)
                .Set(refund => refund.WorkflowSessionId, workflowSessionId)
                .Set(refund => refund.CheckpointId, checkpointId),
            cancellationToken: cancellationToken);

    public async Task<bool> TryDecideRefundAsync(
        string refundId, bool approved, string decidedBy, CancellationToken cancellationToken = default)
    {
        UpdateResult result = await _refunds.UpdateOneAsync(
            Builders<Refund>.Filter.Eq(refund => refund.Id, refundId) &
            Builders<Refund>.Filter.In(refund => refund.Status, [RefundStatus.Requested, RefundStatus.AwaitingApproval]),
            Builders<Refund>.Update
                .Set(refund => refund.Status, approved ? RefundStatus.Approved : RefundStatus.Rejected)
                .Set(refund => refund.DecidedBy, decidedBy),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ModifiedCount == 1;
    }

    public Task CompleteRefundAsync(string refundId, CancellationToken cancellationToken = default) =>
        _refunds.UpdateOneAsync(
            refund => refund.Id == refundId && refund.Status == RefundStatus.Approved,
            Builders<Refund>.Update.Set(refund => refund.Status, RefundStatus.Refunded),
            cancellationToken: cancellationToken);

    public AgentSessionStore Sessions => _sessions;

    public async Task<bool> TrySaveSessionAsync(
        AIAgent agent, AgentSessionStoreKey key, AgentSession session, bool replace, CancellationToken cancellationToken = default)
    {
        try
        {
            await _sessions.SaveSessionAsync(agent, key, session, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (MongoDBConcurrencyException)
        {
            if (replace)
            {
                await _sessions.SetAsync(session.GetMongoDBIdentity()!, session, agent, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return false;
        }
    }

    public Task<IReadOnlyList<ChatMessage>> GetTranscriptAsync(
        string customerId, string conversationId, CancellationToken cancellationToken = default) =>
        _history.GetMessagesAsync(new MongoDBSessionIdentity(conversationId, customerId), cancellationToken);

    public async Task<IReadOnlyList<ConversationSummary>> GetConversationsAsync(
        string customerId, CancellationToken cancellationToken = default)
    {
        MongoDBAgentSessionPage page = await _sessions.ListAsync(customerId, cancellationToken: cancellationToken).ConfigureAwait(false);
        return [.. page.Items.Select(static item => new ConversationSummary(item.SessionId, item.UpdatedAt))];
    }

    public async ValueTask DisposeAsync()
    {
        await _help.DisposeAsync().ConfigureAwait(false);
        await _checkpoints.DisposeAsync().ConfigureAwait(false);
        await _history.DisposeAsync().ConfigureAwait(false);
        await _memory.DisposeAsync().ConfigureAwait(false);
        await _sessions.DisposeAsync().ConfigureAwait(false);
    }

    private async Task SeedAsync(CancellationToken cancellationToken)
    {
        foreach (Customer customer in DemoData.Customers)
        {
            await _customers.ReplaceOneAsync(
                existing => existing.Id == customer.Id, customer, new ReplaceOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
        }

        foreach (Order order in DemoData.Orders(DateTimeOffset.UtcNow))
        {
            // Insert only: a restart must not move the order dates that the refund window depends on.
            await _orders.UpdateOneAsync(
                existing => existing.Number == order.Number,
                new BsonDocument("$setOnInsert", WithoutId(order.ToBsonDocument())),
                new UpdateOptions { IsUpsert = true },
                cancellationToken).ConfigureAwait(false);
        }

    }

    private async Task EmbedForThisModelAsync(CancellationToken cancellationToken)
    {
        var current = new BsonDocument
        {
            { "_id", "embeddings" }, { "model", _options.EmbeddingModel }, { "dimensions", _options.EmbeddingDimensions },
        };
        if (await _settings.Find(current).AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // Dropped first, because an index has a fixed number of dimensions. InitializeAsync creates them again.
        await DropSearchIndexAsync(_articles, VectorIndex, cancellationToken).ConfigureAwait(false);
        await DropSearchIndexAsync(_memories, MemoryVectorIndex, cancellationToken).ConfigureAwait(false);
        await EmbedArticlesAsync(cancellationToken).ConfigureAwait(false);
        await EmbedMemoriesAsync(cancellationToken).ConfigureAwait(false);

        // Last, so a start that is interrupted before this begins again.
        await _settings.ReplaceOneAsync(
            new BsonDocument("_id", current["_id"]), current, new ReplaceOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
    }

    private async Task EmbedMemoriesAsync(CancellationToken cancellationToken)
    {
        using IAsyncCursor<BsonDocument> cursor = await _memories.Find(new BsonDocument())
            .Project(new BsonDocument("content", 1)).ToCursorAsync(cancellationToken).ConfigureAwait(false);
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (BsonDocument[] memories in cursor.Current.Chunk(100))
            {
                GeneratedEmbeddings<Embedding<float>> vectors = await _embeddings.GenerateAsync(
                    memories.Select(static memory => memory["content"].AsString), cancellationToken: cancellationToken).ConfigureAwait(false);
                await _memories.BulkWriteAsync(
                    memories.Zip(vectors, static (memory, vector) => new UpdateOneModel<BsonDocument>(
                        new BsonDocument("_id", memory["_id"]),
                        new BsonDocument("$set", new BsonDocument(MemoryVectorField, Values(vector))))),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task DropSearchIndexAsync(IMongoCollection<BsonDocument> collection, string name, CancellationToken cancellationToken)
    {
        if (!await ExistsAsync().ConfigureAwait(false))
        {
            return;
        }

        await collection.SearchIndexes.DropOneAsync(name, cancellationToken).ConfigureAwait(false);
        while (await ExistsAsync().ConfigureAwait(false))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        }

        async Task<bool> ExistsAsync() =>
            await (await collection.SearchIndexes.ListAsync(name, cancellationToken: cancellationToken).ConfigureAwait(false))
                .AnyAsync(cancellationToken).ConfigureAwait(false);
    }

    private static BsonArray Values(Embedding<float> vector) => new(vector.Vector.ToArray().Select(static value => (double)value));

    private async Task EmbedArticlesAsync(CancellationToken cancellationToken)
    {
        GeneratedEmbeddings<Embedding<float>> vectors = await _embeddings.GenerateAsync(
            DemoData.Articles.Select(static article => $"{article.Title}. {article.Text}"), cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach ((HelpArticle article, Embedding<float> vector) in DemoData.Articles.Zip(vectors))
        {
            await _articles.ReplaceOneAsync(
                new BsonDocument("_id", article.Id),
                new BsonDocument
                {
                    { "_id", article.Id },
                    { "text", article.Text },
                    { "source", new BsonDocument { { "name", article.Title }, { "url", article.Url } } },
                    { "embedding", Values(vector) },
                },
                new ReplaceOptions { IsUpsert = true },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static BsonDocument WithoutId(BsonDocument document)
    {
        document.Remove("_id");
        return document;
    }
}
