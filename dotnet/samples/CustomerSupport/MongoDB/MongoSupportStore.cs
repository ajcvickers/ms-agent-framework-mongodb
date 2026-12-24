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

    public required int EmbeddingDimensions { get; init; }

    /// <summary>At least 32 random bytes, the same on every replica. Signs the checkpoint store's page tokens.</summary>
    public required byte[] CheckpointSigningKey { get; init; }

    public TimeSpan ConversationRetention { get; init; } = TimeSpan.FromDays(90);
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
    private static readonly string[] SearchedFields = ["text", "source.name"];

    private readonly IMongoDatabase _database;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embeddings;
    private readonly MongoSupportStoreOptions _options;
    private readonly IMongoCollection<Customer> _customers;
    private readonly IMongoCollection<Order> _orders;
    private readonly IMongoCollection<Refund> _refunds;
    private readonly IMongoCollection<BsonDocument> _articles;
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
        _memory = new MongoDBMemoryProvider(_database, "memories", embeddings, options.EmbeddingDimensions, new MongoDBMemoryProviderOptions
        {
            ApplicationId = ApplicationId,
            Retention = TimeSpan.FromDays(365),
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

    public AIContextProvider Help { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await SeedAsync(cancellationToken).ConfigureAwait(false);
        await using var helpIndexes = new MongoDBRAGIndexManager(
            _articles,
            new MongoDBVectorSearchIndexDefinition(VectorIndex, "embedding", _options.EmbeddingDimensions, "cosine"),
            new MongoDBSearchIndexDefinition(TextIndex, SearchedFields));
        await Task.WhenAll(
            helpIndexes.EnsureHybridAsync(waitUntilReady: true, cancellationToken: cancellationToken),
            _checkpoints.EnsureIndexesAsync(cancellationToken),
            _history.EnsureIndexesAsync(cancellationToken),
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
                        Name = "one_open_refund_per_order",
                        Unique = true,
                        PartialFilterExpression = Builders<Refund>.Filter.In(
                            refund => refund.Status, [RefundStatus.Requested, RefundStatus.AwaitingApproval, RefundStatus.Refunded]),
                    }),
                cancellationToken: cancellationToken),
            _refunds.Indexes.CreateOneAsync(
                new CreateIndexModel<Refund>(Builders<Refund>.IndexKeys.Ascending(refund => refund.Status).Ascending(refund => refund.RequestedAt)),
                cancellationToken: cancellationToken)).ConfigureAwait(false);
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
                .Set(refund => refund.Status, approved ? RefundStatus.Refunded : RefundStatus.Rejected)
                .Set(refund => refund.DecidedBy, decidedBy),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ModifiedCount == 1;
    }

    public IConversationState OpenConversation(string customerId, string conversationId) =>
        new MongoConversationState(_sessions, _history, new MongoDBSessionIdentity(conversationId, customerId));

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

        if (await _articles.EstimatedDocumentCountAsync(cancellationToken: cancellationToken).ConfigureAwait(false) == DemoData.Articles.Count)
        {
            return;
        }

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
                    { "embedding", new BsonArray(vector.Vector.ToArray().Select(static value => (double)value)) },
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

    private sealed class MongoConversationState(
        MongoDBAgentSessionStore sessions, MongoDBChatHistoryProvider history, MongoDBSessionIdentity identity)
        : IConversationState
    {
        private string? _version;

        public async Task<AgentSession> OpenSessionAsync(AIAgent agent, CancellationToken cancellationToken = default)
        {
            MongoDBAgentSessionRecord? record = await sessions.GetAsync(identity, agent, cancellationToken: cancellationToken).ConfigureAwait(false);
            _version = record?.Version;
            if (record is not null)
            {
                return record.Session;
            }

            AgentSession session = await agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
            session.SetMongoDBIdentity(identity);
            return session;
        }

        public async Task SaveSessionAsync(AIAgent agent, AgentSession session, CancellationToken cancellationToken = default)
        {
            // The version makes a second tab that saves over this one fail instead of losing a turn's state.
            MongoDBAgentSessionRecord record = _version is null
                ? await sessions.CreateAsync(identity, session, agent, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await sessions.SetAsync(identity, session, agent, _version, cancellationToken: cancellationToken).ConfigureAwait(false);
            _version = record.Version;
        }

        public Task<IReadOnlyList<ChatMessage>> GetTranscriptAsync(CancellationToken cancellationToken = default) =>
            history.GetMessagesAsync(identity, cancellationToken);
    }
}
