using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class LostCommitReplyTests : IAsyncLifetime
{
    private RealDatabase _db = null!;

    public async ValueTask InitializeAsync() =>
        _db = await RealDatabase.CreateAsync(nameof(LostCommitReplyTests));

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public async Task ATransactionCommitsOnTheServerButTheCallerSeesAConnectionFailure()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        await _db.Database.CreateCollectionAsync("records");
        IMongoCollection<BsonDocument> wrapped = LostCommitReply.Wrap(FaultInjector.Over(real).Collection);
        using IClientSessionHandle session = await wrapped.Database.Client.StartSessionAsync();

        await Assert.ThrowsAsync<MongoConnectionException>(() =>
            session.WithTransactionAsync<object?>(
                async (handle, token) =>
                {
                    await wrapped.InsertOneAsync(handle, new BsonDocument("_id", 1), cancellationToken: token);
                    return null;
                }));

        Assert.Equal(1, await real.CountDocumentsAsync(new BsonDocument()));
    }

    [Fact]
    public async Task ACollectionDerivedThroughWithWriteConcernStillLosesTheCommitReply()
    {
        IMongoCollection<BsonDocument> real = _db.Collection();
        await _db.Database.CreateCollectionAsync("records");
        IMongoCollection<BsonDocument> derived = LostCommitReply
            .Wrap(FaultInjector.Over(real).Collection)
            .WithWriteConcern(WriteConcern.WMajority);
        using IClientSessionHandle session = await derived.Database.Client.StartSessionAsync();

        await Assert.ThrowsAsync<MongoConnectionException>(() =>
            session.WithTransactionAsync<object?>(
                async (handle, token) =>
                {
                    await derived.InsertOneAsync(handle, new BsonDocument("_id", 1), cancellationToken: token);
                    return null;
                }));

        Assert.Equal(1, await real.CountDocumentsAsync(new BsonDocument()));
    }
}
