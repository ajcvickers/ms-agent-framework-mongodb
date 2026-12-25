using System.ClientModel;
using System.Text;
using CustomerSupport;
using CustomerSupport.Stores;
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

builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(
    builder.Configuration.GetConnectionString("mongodb") ?? throw new InvalidOperationException("Set ConnectionStrings:mongodb.")));
builder.Services.AddSingleton<ISupportStore>(services => new MongoSupportStore(
    services.GetRequiredService<IMongoClient>(),
    services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
    new MongoSupportStoreOptions
    {
        EmbeddingModel = models["Embedding"]!,
        EmbeddingDimensions = models.GetValue<int>("EmbeddingDimensions"),
        MinMemoryScore = models.GetValue<double?>("MinMemoryScore"),
        CheckpointSigningKey = Encoding.UTF8.GetBytes(
            builder.Configuration["Checkpoints:SigningKey"] ?? throw new InvalidOperationException("Set Checkpoints:SigningKey.")),
    }));
builder.Services.AddSingleton(services => new RefundService(
    services.GetRequiredService<ISupportStore>(), logger: services.GetRequiredService<ILogger<RefundService>>()));
builder.Services.AddSingleton<StoreSetup>();
builder.Services.AddHostedService(static services => services.GetRequiredService<StoreSetup>());

var app = builder.Build();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
