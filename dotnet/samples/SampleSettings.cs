using System.ClientModel;
using System.Globalization;
using Microsoft.Extensions.AI;
using MongoDB.Driver;
using OpenAI;

/// <summary>What the samples connect to. Every setting is an environment variable with a default for servers on this machine.</summary>
internal static class SampleSettings
{
    public static IMongoDatabase Database() =>
        new MongoClient(Get("MONGODB_URI", "mongodb://localhost:27017/?directConnection=true"))
            .GetDatabase(Get("MONGODB_DATABASE", "agent_framework_samples"));

    /// <summary>Any server with an OpenAI-compatible API: LM Studio (the default), Ollama, OpenAI or Azure OpenAI.</summary>
    public static IChatClient ChatClient() => OpenAI().GetChatClient(Get("OPENAI_CHAT_MODEL", "qwen3.8-27b")).AsIChatClient();

    public static IEmbeddingGenerator<string, Embedding<float>> EmbeddingGenerator() =>
        OpenAI().GetEmbeddingClient(Get("OPENAI_EMBEDDING_MODEL", "text-embedding-nomic-embed-text-v1.5")).AsIEmbeddingGenerator();

    /// <summary>The length of the embedding model's vectors, which the vector index has to know.</summary>
    public static int EmbeddingDimensions => int.Parse(Get("OPENAI_EMBEDDING_DIMENSIONS", "768"), CultureInfo.InvariantCulture);

    /// <summary>
    /// Waits for a search to find what was just written: a search index follows a write after a moment. An application rarely
    /// has to wait, because nobody asks for a thing in the second in which it is stored.
    /// </summary>
    public static async Task WaitUntilFoundAsync(Func<Task<bool>> isFound)
    {
        for (int attempt = 0; !await isFound(); attempt++)
        {
            if (attempt == 60)
            {
                throw new TimeoutException("The search index did not get what was written within 30 seconds.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }
    }

    private static OpenAIClient OpenAI() => new(
        new ApiKeyCredential(Get("OPENAI_API_KEY", "not-needed-locally")),
        new OpenAIClientOptions
        {
            Endpoint = new Uri(Get("OPENAI_BASE_URL", "http://localhost:1234/v1")),
            NetworkTimeout = TimeSpan.FromMinutes(5),
        });

    private static string Get(string name, string otherwise) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : otherwise;
}
