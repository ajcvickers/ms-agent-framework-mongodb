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
        await _passages.DeleteManyAsync(
            Builders<BsonDocument>.Filter.Nin("source.id", articles.Select(static article => article.Id)), cancellationToken).ConfigureAwait(false);

        // Each passage has the version of its article, so the passages themselves say which articles are up to date.
        List<BsonDocument> stored = await _passages.Aggregate()
            .Group(new BsonDocument("_id", new BsonDocument { { "article", "$source.id" }, { "version", "$version" } }))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        HashSet<(string, string)> current =
            [.. stored.Select(static group => (group["_id"]["article"].AsString, group["_id"]["version"].AsString))];

        var changed = new List<string>();
        foreach (HelpArticle article in articles)
        {
            string version = Version(article);
            if (current.Contains((article.Id, version)))
            {
                continue;
            }

            // In one transaction: a question asked meanwhile finds the old article or the new one, and never half of each.
            await retriever.ReplaceSourceAsync(article.Id, article.Sections.Select(section => ToChunk(article, section, version)), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            changed.Add(article.Id);
        }

        return changed;
    }

    private static MongoDBChunk ToChunk(HelpArticle article, HelpSection section, string version) => new()
    {
        Id = $"{article.Id}#{section.Id}",
        SourceId = article.Id,
        SourceName = Citation(article, section),
        // Only the text is embedded. Under "What is not covered" it need not say that it is about wheels, so it starts with that.
        Text = $"{Citation(article, section)}\n{section.Text}",
        Metadata = new Dictionary<string, BsonValue> { ["version"] = version },
    };

    // Another embedding model makes another version, because the vectors of two models cannot be compared.
    private string Version(HelpArticle article) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { options.EmbeddingModel, options.EmbeddingDimensions, article.Title, article.Sections }))));
}
