using System.Runtime.CompilerServices;
using CustomerSupport.Stores;
using CustomerSupport.Tests;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.AI;
using MongoDB.Driver;

[assembly: AssemblyFixture(typeof(AtlasLocal))]

namespace CustomerSupport.Tests;

/// <summary>One Atlas Local container for the test run, at the image version the repo pins.</summary>
public sealed class AtlasLocal : IAsyncLifetime
{
    private IContainer? _container;

    public MongoClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        string image = File.ReadLines(FindUp("atlas-local-image.txt")).First(static line => line.Length > 0 && line[0] != '#').Trim();
        _container = new ContainerBuilder(image)
            .WithPortBinding(27017, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy())
            .Build();
        await _container.StartAsync();
        Client = new MongoClient($"mongodb://127.0.0.1:{_container.GetMappedPublicPort(27017)}/?directConnection=true");
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    public MongoSupportStore OpenStore(string databaseName) => new(Client, new WordEmbeddings(), new MongoSupportStoreOptions
    {
        DatabaseName = databaseName,
        EmbeddingDimensions = WordEmbeddings.Dimensions,
        CheckpointSigningKey = new byte[32],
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
public sealed class WordEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 256;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(static value => new Embedding<float>(Embed(value)))));

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        vector[0] = 0.01f;
        foreach (string word in text.ToLowerInvariant().Split([' ', '.', ',', ':', '?', '!', '\n', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            uint hash = 2166136261;
            foreach (char character in word)
            {
                hash = (hash ^ character) * 16777619;
            }

            vector[hash % Dimensions] += 1;
        }

        return vector;
    }
}

/// <summary>Stands in for the chat model: replies from a script and records what it was sent.</summary>
public sealed class ScriptedModel(params AIContent[] replies) : IChatClient
{
    private readonly Queue<AIContent> _replies = new(replies);

    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Add([.. messages]);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [_replies.Dequeue()])));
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
