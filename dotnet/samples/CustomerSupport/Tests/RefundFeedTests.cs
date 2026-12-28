using System.Collections.Concurrent;
using MongoDB.Bson;

namespace CustomerSupport.Tests;

/// <summary>Pages hear about a refund that any process changed.</summary>
public sealed class RefundFeedTests(SupportDatabase database) : SupportAppTest(database)
{
    [Fact]
    public async Task ChangesMadeByAnotherProcessAreReportedForTheirCustomerOnly()
    {
        using RefundFeed feed = await StartFeedAsync(App);
        ConcurrentQueue<string?> reported = Report(feed);
        RefundService elsewhere = Refunds(Reopen());

        string id = (await elsewhere.RequestAsync(Ines.Id, "SW-1002", "broken spokes")).Refund!.Id;
        await ReportedAsync(reported, Ines.Id);
        reported.Clear();
        await elsewhere.DecideAsync(id, approved: true, "maja");
        await ReportedAsync(reported, Ines.Id);

        Assert.All(reported, static customer => Assert.Equal(Ines.Id, customer));
        await feed.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ADeletedRefundIsReportedForEveryoneBecauseNobodyKnowsWhoseItWas()
    {
        await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes");
        using RefundFeed feed = await StartFeedAsync(App);
        ConcurrentQueue<string?> reported = Report(feed);

        await Collection("refunds").DeleteManyAsync(new BsonDocument());

        await ReportedAsync(reported, null);
        await feed.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFeedGoesOnAfterItsStreamEndedOrFailed(bool failed)
    {
        using RefundFeed feed = await StartFeedAsync(App);
        ConcurrentQueue<string?> reported = Report(feed);

        if (failed)
        {
            // Not a refund that can be read, so following the changes throws.
            await Collection("refunds").InsertOneAsync(new BsonDocument { { "_id", "unreadable" }, { "Amount", "a lot" } });
        }
        else
        {
            // Ends every change stream on the collection.
            await Collection("refunds").Database.DropCollectionAsync("refunds");
        }

        int number = 0;
        await EventuallyAsync(
            async () =>
            {
                await App.Shop.TryAddRefundAsync(new Refund($"r-{++number}", Ines.Id, $"SW-{number}", 1m, "", RefundStatus.Refunded, DateTimeOffset.UtcNow));
                return reported.Contains(Ines.Id);
            },
            static seen => seen);
        await feed.StopAsync(CancellationToken.None);
    }

    private static ConcurrentQueue<string?> Report(RefundFeed feed)
    {
        var reported = new ConcurrentQueue<string?>();
        feed.Changed += reported.Enqueue;
        return reported;
    }

    private static Task ReportedAsync(ConcurrentQueue<string?> reported, string? customerId) =>
        EventuallyAsync(() => Task.FromResult(reported.Contains(customerId)), static seen => seen);
}
