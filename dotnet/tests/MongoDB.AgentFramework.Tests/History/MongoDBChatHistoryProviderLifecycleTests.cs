using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// Adversarial constructor/lifecycle tests for <see cref="MongoDBChatHistoryProvider"/>'s connection-string
/// constructor: proves every argument/option is validated entirely before an owned client is created, and that
/// an owned client created just before a later validation step fails (for example resolving the
/// database/collection) is still disposed even though no <see cref="MongoDBChatHistoryProvider"/> instance is ever
/// returned to the caller. Mirrors <c>MongoDBRAGProviderLifecycleTests</c>' equivalent coverage for the same
/// construction-exception-safety design. Every client is a real <see cref="MongoClient"/> with no server behind it,
/// so these run in the fast loop without Docker.
/// </summary>
public sealed class MongoDBChatHistoryProviderLifecycleTests
{
    [Fact]
    public async Task InjectedResourcesRemainCallerOwned()
    {
        var provider = new MongoDBChatHistoryProvider(LazyCollection.Create(), ValidOptions());

        await provider.DisposeAsync();
        await provider.DisposeAsync();

        Assert.False(provider.OwnsClient);
    }

    [Fact]
    public async Task ConnectionStringConstructorOwnsAndDisposesClientIdempotently()
    {
        MongoClient? created = null;
        var provider = new MongoDBChatHistoryProvider(
            UnreachableConnectionString(),
            "database",
            "messages",
            ValidOptions(),
            clientFactory: connectionString => created = new MongoClient(connectionString));

        Assert.True(provider.OwnsClient);
        await provider.DisposeAsync();
        await provider.DisposeAsync();

        // Disposing the provider disposed the client it created; a disposed MongoClient refuses any further use.
        Assert.NotNull(created);
        Assert.Throws<ObjectDisposedException>(() => created!.GetDatabase("database"));
    }

    [Fact]
    public void ConnectionStringConstructorDisposesOwnedClientWhenLaterValidationFails()
    {
        MongoClient? created = null;

        // "a.b" passes the provider's own name check, but the driver rejects a database name containing '.' when the
        // provider resolves its collection, after the owned client exists.
        Assert.Throws<ArgumentException>(() => new MongoDBChatHistoryProvider(
            UnreachableConnectionString(),
            "a.b",
            "messages",
            ValidOptions(),
            clientFactory: connectionString => created = new MongoClient(connectionString)));

        // The client was created by the factory before GetDatabase failed; since no MongoDBChatHistoryProvider
        // instance is ever returned to the caller, the constructor itself must dispose it or it would otherwise
        // leak. A disposed MongoClient refuses any further use.
        Assert.NotNull(created);
        using MongoClient client = created!;
        Assert.Throws<ObjectDisposedException>(() => client.GetDatabase("database"));
    }

    [Fact]
    public void ConnectionStringConstructorValidatesArgumentsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBChatHistoryProvider(
            UnreachableConnectionString(),
            databaseName: "   ",
            "messages",
            ValidOptions(),
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        // Argument validation that does not require a client runs first, so a validation failure never creates
        // (and therefore never needs to dispose) a client at all.
        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorValidatesOptionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        // MaxMessages is a "no client required" options failure that MongoDBChatHistoryProviderOptions.Validate()
        // (called from the chained collection constructor) would eventually catch -- but only after Connect had
        // already created and handed off an owned client, if options were re-validated there instead of before
        // client creation. Validate() must run entirely before the client is created, exactly like every other
        // client-independent argument, or this failure mode creates a client with nothing left to dispose it.
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBChatHistoryProvider(
            UnreachableConnectionString(),
            "database",
            "messages",
            ValidOptions() with { MaxMessages = 0 },
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void ConnectionStringConstructorRejectsNullOptionsBeforeCreatingAClient()
    {
        bool clientFactoryInvoked = false;

        Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(
            UnreachableConnectionString(),
            "database",
            "messages",
            options: null!,
            clientFactory: connectionString =>
            {
                clientFactoryInvoked = true;
                return new MongoClient(connectionString);
            }));

        Assert.False(clientFactoryInvoked);
    }

    [Fact]
    public void NullOptionsAreRejectedForTheInjectedCollectionConstructor()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(
            LazyCollection.Create(),
            options: null!));
    }

    [Fact]
    public void NullCollectionIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(
            collection: null!,
            ValidOptions()));
    }

    private static string UnreachableConnectionString() => LazyCollection.UnreachableConnectionString("history-lifecycle");

    private static MongoDBChatHistoryProviderOptions ValidOptions() =>
        new()
        {
            ApplicationId = "app",
            AgentId = "agent",
            SessionId = "session",
        };
}
