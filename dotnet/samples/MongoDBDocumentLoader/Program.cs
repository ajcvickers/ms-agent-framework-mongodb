using MongoDB.AgentFramework.Samples.Ingestion;
using MongoDB.Bson;
using MongoDB.Driver;

// A document loader: reads what an application already has in MongoDB as documents that an ingestion pipeline can take.
// IncrementalIngestionQuickstart shows what comes next: splitting, embedding and storing them.

IMongoCollection<BsonDocument> articles = SampleSettings.Database().GetCollection<BsonDocument>("document_loader_articles");
await SeedAsync(articles);

// The loader's query uses this index for its filter and its order.
await articles.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
    Builders<BsonDocument>.IndexKeys.Ascending("tenant_id").Ascending("published").Ascending("_id")));

var loader = new DocumentLoader(articles, tenantId: "spokewright", pageSize: 10);
int loaded = 0;
await foreach (SourceDocument document in loader.LoadAsync())
{
    Console.WriteLine($"  {document.SourceId}: {document.Title} ({document.Content.Length} characters)");
    loaded++;
}

Console.WriteLine($"Loaded {loaded} documents.");

// A load can be stopped at any point, here after some documents, in an application when it shuts down.
using var stop = new CancellationTokenSource();
loaded = 0;
try
{
    await foreach (SourceDocument _ in loader.LoadAsync(stop.Token))
    {
        if (++loaded == 12)
        {
            await stop.CancelAsync();
        }
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine($"Stopped after {loaded}.");
}

// Stands in for what the application already has: 25 articles, a draft, and an article of another tenant.
static async Task SeedAsync(IMongoCollection<BsonDocument> articles)
{
    IEnumerable<BsonDocument> documents = Enumerable.Range(1, 25)
        .Select(static number => Article($"article-{number:00}", $"Article {number}", "spokewright", published: true))
        .Append(Article("article-26", "Draft", "spokewright", published: false))
        .Append(Article("wheelhouse-01", "Another shop's article", "wheelhouse", published: true));
    await articles.BulkWriteAsync(documents.Select(static document =>
        new ReplaceOneModel<BsonDocument>(Builders<BsonDocument>.Filter.Eq("_id", document["_id"]), document) { IsUpsert = true }));

    static BsonDocument Article(string id, string title, string tenantId, bool published) => new()
    {
        ["_id"] = id,
        ["title"] = title,
        ["body"] = $"What there is to say in {title}.",
        ["url"] = $"https://example.com/{id}",
        ["tenant_id"] = tenantId,
        ["published"] = published,
        ["internal_notes"] = "The loader does not read this field.",
    };
}
