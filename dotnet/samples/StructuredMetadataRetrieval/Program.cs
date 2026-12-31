using System.ComponentModel;
using System.Text.Json.Serialization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;

// From a plain question to a safe filter: the model fills in a small plan, and the application's code makes the filter.

var rag = new MongoDBRetriever(SampleSettings.Database(), embeddingGenerator: null, new MongoDBRetrieverOptions
{
    CollectionName = "structured_metadata",
    SearchMode = MongoDBSearchMode.FullText,         // Needs no embedding model.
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
await rag.EnsureIndexesAsync();   // Once, at deployment.

const string Question = "Can someone fix my brakes for less than 50 euros?";
var planner = new ChatClientAgent(
    SampleSettings.ChatClient(),
    instructions: "Turn the customer's question into a search. Leave out what the question does not say.");
SearchPlan plan = (await planner.RunAsync<SearchPlan>(Question)).Result;
Console.WriteLine($"Question: {Question}");
Console.WriteLine($"Plan: {plan}");

foreach (MongoDBSearchResult result in await rag.SearchAsync(plan.Query, session: null, ToFilter(plan)))
{
    Console.WriteLine($"  {result.SourceName} ({result.Metadata["category"]}, {result.Metadata["price"]} euros): {result.Text}");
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
    [property: Description("The most the customer wants to pay, in euros.")] int? MaxPrice);

[JsonConverter(typeof(JsonStringEnumConverter<Category>))]
internal enum Category
{
    Repair,
    Part,
}
