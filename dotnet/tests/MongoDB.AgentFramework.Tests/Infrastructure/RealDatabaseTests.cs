using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

[Trait("Category", "Integration")]
[Trait("Category", "integration-persistence")]
public sealed class RealDatabaseTests
{
    [Fact]
    public async Task DisposeDropsTheDatabaseAndDisposesTheClient()
    {
        RealDatabase db = await RealDatabase.CreateAsync(nameof(RealDatabaseTests));
        string name = db.Name;
        using var observer = new MongoClient(MongoTestEnvironment.Uri);
        try
        {
            // CreateAsync is the test's own database, never a view over a class's shared one (SharedDatabaseTests).
            Assert.False(db.IsShared);
            await db.Collection().InsertOneAsync(new BsonDocument("_id", 1));
            Assert.Contains(name, await (await observer.ListDatabaseNamesAsync()).ToListAsync());

            await db.DisposeAsync();

            Assert.DoesNotContain(name, await (await observer.ListDatabaseNamesAsync()).ToListAsync());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => db.Client.ListDatabaseNamesAsync());
        }
        finally
        {
            // Idempotent when the test passed; drops the database if an assertion failed first.
            await observer.DropDatabaseAsync(name);
            db.Client.Dispose();
        }
    }

    [Fact]
    public async Task DisposeStillDisposesTheClientWhenTheDropFails()
    {
        // A real client with no server behind it: the drop fails (server selection times out), not because the
        // client was disposed first, so only the finally block can dispose the client.
        // A unique appName gives this client its own driver cluster, so disposing it can't affect other tests.
        var client = new MongoClient(LazyCollection.UnreachableConnectionString("realdatabase"));
        var db = new RealDatabase(client, "unreachable");

        await Assert.ThrowsAsync<TimeoutException>(async () => await db.DisposeAsync());

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ListDatabaseNamesAsync());
    }
}
