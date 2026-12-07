using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

public sealed class HistoryTestDoublesTests
{
    [Fact]
    public async Task InFilterMatchesAnyListedId()
    {
        var state = new HistoryCollectionState();
        state.Documents.Add(new BsonDocument { { "_id", "a" }, { "_kind", "message" } });
        state.Documents.Add(new BsonDocument { { "_id", "b" }, { "_kind", "message" } });
        IMongoCollection<BsonDocument> collection = HistoryCollectionProxy.Create(state);

        using IAsyncCursor<BsonDocument> cursor = await collection.FindAsync(
            Builders<BsonDocument>.Filter.In("_id", ["a", "zzz"]),
            new FindOptions<BsonDocument, BsonDocument>());

        Assert.Equal(["a"], (await cursor.ToListAsync()).Select(d => d["_id"].AsString));
    }

    [Fact]
    public async Task TransactionRollsBackItsOwnInsertsAndCounterButKeepsOtherWriters()
    {
        var state = new HistoryCollectionState();
        IMongoCollection<BsonDocument> collection = HistoryCollectionProxy.Create(state);
        using IClientSessionHandle session = await collection.Database.Client.StartSessionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.WithTransactionAsync<bool>(
            async (txn, token) =>
            {
                await collection.FindOneAndUpdateAsync(
                    txn,
                    Builders<BsonDocument>.Filter.Eq("_id", "counter"),
                    Builders<BsonDocument>.Update.Inc("sequence", 2).SetOnInsert("_kind", "sequence"),
                    new FindOneAndUpdateOptions<BsonDocument, BsonDocument>
                    {
                        IsUpsert = true,
                        ReturnDocument = ReturnDocument.After,
                    },
                    token);
                await collection.InsertManyAsync(
                    txn,
                    [new BsonDocument { { "_id", "m1" }, { "_kind", "message" } }],
                    new InsertManyOptions { IsOrdered = true },
                    token);
                state.Documents.Add(new BsonDocument { { "_id", "outside" }, { "_kind", "message" } });
                throw new InvalidOperationException("boom");
            },
            cancellationToken: default));

        Assert.Equal(["outside"], state.Documents.Select(d => d["_id"].AsString));
    }

    [Fact]
    public async Task InsertManyOfAnExistingIdIsABulkDuplicateKeyError()
    {
        var state = new HistoryCollectionState();
        state.Documents.Add(new BsonDocument { { "_id", "m1" }, { "_kind", "message" } });
        IMongoCollection<BsonDocument> collection = HistoryCollectionProxy.Create(state);

        MongoBulkWriteException<BsonDocument> exception = await Assert.ThrowsAsync<MongoBulkWriteException<BsonDocument>>(
            () => collection.InsertManyAsync(
                [new BsonDocument { { "_id", "m1" }, { "_kind", "message" } }],
                new InsertManyOptions { IsOrdered = true }));

        Assert.Equal(ServerErrorCategory.DuplicateKey, Assert.Single(exception.WriteErrors).Category);
    }

    [Fact]
    public async Task UnsupportedTransactionsThrowTheConfiguredException()
    {
        var state = new HistoryCollectionState
        {
            TransactionsUnsupportedException = new NotSupportedException("Standalone servers do not support transactions."),
        };
        IMongoCollection<BsonDocument> collection = HistoryCollectionProxy.Create(state);
        using IClientSessionHandle session = await collection.Database.Client.StartSessionAsync();

        await Assert.ThrowsAsync<NotSupportedException>(() => session.WithTransactionAsync(
            (txn, token) => Task.FromResult(true), cancellationToken: default));
    }

    [Fact]
    public async Task ReadsOutsideATransactionDoNotSeeItsUncommittedInserts()
    {
        var state = new HistoryCollectionState();
        IMongoCollection<BsonDocument> collection = HistoryCollectionProxy.Create(state);
        using IClientSessionHandle session = await collection.Database.Client.StartSessionAsync();
        int visibleInsideBeforeCommit = -1;

        await session.WithTransactionAsync(
            async (txn, token) =>
            {
                await collection.InsertManyAsync(
                    txn,
                    [new BsonDocument { { "_id", "m1" }, { "_kind", "message" } }],
                    new InsertManyOptions { IsOrdered = true },
                    token);
                using IAsyncCursor<BsonDocument> outside = await collection.FindAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", "m1"),
                    new FindOptions<BsonDocument, BsonDocument>());
                visibleInsideBeforeCommit = (await outside.ToListAsync()).Count;
                return true;
            },
            cancellationToken: default);

        Assert.Equal(0, visibleInsideBeforeCommit);
        using IAsyncCursor<BsonDocument> after = await collection.FindAsync(
            Builders<BsonDocument>.Filter.Eq("_id", "m1"),
            new FindOptions<BsonDocument, BsonDocument>());
        Assert.Single(await after.ToListAsync());
    }
}
