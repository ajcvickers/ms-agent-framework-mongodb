using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.AgentFramework.Tests.Observability;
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

    [Fact]
    public void NullDatabaseOrClientIsRejectedByEveryOverload()
    {
        var logger = new RecordingLogger<MongoDBChatHistoryProvider>();

        Assert.Equal("database", Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(
            (IMongoDatabase)null!, "messages", ValidOptions())).ParamName);
        Assert.Equal("database", Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(
            (IMongoDatabase)null!, "messages", ValidOptions(), logger)).ParamName);
        Assert.Equal("client", Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(
            (IMongoClient)null!, "database", "messages", ValidOptions())).ParamName);
        Assert.Equal("client", Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(
            (IMongoClient)null!, "database", "messages", ValidOptions(), logger)).ParamName);
        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void BlankDatabaseOrCollectionNamesAreRejectedByEveryOverload(string? blank)
    {
        IMongoDatabase database = LazyCollection.Create().Database;
        IMongoClient client = database.Client;
        var logger = new RecordingLogger<MongoDBChatHistoryProvider>();

        Assert.Contains("collectionName", Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBChatHistoryProvider(database, blank!, ValidOptions())).Message, StringComparison.Ordinal);
        Assert.Contains("collectionName", Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBChatHistoryProvider(database, blank!, ValidOptions(), logger)).Message, StringComparison.Ordinal);
        Assert.Contains("databaseName", Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBChatHistoryProvider(client, blank!, "messages", ValidOptions())).Message, StringComparison.Ordinal);
        Assert.Contains("databaseName", Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBChatHistoryProvider(client, blank!, "messages", ValidOptions(), logger)).Message, StringComparison.Ordinal);
        Assert.Contains("collectionName", Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBChatHistoryProvider(client, "database", blank!, ValidOptions())).Message, StringComparison.Ordinal);
        Assert.Contains("collectionName", Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBChatHistoryProvider(client, "database", blank!, ValidOptions(), logger)).Message, StringComparison.Ordinal);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void InvalidOptionsAreRejectedByTheDatabaseAndClientOverloads()
    {
        IMongoDatabase database = LazyCollection.Create().Database;

        Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(database, "messages", null!));
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBChatHistoryProvider(
            database, "messages", ValidOptions() with { MaxMessages = 0 }));
        Assert.Throws<ArgumentNullException>(() => new MongoDBChatHistoryProvider(
            database.Client, "database", "messages", null!));
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBChatHistoryProvider(
            database.Client, "database", "messages", ValidOptions() with { SessionId = " " }));
    }

    // The database and client overloads leave the injected resources caller-owned and pass the logger through: an
    // empty save finishes before any server call and logs its outcome.
    [Fact]
    public async Task DatabaseAndClientOverloadsAreCallerOwnedAndPassTheLoggerThrough()
    {
        IMongoDatabase database = LazyCollection.Create().Database;
        var databaseLogger = new RecordingLogger<MongoDBChatHistoryProvider>();
        var clientLogger = new RecordingLogger<MongoDBChatHistoryProvider>();
        await using var overDatabase = new MongoDBChatHistoryProvider(database, "messages", ValidOptions(), databaseLogger);
        await using var overClient = new MongoDBChatHistoryProvider(
            database.Client, "database", "messages", ValidOptions(), clientLogger);
        await using var overDatabaseNoLogger = new MongoDBChatHistoryProvider(database, "messages", ValidOptions());
        await using var overClientNoLogger = new MongoDBChatHistoryProvider(
            database.Client, "database", "messages", ValidOptions());

        await overDatabase.SaveMessagesAsync("session", []);
        await overClient.SaveMessagesAsync("session", []);
        await overDatabaseNoLogger.SaveMessagesAsync("session", []);
        await overClientNoLogger.SaveMessagesAsync("session", []);

        Assert.Single(databaseLogger.Entries);
        Assert.Single(clientLogger.Entries);
        Assert.False(overDatabase.OwnsClient);
        Assert.False(overClient.OwnsClient);
        Assert.False(overDatabaseNoLogger.OwnsClient);
        Assert.False(overClientNoLogger.OwnsClient);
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
