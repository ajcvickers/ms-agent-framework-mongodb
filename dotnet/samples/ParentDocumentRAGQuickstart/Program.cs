using System.Globalization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.AgentFramework.Samples.Ingestion;
using MongoDB.Bson;
using MongoDB.Driver;

// Parent-document RAG: small chunks are searched, because a short text is found more precisely, and the model is given the
// whole document of a chunk that matched, because the chunk alone can leave out what matters.

const string Tenant = "spokewright";
const string Collection = "parent_document_rag";

IMongoDatabase database = SampleSettings.Database();
IMongoCollection<BsonDocument> collection = database.GetCollection<BsonDocument>(Collection);
IEmbeddingGenerator<string, Embedding<float>> embeddings = SampleSettings.EmbeddingGenerator();

var store = new MongoChunkStore(collection);
await store.EnsureIndexesAsync();   // Once, at deployment, as for the search index below.
var pipeline = new ParentDocumentIngestionPipeline(
    store,
    new BatchEmbedder(embeddings, SampleSettings.EmbeddingDimensions),
    new ChunkingOptions { WindowSize = 80, OverlapSize = 15 });

// Text is added before the index is made, so the index has it once it is ready.
await pipeline.IngestAsync(new SourceDocument(
    Tenant,
    SourceId: "brakes",
    Title: "Brake service",
    Content: "Worn brake pads are replaced free of charge in the first year. Bring the receipt, and allow half an hour. " +
        "We look at the cables and the discs as well. All of this holds for every bicycle we sold, except on race bikes."));
await pipeline.IngestAsync(new SourceDocument(
    Tenant, SourceId: "delivery", Title: "Delivery", Content: "Orders placed before noon are sent the same day."));

var chunks = new MongoDBRetriever(database, embeddings, new MongoDBRetrieverOptions
{
    CollectionName = Collection,
    VectorDimensions = SampleSettings.EmbeddingDimensions,
    MaxResults = 1,
    MetadataFieldNames = [ChunkRecord.ParentIdFieldName],
    MandatoryFilter = MongoDBSearchFilter.And(
        MongoDBSearchFilter.Equal(ChunkRecord.TenantIdFieldName, Tenant),
        MongoDBSearchFilter.Equal(ChunkRecord.RecordTypeFieldName, ChunkRecord.ChildRecordType)),
});
await chunks.EnsureIndexesAsync();   // Once, at deployment.

// The documents are read with the same tenant as the chunks, and no more of them than fits the limits.
var documents = new ParentDocumentRetriever(
    new MongoDBRetrieverChildChunkSearcher(chunks),
    new MongoParentLookup(collection),
    Tenant,
    maxParents: 3,
    contextBounding: new ParentContextBoundingOptions { MaxCharactersPerParent = 4_000, MaxTotalContextCharacters = 8_000 });

var agent = new ChatClientAgent(SampleSettings.ChatClient(), new ChatClientAgentOptions
{
    ChatOptions = new ChatOptions { Instructions = "Answer the customers of a bicycle shop from the passages, in one sentence." },
    AIContextProviders = [new TextSearchProvider(SearchAsync)],
});

// No chunk has the whole answer: the rule is at the start of the document and its exception at the end.
const string Question = "I have a race bike. Are worn brake pads replaced free of charge?";
Console.WriteLine($"User: {Question}");
Console.WriteLine($"Agent: {await agent.RunAsync(Question)}");

async Task<IEnumerable<TextSearchProvider.TextSearchResult>> SearchAsync(string query, CancellationToken cancellationToken)
{
    IReadOnlyList<ParentSearchResult> found = await documents.SearchAsync(query, cancellationToken);
    foreach (ParentSearchResult document in found)
    {
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Matched a chunk of '{document.SourceName}' ({document.BestChildScore:0.00}); the model gets all {document.Content.Length} characters."));
    }

    return found.Select(static document => new TextSearchProvider.TextSearchResult
    {
        SourceName = document.SourceName,
        SourceLink = document.SourceUrl,
        Text = document.Content,
    });
}
