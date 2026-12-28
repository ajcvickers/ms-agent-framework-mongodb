using System.ClientModel;
using BehindTheScenes;
using CustomerSupport;
using CustomerSupport.Web;
using CustomerSupport.Web.Components;
using Microsoft.Extensions.AI;
using MongoDB.Driver;
using OpenAI;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// Any OpenAI-compatible endpoint works: LM Studio (the default), Ollama, OpenAI or Azure OpenAI.
IConfigurationSection models = builder.Configuration.GetRequiredSection("Models");
OpenAIClient Connect(string? endpoint) => new(
    new ApiKeyCredential(models["ApiKey"]!),
    new OpenAIClientOptions { Endpoint = new Uri(endpoint ?? models["Endpoint"]!), NetworkTimeout = TimeSpan.FromMinutes(5) });
builder.Services.AddChatClient(Connect(null).GetChatClient(models["Chat"]!).AsIChatClient());
builder.Services.AddEmbeddingGenerator(
    Connect(models["EmbeddingEndpoint"]).GetEmbeddingClient(models["Embedding"]!).AsIEmbeddingGenerator());

// Shows on the pages what each turn searched, called and wrote.
builder.Services.AddSingleton<ActivityRecorder>();
builder.Services.AddSingleton<IMongoClient>(services =>
{
    var settings = MongoClientSettings.FromConnectionString(
        builder.Configuration.GetConnectionString("mongodb") ?? throw new InvalidOperationException("Set ConnectionStrings:mongodb."));
    services.GetRequiredService<ActivityRecorder>().Watch(settings);
    return new MongoClient(settings);
});
builder.Services.AddCustomerSupport(new CustomerSupportOptions
{
    EmbeddingModel = models["Embedding"]!,
    EmbeddingDimensions = models.GetValue<int>("EmbeddingDimensions"),
    MinMemoryScore = models.GetValue<double?>("MinMemoryScore"),
});
builder.Services.AddScoped<SignedIn>();
builder.Services.AddSingleton<SetupService>();
builder.Services.AddHostedService(static services => services.GetRequiredService<SetupService>());

var app = builder.Build();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
