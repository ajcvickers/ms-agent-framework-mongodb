using CustomerSupport.Stores;

namespace CustomerSupport.Tests;

public sealed class RefundTests(SupportDatabase database) : SupportStoreTest(database)
{
    [Fact]
    public async Task ASmallRefundIsPaidAtOnceAndOnlyOnce()
    {
        var refunds = new RefundService(Store);

        RefundResult first = await refunds.RequestAsync(Ines.Id, "SW-1001", "wrong size");
        RefundResult second = await refunds.RequestAsync(Ines.Id, "SW-1001", "again");

        Assert.Equal(RefundStatus.Refunded, first.Refund!.Status);
        Assert.Equal("automatic", first.Refund.DecidedBy);
        Assert.Null(second.Refund);
    }

    [Fact]
    public async Task AnOrderOutsideTheWindowIsNotRefunded() =>
        Assert.Null((await new RefundService(Store).RequestAsync(Ines.Id, "SW-1003", "too late")).Refund);

    [Theory]
    [InlineData(true, RefundStatus.Refunded)]
    [InlineData(false, RefundStatus.Rejected)]
    public async Task ALargeRefundWaitsForAManagerAcrossARestart(bool approved, RefundStatus expected)
    {
        RefundResult requested = await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking");
        Assert.Equal(RefundStatus.AwaitingApproval, requested.Refund!.Status);

        await using MongoSupportStore restarted = Reopen();
        Refund waiting = Assert.Single(await restarted.GetRefundsAsync(RefundStatus.AwaitingApproval));
        RefundResult decided = await new RefundService(restarted).DecideAsync(waiting.Id, approved, "maja");

        Assert.Equal(expected, decided.Refund!.Status);
        Assert.Equal("maja", decided.Refund.DecidedBy);
    }

    [Fact]
    public async Task TwoManagersDecidingAtOnceGiveOneDecision()
    {
        RefundResult requested = await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking");
        string id = requested.Refund!.Id;

        await Task.WhenAll(
            new RefundService(Store).DecideAsync(id, approved: true, "maja"),
            new RefundService(Store).DecideAsync(id, approved: false, "piotr"));

        Refund decided = (await Store.GetRefundAsync(id))!;
        Assert.Equal(decided.Status == RefundStatus.Refunded ? "maja" : "piotr", decided.DecidedBy);
        Assert.False(await Store.TryDecideRefundAsync(id, approved: true, "late"));
    }

    [Fact]
    public async Task ARefundWhoseProcessStoppedEarlyIsRecovered()
    {
        await Store.TryAddRefundAsync(new Refund("r-1", Ines.Id, "SW-1002", 489m, "crashed", RefundStatus.Requested, DateTimeOffset.UtcNow));

        await new RefundService(Store).RecoverAsync();

        Assert.Equal(RefundStatus.AwaitingApproval, (await Store.GetRefundAsync("r-1"))!.Status);
    }
}
