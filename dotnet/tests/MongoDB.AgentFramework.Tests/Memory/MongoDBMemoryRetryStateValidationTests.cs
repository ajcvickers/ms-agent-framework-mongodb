using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;
using System.Text.Json;

#pragma warning disable MAAI001

namespace MongoDB.AgentFramework.Tests.Memory;

/// <summary>
/// Fast-loop tests (no server, no Docker): the provider rejects a bad stored retry state before it touches the
/// collection, so a real collection with no server behind it is enough. A <see cref="FaultInjector"/> over it proves
/// no collection call was made.
/// </summary>
public sealed class MongoDBMemoryRetryStateValidationTests
{
    [Fact]
    public async Task FrameworkRejectsUnsupportedRetryStateWithMigrationGuidance()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector) = CreateProvider();
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new { Version = 99, Batches = new { } });
        session = new TestSession(
            AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        MongoDBConfigurationException exception =
            await Assert.ThrowsAsync<MongoDBConfigurationException>(
                async () => await provider.InvokedAsync(
                    new AIContextProvider.InvokedContext(
                        new StubAgent(),
                        session,
                        [new ChatMessage(ChatRole.User, "retry me")],
                        []),
                    default));

        Assert.Contains("migration", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(injector.Calls);
    }

    [Fact]
    public async Task FrameworkRejectsMalformedRetryStateWithoutDiscardingIt()
    {
        (MongoDBMemoryProvider provider, FaultInjector injector) = CreateProvider();
        var session = new TestSession();
        session.StateBag.SetValue(
            provider.StateKeys.Single(),
            new { Version = 1, Batches = new[] { "invalid" } });
        session = new TestSession(
            AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        MongoDBConfigurationException exception =
            await Assert.ThrowsAsync<MongoDBConfigurationException>(
                async () => await provider.InvokedAsync(
                    new AIContextProvider.InvokedContext(
                        new StubAgent(),
                        session,
                        [new ChatMessage(ChatRole.User, "retry me")],
                        []),
                    default));

        Assert.Contains(provider.StateKeys.Single(), exception.Message);
        Assert.Equal(1, session.StateBag.Count);
        Assert.Empty(injector.Calls);
    }

    private static (MongoDBMemoryProvider Provider, FaultInjector Injector) CreateProvider()
    {
        FaultInjector injector = FaultInjector.Over(LazyCollection.Create());
        var provider = new MongoDBMemoryProvider(
            injector.Collection,
            new RecordingEmbeddingGenerator(),
            3,
            new MongoDBMemoryProviderOptions
            {
                StateFactory = _ => new MongoDBMemoryProvider.State(new MongoDBMemoryScope(userId: "user")),
            });
        return (provider, injector);
    }
}

/// <summary>Shared by the Memory provider tests.</summary>
internal sealed class TestSession : AgentSession
{
    public TestSession()
    {
    }

    public TestSession(AgentSessionStateBag stateBag)
        : base(stateBag)
    {
    }
}

internal sealed class StubAgent : AIAgent
{
    protected override ValueTask<AgentSession> CreateSessionCoreAsync(
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedSession,
        JsonSerializerOptions? jsonSerializerOptions,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    protected override Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? options,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? options,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
