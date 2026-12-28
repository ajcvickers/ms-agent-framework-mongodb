using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport;

/// <summary>
/// Prepares the database: indexes, demo data, and the embeddings of the help articles. Everything is in one database: the
/// shop's data, help articles, chat history, memories, agent sessions and paused workflows.
/// </summary>
public sealed class DatabaseSetup(
    IMongoDatabase database,
    Shop shop,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    CustomerSupportOptions options,
    IEnumerable<IMongoDBIndexSetup> indexes)
{
    internal const string HelpVectorIndex = "help_vector";
    internal const string MemoryVectorIndex = "agent_framework_memory";
    internal const string MemoryVectorField = "content_embedding";

    private readonly IMongoCollection<BsonDocument> _articles = database.GetCollection<BsonDocument>("help_articles");
    private readonly IMongoCollection<BsonDocument> _memories = database.GetCollection<BsonDocument>("memories");
    private readonly IMongoCollection<BsonDocument> _settings = database.GetCollection<BsonDocument>("settings");

    /// <summary>Creates the indexes and loads the demo data. Safe to run on every start.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await shop.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await EmbedForThisModelAsync(cancellationToken).ConfigureAwait(false);
        // Those of every library component that AddCustomerSupport registers.
        await MongoDBIndexSetup.EnsureIndexesAsync(indexes, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes every conversation, memory and refund, and dates the demo orders from today again, so the demo can be repeated.
    /// </summary>
    public async Task ResetAsync(CancellationToken cancellationToken = default)
    {
        // First, because a waiting refund cannot be decided without its workflow.
        await shop.ResetAsync(cancellationToken).ConfigureAwait(false);

        // The documents, not the collections: search indexes take a while to build.
        foreach (string collection in (string[])["workflow_checkpoints", "chat_history", "agent_sessions", "memories"])
        {
            await database.GetCollection<BsonDocument>(collection).DeleteManyAsync(new BsonDocument(), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EmbedForThisModelAsync(CancellationToken cancellationToken)
    {
        var current = new BsonDocument
        {
            { "_id", "embeddings" }, { "model", options.EmbeddingModel }, { "dimensions", options.EmbeddingDimensions },
        };
        if (await _settings.Find(current).AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // Dropped first, because an index has a fixed number of dimensions. InitializeAsync creates them again.
        await DropSearchIndexAsync(_articles, HelpVectorIndex, cancellationToken).ConfigureAwait(false);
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
                GeneratedEmbeddings<Embedding<float>> vectors = await embeddings.GenerateAsync(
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
        GeneratedEmbeddings<Embedding<float>> vectors = await embeddings.GenerateAsync(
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
}
