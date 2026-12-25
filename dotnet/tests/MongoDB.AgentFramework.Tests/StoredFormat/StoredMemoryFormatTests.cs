using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Memory;
using MongoDB.AgentFramework.Tests.Observability;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.StoredFormat;

/// <summary>What Memory writes is what <c>Fixtures/stored</c> holds, and what it holds is found and not stored again.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-memory")]
public sealed class StoredMemoryFormatTests : MemoryRealServerTestBase
{
    private static readonly MongoDBMemoryScope Scope =
        new("app", agentId: "agent", userId: "user", sessionId: "session", tenantId: "tenant");

    [Fact]
    public async Task MemoryWritesTheStoredFormat()
    {
        await using MongoDBMemoryProvider provider = Provider();

        Assert.Equal(2, await provider.StoreAsync(Messages(), Scope));

        List<BsonDocument> stored = await AllDocumentsAsync();
        StoredFixture.AssertStoredAs(
            "memory", stored.Single(static d => d.Contains("message_id")), "created_at", "expires_at");
        StoredFixture.AssertStoredAs(
            "memory-without-id", stored.Single(static d => !d.Contains("message_id")), "created_at", "expires_at");
    }

    [Fact]
    [FreshDatabase("It creates a search index.")]
    public async Task MemoryFindsStoredMemoriesAndDoesNotStoreThemAgain()
    {
        await PrepareAsync();
        await using MongoDBMemoryProvider provider = Provider();
        await EnsureQueryableIndexAsync(provider);
        await Collection.InsertManyAsync([StoredFixture.Read("memory"), StoredFixture.Read("memory-without-id")]);

        IReadOnlyList<MongoDBMemorySearchResult> found = await SearchUntilAsync(provider, "bike", Scope, expected: 2);

        Assert.Equal(
            ["I ride a gravel bike", "Noted: a gravel bike"],
            found.Select(static result => result.Message.Text).OrderBy(static text => text, StringComparer.Ordinal));
        Assert.Equal(0, await provider.StoreAsync(Messages(), Scope));
        Assert.Equal(2, (await AllDocumentsAsync()).Count);
    }

    /// <summary>Builds from before memories had a version stored the same document without one.</summary>
    [Fact]
    [FreshDatabase("It creates a search index.")]
    public async Task AMemoryWithoutASchemaVersionIsReadAsTheFirst()
    {
        await PrepareAsync();
        await using MongoDBMemoryProvider provider = Provider();
        await EnsureQueryableIndexAsync(provider);
        BsonDocument memory = StoredFixture.Read("memory");
        memory.Remove("schema_version");
        await Collection.InsertOneAsync(memory);

        Assert.Equal(
            "I ride a gravel bike", Assert.Single(await SearchUntilAsync(provider, "bike", Scope)).Message.Text);
    }

    [Fact]
    [FreshDatabase("It creates a search index.")]
    public async Task AMemoryOfAnotherSchemaVersionIsNotReadButCanBeListedAndDeleted()
    {
        await PrepareAsync();
        var logger = new RecordingLogger<MongoDBMemoryProvider>();
        await using MongoDBMemoryProvider provider = Provider(logger);
        await EnsureQueryableIndexAsync(provider);
        BsonDocument readable = StoredFixture.Read("memory");
        BsonDocument newer = StoredFixture.Read("memory-without-id");
        newer["schema_version"] = 2;
        await Collection.InsertOneAsync(readable);
        await SearchUntilAsync(provider, "bike", Scope);
        await Collection.InsertOneAsync(newer);

        // The search finds both once the index has caught up, and says so.
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        IReadOnlyList<MongoDBMemorySearchResult> found;
        do
        {
            Assert.True(DateTime.UtcNow < deadline, "The search did not find the newer memory within 30 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            found = await provider.SearchAsync("bike", Scope, exact: true);
        }
        while (found.Count == 1 && LeftOut(logger).Count == 0);

        Assert.Equal(readable["_id"], Assert.Single(found).MemoryId);
        Assert.Contains("another version of the package", Assert.Single(LeftOut(logger)), StringComparison.Ordinal);

        Assert.Equal(1, await provider.DeleteByIdAsync(readable["_id"].AsString, Scope));
        MongoDBMappingException exception = await UntilTheSearchFailsAsync(provider);
        Assert.Contains(
            "has schema_version 2, but this version of MongoDB.AgentFramework reads 1", exception.Message, StringComparison.Ordinal);

        MongoDBMemoryMetadata listed = Assert.Single((await provider.ListAsync(Scope)).Items);
        Assert.Equal(newer["_id"], listed.MemoryId);
        Assert.Equal(1, await provider.DeleteByIdAsync(listed.MemoryId, Scope));
        Assert.Empty(await AllDocumentsAsync());
    }

    private static List<string> LeftOut(RecordingLogger<MongoDBMemoryProvider> logger) =>
        [
            .. logger.Entries
                .Where(static entry => entry.Level == LogLevel.Warning && entry.Message.Contains("left out", StringComparison.Ordinal))
                .Select(static entry => entry.Message),
        ];

    // Until the index has caught up with the delete, the search still finds the other memory's entry, or nothing.
    private static async Task<MongoDBMappingException> UntilTheSearchFailsAsync(MongoDBMemoryProvider provider)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            try
            {
                await provider.SearchAsync("bike", Scope, exact: true);
            }
            catch (MongoDBMappingException exception)
            {
                return exception;
            }

            Assert.True(DateTime.UtcNow < deadline, "The search did not fail within 30 s.");
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private MongoDBMemoryProvider Provider(ILogger<MongoDBMemoryProvider>? logger = null) =>
        CreateProvider(options: new() { NumCandidates = 10, Retention = TimeSpan.FromDays(1) }, logger: logger);

    private static ChatMessage[] Messages() =>
    [
        new(ChatRole.User, "I ride a gravel bike") { MessageId = "message-1", AuthorName = "Ada" },
        new(ChatRole.Assistant, "Noted: a gravel bike"),
    ];
}
