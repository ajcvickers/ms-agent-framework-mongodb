using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

// From a plain question to a safe filter: the model fills in a small plan, and the application's code makes the filter.

IMongoDatabase database = SampleSettings.Database();
var rag = new MongoDBRetriever(database, embeddingGenerator: null, new MongoDBRetrieverOptions
{
    CollectionName = "structured_metadata",
    SearchMode = MongoDBSearchMode.FullText,         // Needs no embedding model.
    SearchAnalyzer = "lucene.english",               // "brake" also finds "brakes".
    FilterFieldNames = ["category", "price"],        // What the filter of one search may use. Index setup declares them.
    MetadataFieldNames = ["category", "price"],      // What a result brings along.
    MandatoryFilter = MongoDBSearchFilter.Equal("published", true),   // Holds whatever the plan says.
});

// Text is added before the index is made, so the index has it once it is ready.
await rag.AddChunksAsync(
[
    Chunk("Brake adjustment", "We adjust and centre your brakes while you wait.", Category.Repair, 25),
    Chunk("Brake overhaul", "New cables, new hoses and bled brakes.", Category.Repair, 140),
    Chunk("Brake pads", "Pads for rim and disc brakes.", Category.Part, 18),
]);

// Written by another part of the application, and not published yet. AddChunksAsync would refuse it, because no search could find it.
await database.GetCollection<BsonDocument>("structured_metadata").ReplaceOneAsync(
    new BsonDocument("_id", "Brake conversion"),
    new BsonDocument
    {
        ["_id"] = "Brake conversion",
        ["source"] = new BsonDocument { ["id"] = "Brake conversion", ["name"] = "Brake conversion" },
        ["text"] = "We replace your rim brakes with disc brakes.",
        ["category"] = "Repair",
        ["price"] = 45,
        ["published"] = false,
    },
    new ReplaceOptions { IsUpsert = true });
await rag.EnsureIndexesAsync();   // Once, at deployment.

const string Question = "Can someone fix my brakes for less than 50 euros?";
var planner = new ChatClientAgent(
    SampleSettings.ChatClient(),
    instructions: "Turn the customer's question into a search. Leave out what the question does not say.");
Console.WriteLine($"Question: {Question}");
SearchPlan plan = await PlanAsync();
Console.WriteLine($"Plan: {plan}");

foreach (MongoDBSearchResult result in await rag.SearchAsync(plan.Query, session: null, ToFilter(plan)))
{
    Console.WriteLine($"  {result.SourceName} ({result.Metadata["category"]}, {result.Metadata["price"]} euros): {result.Text}");
}

// A model can answer with something else than a plan, or leave out the words. The question itself is then what is searched for.
async Task<SearchPlan> PlanAsync()
{
    AgentResponse<SearchPlan> response = await planner.RunAsync<SearchPlan>(Question);
    try
    {
        SearchPlan plan = response.Result;
        return string.IsNullOrWhiteSpace(plan.Query) ? plan with { Query = Question } : plan;
    }
    catch (Exception exception) when (exception is JsonException or InvalidOperationException)
    {
        Console.WriteLine($"Not a plan: {response.Text}");
        return new SearchPlan(Question, Category: null, MaxPrice: null);
    }
}

// The model chooses values. Field names and operators are written here, and a category that does not exist is no Category.
static MongoDBSearchFilter? ToFilter(SearchPlan plan)
{
    List<MongoDBSearchFilter> filters = [];
    if (plan.Category is { } category)
    {
        filters.Add(MongoDBSearchFilter.Equal("category", $"{category}"));
    }

    if (plan.MaxPrice is { } price)
    {
        filters.Add(MongoDBSearchFilter.Range("price", minimum: null, maximum: (double)price));
    }

    return filters.Count switch { 0 => null, 1 => filters[0], _ => MongoDBSearchFilter.And([.. filters]) };
}

static MongoDBChunk Chunk(string name, string text, Category category, int price) => new()
{
    Id = name,
    SourceId = name,
    SourceName = name,
    Text = text,
    Metadata = new Dictionary<string, BsonValue> { ["category"] = $"{category}", ["price"] = price, ["published"] = true },
};

internal sealed record SearchPlan(
    [property: Description("The words to search for.")] string Query,
    [property: Description("Repair for work on a bicycle, Part for something to buy.")] Category? Category,
    [property: Description("The most the customer wants to pay, in euros.")] decimal? MaxPrice);

[JsonConverter(typeof(JsonStringEnumConverter<Category>))]
internal enum Category
{
    Repair,
    Part,
}
