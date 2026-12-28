using System.Runtime.CompilerServices;
using BehindTheScenes;
using CustomerSupport.Stores;
using CustomerSupport.Tests;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

[assembly: AssemblyFixture(typeof(AtlasLocal))]

namespace CustomerSupport.Tests;

/// <summary>
/// One Atlas Local container for the test run, at the image version the repo pins, or the running one that
/// CUSTOMER_SUPPORT_TESTS_URI names. Each test class has its own database either way.
/// </summary>
public sealed class AtlasLocal : IAsyncLifetime
{
    private IContainer? _container;

    public MongoClient Client { get; private set; } = null!;

    /// <summary>Sees the writes of <see cref="Client"/>, as in the app.</summary>
    public ActivityRecorder Recorder { get; } = new();

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("CUSTOMER_SUPPORT_TESTS_URI") is { Length: > 0 } running)
        {
            Client = Connect(running);
            return;
        }

        string image = File.ReadLines(FindUp("atlas-local-image.txt")).First(static line => line.Length > 0 && line[0] != '#').Trim();
        _container = new ContainerBuilder(image)
            .WithPortBinding(27017, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy())
            .Build();
        await _container.StartAsync();
        Client = Connect($"mongodb://127.0.0.1:{_container.GetMappedPublicPort(27017)}/?directConnection=true");
        await WaitForSearchAsync();
    }

    private MongoClient Connect(string uri)
    {
        var settings = MongoClientSettings.FromConnectionString(uri);
        Recorder.Watch(settings);
        return new MongoClient(settings);
    }

    // On a busy machine the container is healthy before its search service accepts connections.
    private async Task WaitForSearchAsync()
    {
        IMongoDatabase database = Client.GetDatabase("search_warm_up");
        await database.CreateCollectionAsync("documents");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await (await database.GetCollection<BsonDocument>("documents").SearchIndexes.ListAsync()).ToListAsync();
                return;
            }
            catch (MongoCommandException) when (attempt < 120)
            {
                await Task.Delay(500);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>The store as the app gets it: from the services that <c>AddMongoSupportStore</c> registers.</summary>
    public static MongoSupportStore OpenStore(
        IMongoClient client, IEmbeddingGenerator<string, Embedding<float>> embeddings, MongoSupportStoreOptions options) =>
        new ServiceCollection()
            .AddSingleton(client)
            .AddSingleton(embeddings)
            .AddMongoSupportStore(options)
            .BuildServiceProvider()
            .GetRequiredService<MongoSupportStore>();

    public MongoSupportStore OpenStore(string databaseName, WordEmbeddings embeddings, string model) => OpenStore(Client, embeddings, new MongoSupportStoreOptions
    {
        DatabaseName = databaseName,
        EmbeddingModel = model,
        EmbeddingDimensions = embeddings.Dimensions,
        // One shared word is enough for the stand-in embedder; none scores 0.5.
        MinMemoryScore = 0.55,
    });

    private static string FindUp(string name)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException(name);
    }
}

/// <summary>Stands in for the embedding model: texts that share words get similar vectors.</summary>
/// <param name="seed">Another seed is another model: the same text gets a vector that has nothing to do with the first.</param>
/// <param name="dimensions">The length of its vectors.</param>
/// <param name="failure">What every call fails with.</param>
public sealed class WordEmbeddings(uint seed = 0, int dimensions = 256, Exception? failure = null) : IEmbeddingGenerator<string, Embedding<float>>
{
    public int Dimensions => dimensions;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        failure is not null
            ? Task.FromException<GeneratedEmbeddings<Embedding<float>>>(failure)
            : Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(value => new Embedding<float>(Embed(value)))));

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private float[] Embed(string text)
    {
        var vector = new float[dimensions];
        vector[0] = 0.01f;
        foreach (string word in text.ToLowerInvariant().Split([' ', '.', ',', ':', '?', '!', '\n', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            uint hash = 2166136261 + seed;
            foreach (char character in word)
            {
                hash = (hash ^ character) * 16777619;
            }

            vector[hash % (uint)dimensions] += 1;
        }

        return vector;
    }
}

/// <summary>One answer of the scripted model: what it says and calls in one message, or how it fails.</summary>
public sealed class ScriptedReply(IReadOnlyList<AIContent> contents, Exception? failure = null, Task? after = null)
{
    public IReadOnlyList<AIContent> Contents => contents;

    public Exception? Failure => failure;

    /// <summary>What the model waits for before it answers.</summary>
    public Task After => after ?? Task.CompletedTask;

    public static implicit operator ScriptedReply(AIContent content) => new([content]);

    public static implicit operator ScriptedReply(AIContent[] contents) => new(contents);

    public static implicit operator ScriptedReply(Exception failure) => new([], failure);
}

/// <summary>Stands in for the chat model: replies from a script and records what it was sent.</summary>
public sealed class ScriptedModel(params ScriptedReply[] replies) : IChatClient
{
    private readonly Queue<ScriptedReply> _replies = new(replies);

    // Whoever waits for it must not run inside the model: a test that then blocks would keep the turn from ending.
    private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    /// <summary>Completes when a request was cancelled while the model was still answering.</summary>
    public Task Cancelled => _cancelled.Task;

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Add([.. messages]);
        ScriptedReply reply = _replies.Dequeue();
        try
        {
            await reply.After.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _cancelled.TrySetResult();
            throw;
        }

        return reply.Failure is null ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [.. reply.Contents])) : throw reply.Failure;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (ChatResponseUpdate update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
