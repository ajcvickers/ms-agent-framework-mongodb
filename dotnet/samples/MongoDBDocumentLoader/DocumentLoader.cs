using System.Runtime.CompilerServices;
using MongoDB.AgentFramework.Samples.Ingestion;
using MongoDB.Bson;
using MongoDB.Driver;

/// <summary>
/// Reads the documents of one tenant from a collection of the application, a page at a time, so that a collection of any size
/// is read in little memory. Which collection, filter and fields it reads is written here: nothing comes from a model.
/// </summary>
internal sealed class DocumentLoader(IMongoCollection<BsonDocument> articles, string tenantId, int pageSize = 100)
{
    public async IAsyncEnumerable<SourceDocument> LoadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        FilterDefinition<BsonDocument> wanted =
            Builders<BsonDocument>.Filter.Eq("tenant_id", tenantId) & Builders<BsonDocument>.Filter.Eq("published", true);
        FilterDefinition<BsonDocument> next = wanted;
        while (true)
        {
            // Each page starts after the last id of the one before. Unlike Skip, that reads nothing twice, and it needs no
            // cursor that is open for as long as the caller takes to embed a page.
            List<BsonDocument> page = await articles.Find(next)
                .Project(Builders<BsonDocument>.Projection.Include("title").Include("body").Include("url"))
                .Sort(Builders<BsonDocument>.Sort.Ascending("_id"))
                .Limit(pageSize)
                .ToListAsync(cancellationToken);
            foreach (BsonDocument article in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new SourceDocument(
                    tenantId,
                    SourceId: article["_id"].AsString,
                    Content: article["body"].AsString,
                    Title: article["title"].AsString,
                    Url: article.TryGetValue("url", out BsonValue? url) ? url.AsString : null);
            }

            if (page.Count < pageSize)
            {
                yield break;
            }

            next = wanted & Builders<BsonDocument>.Filter.Gt("_id", page[^1]["_id"]);
        }
    }
}
