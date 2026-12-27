using System.Collections.Concurrent;
using CustomerSupport.Stores;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;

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

        MongoSupportStore restarted = Reopen();
        Refund waiting = Assert.Single(await restarted.GetRefundsAsync(RefundStatus.AwaitingApproval));
        RefundResult decided = await new RefundService(restarted).DecideAsync(waiting.Id, approved, "maja");

        Assert.Equal(expected, decided.Refund!.Status);
        Assert.Equal("maja", decided.Refund.DecidedBy);
    }

    [Fact]
    public async Task TwoManagersDecidingAtOnceGiveOneDecisionAndAtMostOnePayment()
    {
        // Either can win, so once would prove little.
        for (int round = 0; round < 8; round++)
        {
            var paid = new ConcurrentQueue<string>();
            string id = (await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;

            await Task.WhenAll(
                Service(paid).DecideAsync(id, approved: true, "maja"),
                Service(paid).DecideAsync(id, approved: false, "piotr"));

            Refund decided = (await Store.GetRefundAsync(id))!;
            Assert.Equal(decided.Status == RefundStatus.Refunded ? "maja" : "piotr", decided.DecidedBy);
            Assert.Equal(decided.Status == RefundStatus.Refunded ? [id] : [], paid);
            Assert.False(await Store.TryDecideRefundAsync(id, approved: true, "late", DateTimeOffset.UtcNow));
            await Collection("refunds").DeleteManyAsync(new BsonDocument());
        }
    }

    [Fact]
    public async Task ADecisionIsFinalBeforeTheMoneyMoves()
    {
        string id = (await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
        var approving = new RefundService(Store, pay: async (_, _) => await new RefundService(Store).DecideAsync(id, approved: false, "piotr"));

        RefundResult decided = await approving.DecideAsync(id, approved: true, "maja");

        Assert.Equal((RefundStatus.Refunded, "maja"), (decided.Refund!.Status, decided.Refund.DecidedBy));
    }

    [Fact]
    public async Task APaymentThatFailedAfterTheApprovalIsMadeLater()
    {
        string id = (await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => FailingToPay().DecideAsync(id, approved: true, "maja"));
        Assert.Equal(RefundStatus.Approved, (await Store.GetRefundAsync(id))!.Status);

        var paid = new ConcurrentQueue<string>();
        await Service(paid, Later()).RecoverAsync();

        Refund refund = (await Store.GetRefundAsync(id))!;
        Assert.Equal((RefundStatus.Refunded, "maja"), (refund.Status, refund.DecidedBy));
        Assert.Equal([id], paid);
    }

    [Fact]
    public async Task TheCustomerIsToldThatARefundIsUnderWayWhenItsPaymentFails()
    {
        RefundResult requested = await FailingToPay().RequestAsync(Ines.Id, "SW-1001", "wrong size");

        Assert.Equal(RefundStatus.Approved, requested.Refund!.Status);
        Assert.Contains("is approved", requested.Message, StringComparison.Ordinal);
        RefundResult again = await new RefundService(Store).RequestAsync(Ines.Id, "SW-1001", "again");
        Assert.Null(again.Refund);
        Assert.Contains("already has a refund", again.Message, StringComparison.Ordinal);
        Assert.Contains("is approved", again.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefundApprovedLateIsNotTakenForAStuckOneWhileItIsBeingPaid()
    {
        string id = (await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
        var paid = new ConcurrentQueue<string>();
        var approving = new RefundService(Store, Later(), async (refund, _) =>
        {
            paid.Enqueue(refund.Id);
            if (paid.Count == 1)
            {
                await Service(paid, Later()).RecoverAsync();
            }
        });

        await approving.DecideAsync(id, approved: true, "maja");

        Assert.Equal([id], paid);
    }

    [Fact]
    public async Task ARefundWhoseProcessStoppedEarlyIsRecovered()
    {
        await Store.TryAddRefundAsync(Stuck("r-1", "SW-1002", 489m));

        await new RefundService(Store, Later()).RecoverAsync();

        Assert.Equal(RefundStatus.AwaitingApproval, (await Store.GetRefundAsync("r-1"))!.Status);
    }

    [Fact]
    public async Task ARefundThatIsBeingProcessedRightNowIsNotRecovered()
    {
        await Store.TryAddRefundAsync(Stuck("r-1", "SW-1002", 489m));

        await new RefundService(Store).RecoverAsync();

        Assert.Equal(RefundStatus.Requested, (await Store.GetRefundAsync("r-1"))!.Status);
    }

    [Fact]
    public async Task ARefundThatCannotBeRecoveredDoesNotHoldUpTheOthers()
    {
        await Store.TryAddRefundAsync(Stuck("r-1", "SW-1001", 54m));
        await Store.TryAddRefundAsync(Stuck("r-2", "SW-1002", 489m));

        await Assert.ThrowsAsync<AggregateException>(() => FailingToPay(Later()).RecoverAsync());

        Assert.Equal(RefundStatus.Approved, (await Store.GetRefundAsync("r-1"))!.Status);
        Assert.Equal(RefundStatus.AwaitingApproval, (await Store.GetRefundAsync("r-2"))!.Status);
    }

    private static Refund Stuck(string id, string orderNumber, decimal amount) =>
        new(id, Ines.Id, orderNumber, amount, "crashed", RefundStatus.Requested, DateTimeOffset.UtcNow);

    private static FakeTimeProvider Later() => new(DateTimeOffset.UtcNow.AddMinutes(2));

    private RefundService Service(ConcurrentQueue<string> paid, TimeProvider? clock = null) => new(Store, clock, (refund, _) =>
    {
        paid.Enqueue(refund.Id);
        return Task.CompletedTask;
    });

    private RefundService FailingToPay(TimeProvider? clock = null) =>
        new(Store, clock, static (_, _) => throw new HttpRequestException("The payment service is down."));
}
