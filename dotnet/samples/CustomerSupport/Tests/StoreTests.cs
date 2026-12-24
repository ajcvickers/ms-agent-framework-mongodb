using CustomerSupport.Stores;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

public sealed class StoreTests(SupportDatabase database) : SupportStoreTest(database)
{
    [Fact]
    public async Task HelpSearchFindsTheArticleThatAnswersTheQuestion()
    {
        string found = await EventuallyAsync(
            () => SearchHelpAsync("Are cracked rims covered by the wheel warranty?"),
            static found => found.Contains("\"source\"", StringComparison.Ordinal));

        string best = found.Split('\n').First(static line => line.StartsWith('{'));
        Assert.StartsWith("""{"source":"Wheel warranty","text":""", best, StringComparison.Ordinal);
    }

    // Each collection of conversations has a retention. Without a TTL index it would be a date that nothing acts on.
    [Theory]
    [InlineData("chat_history")]
    [InlineData("memories")]
    [InlineData("agent_sessions")]
    public async Task WhatTheAppKeepsAboutACustomerExpires(string collection)
    {
        List<BsonDocument> indexes = await (await Collection(collection).Indexes.ListAsync()).ToListAsync();

        Assert.Contains(indexes, static index => index["key"].AsBsonDocument.Contains("expires_at") && index.Contains("expireAfterSeconds"));
    }

    [Fact]
    public async Task InitializingAgainKeepsTheData()
    {
        IReadOnlyList<Order> before = await Store.GetOrdersAsync(Ines.Id);

        await using MongoSupportStore restarted = Reopen();
        await restarted.InitializeAsync();

        IReadOnlyList<Order> after = await restarted.GetOrdersAsync(Ines.Id);
        Assert.Equal(["SW-1001", "SW-1002", "SW-1003"], after.Select(static order => order.Number));
        Assert.Equal(before.Select(static order => order.PlacedAt), after.Select(static order => order.PlacedAt));
        Assert.Equal(54.00m, after[0].Total);
    }

    [Fact]
    public async Task ACustomerCannotSeeOrRefundAnotherCustomersOrder()
    {
        Assert.Null(await Store.GetOrderAsync(Ines.Id, "SW-1004"));

        RefundResult result = await new RefundService(Store).RequestAsync(Ines.Id, "SW-1004", "mine now");

        Assert.Null(result.Refund);
        Assert.NotNull(await Store.GetOrderAsync(Tomasz.Id, "SW-1004"));
    }
}
