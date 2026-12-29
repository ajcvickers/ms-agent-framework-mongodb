using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport;

/// <summary>Keeps what the assistant searches the same as the help centre's articles.</summary>
public sealed class HelpCentre(IMongoDatabase database, MongoDBRetriever retriever, CustomerSupportOptions options)
{
    internal const string CollectionName = "help_articles";

    private readonly IMongoCollection<BsonDocument> _passages = database.GetCollection<BsonDocument>(CollectionName);

    /// <summary>What the assistant cites a section by.</summary>
    public static string Citation(HelpArticle article, HelpSection section) => $"{article.Title}: {section.Heading}";

    /// <summary>
    /// Stores the articles that are new or changed, and deletes those that are gone. Each section is a passage of its own.
    /// </summary>
    /// <returns>The ids of the articles that were stored.</returns>
    public async Task<IReadOnlyList<string>> UpdateAsync(IReadOnlyList<HelpArticle> articles, CancellationToken cancellationToken = default)
    {
        // Each passage has the version of its article, so the passages themselves say which articles are up to date.
        List<BsonDocument> stored = await _passages.Aggregate()
            .Group(new BsonDocument
            {
                { "_id", "$source.id" },
                { "versions", new BsonDocument("$addToSet", "$version") },
                { "passages", new BsonDocument("$sum", 1) },
            })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var changed = new List<string>();
        foreach (HelpArticle article in articles)
        {
            MongoDBChunk[] chunks = [.. article.Sections.Select(section => ToChunk(article, section))];
            string version = Version(chunks);
            var expected = new BsonDocument { { "_id", article.Id }, { "versions", new BsonArray { version } }, { "passages", chunks.Length } };
            if (stored.Contains(expected))
            {
                continue;
            }

            // In one transaction, so an article is never half the old one and half the new.
            await retriever.ReplaceSourceAsync(
                article.Id,
                chunks.Select(chunk => chunk with { Metadata = new Dictionary<string, BsonValue> { ["version"] = version } }),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            changed.Add(article.Id);
        }

        // Last, so there is something to find while the new articles are embedded, or when they cannot be.
        await _passages.DeleteManyAsync(
            Builders<BsonDocument>.Filter.Nin("source.id", articles.Select(static article => article.Id)), cancellationToken).ConfigureAwait(false);
        return changed;
    }

    private static MongoDBChunk ToChunk(HelpArticle article, HelpSection section) => new()
    {
        Id = $"{article.Id}#{section.Id}",
        SourceId = article.Id,
        SourceName = Citation(article, section),
        // Only the text is embedded. Under "What is not covered" it need not say that it is about wheels, so it starts with that.
        Text = $"{Citation(article, section)}\n{section.Text}",
    };

    // Of what is stored, so a change of ToChunk makes another version too. So does another embedding model, because the vectors of
    // two models cannot be compared.
    private string Version(MongoDBChunk[] chunks) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { options.EmbeddingModel, options.EmbeddingDimensions, chunks }))));
}
