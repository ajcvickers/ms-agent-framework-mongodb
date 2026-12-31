using MongoDB.AgentFramework;
using MongoDB.AgentFramework.Samples.Ingestion;
using MongoDB.Bson;
using MongoDB.Driver;

// Incremental ingestion: documents change, and only what changed is embedded and stored again. The pipeline is the code of
// ../IngestionSamples, to copy and adapt. It is not part of the package, whose own ReplaceSourceAsync embeds a document anew.

const string Tenant = "spokewright";
const string Collection = "incremental_ingestion";

IMongoDatabase database = SampleSettings.Database();
var store = new MongoChunkStore(database.GetCollection<BsonDocument>(Collection));
await store.EnsureIndexesAsync();   // Once, at deployment, as for the search index below.
var pipeline = new IncrementalIngestionPipeline(
    store,
    new BatchEmbedder(SampleSettings.EmbeddingGenerator(), SampleSettings.EmbeddingDimensions),
    new ChunkingOptions { WindowSize = 200, OverlapSize = 20 });

var returns = new SourceDocument(
    Tenant,
    SourceId: "returns",
    Title: "Returns policy",
    Content: "Unused items can be returned within 30 days. Send them in their own packaging, with the receipt. " +
        "We pay the money back within a week of getting the item. " +
        "Items made to order, such as wheels built to your wishes, cannot be returned unless something is wrong with them.");
var delivery = new SourceDocument(
    Tenant, SourceId: "delivery", Title: "Delivery", Content: "Orders placed before noon are sent the same day.");

// An earlier run of this sample left its documents, so start again.
await store.DeleteSourceAsync(Tenant, returns.SourceId);
await store.DeleteSourceAsync(Tenant, delivery.SourceId);

await IngestAsync("First load", returns, delivery);
await IngestAsync("Same documents", returns, delivery);

returns = returns with { Content = "Unused items can be returned within 60 days. Send them in their own packaging, with the receipt." };
await IngestAsync("Returns policy changed", returns);

// A document that is gone is never ingested again, so nothing above would delete it. Comparing with the list of all does.
SourceReconciliationResult removed = await new SourceManifestReconciler(store).ReconcileAsync(Tenant, [returns.SourceId]);
Console.WriteLine($"Removed: {string.Join(", ", removed.DisappearedSourceIds)}");

var rag = new MongoDBRetriever(database, SampleSettings.EmbeddingGenerator(), new MongoDBRetrieverOptions
{
    CollectionName = Collection,
    VectorDimensions = SampleSettings.EmbeddingDimensions,
    MaxResults = 1,
    MandatoryFilter = MongoDBSearchFilter.Equal(ChunkRecord.TenantIdFieldName, Tenant),
});
await rag.EnsureIndexesAsync();   // Once, at deployment.

IReadOnlyList<MongoDBSearchResult> found = [];
await SampleSettings.WaitUntilFoundAsync(async () =>
{
    found = await rag.SearchAsync("How long do I have until an item can no longer be returned?");
    return found.Any(static result => result.Text.Contains("60 days"));
});
Console.WriteLine($"Found: {found[0].Text}");

async Task IngestAsync(string what, params SourceDocument[] documents)
{
    int stored = 0, unchanged = 0, deleted = 0;
    foreach (SourceDocument document in documents)
    {
        IngestionResult result = await pipeline.IngestAsync(document);
        stored += result.ChunksUpserted;
        unchanged += result.ChunksUnchanged;
        deleted += result.ChunksDeleted;
    }

    Console.WriteLine($"{what}: {stored} stored, {unchanged} unchanged, {deleted} deleted");
}
