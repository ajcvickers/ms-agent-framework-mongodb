using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

public sealed class RefundTests(SupportDatabase database) : SupportAppTest(database)
{
    [Fact]
    public async Task ASmallRefundIsPaidAtOnceAndOnlyOnce()
    {
        var refunds = Refunds(App);

        RefundResult first = await refunds.RequestAsync(Ines.Id, "SW-1001", "wrong size");
        RefundResult second = await refunds.RequestAsync(Ines.Id, "SW-1001", "again");

        Assert.Equal(RefundStatus.Refunded, first.Refund!.Status);
        Assert.Equal("automatic", first.Refund.DecidedBy);
        Assert.Null(second.Refund);
    }

    [Fact]
    public async Task AnOrderOutsideTheWindowIsNotRefunded() =>
        Assert.Null((await Refunds(App).RequestAsync(Ines.Id, "SW-1003", "too late")).Refund);

    [Theory]
    [InlineData(true, RefundStatus.Refunded)]
    [InlineData(false, RefundStatus.Rejected)]
    public async Task ALargeRefundWaitsForAManagerAcrossARestart(bool approved, RefundStatus expected)
    {
        RefundResult requested = await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking");
        Assert.Equal(RefundStatus.AwaitingApproval, requested.Refund!.Status);

        SupportApp restarted = Reopen();
        Refund waiting = Assert.Single(await restarted.Shop.GetRefundsAsync(RefundStatus.AwaitingApproval));
        RefundResult decided = await Refunds(restarted).DecideAsync(waiting.Id, approved, "maja");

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
            string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;

            await Task.WhenAll(
                Service(paid).DecideAsync(id, approved: true, "maja"),
                Service(paid).DecideAsync(id, approved: false, "piotr"));

            Refund decided = (await App.Shop.GetRefundAsync(id))!;
            Assert.Equal(decided.Status == RefundStatus.Refunded ? "maja" : "piotr", decided.DecidedBy);
            Assert.Equal(decided.Status == RefundStatus.Refunded ? [id] : [], paid);
            Assert.False(await App.Shop.TryDecideRefundAsync(id, approved: true, "late", DateTimeOffset.UtcNow));
            await Collection("refunds").DeleteManyAsync(new BsonDocument());
        }
    }

    [Theory]
    [InlineData(true, RefundStatus.Refunded)]
    [InlineData(false, RefundStatus.Rejected)]
    public async Task ARefundThatLostItsPausedWorkflowCanStillBeDecided(bool approved, RefundStatus expected)
    {
        var paid = new ConcurrentQueue<string>();
        string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
        await App.Checkpoints.ForUser(Ines.Id).DeleteAllCheckpointsAsync();

        RefundResult decided = await Service(paid).DecideAsync(id, approved, "maja");

        Assert.Equal((expected, "maja"), (decided.Refund!.Status, decided.Refund.DecidedBy));
        Assert.Equal(approved ? [id] : [], paid);
    }

    [Theory]
    [InlineData(true, RefundStatus.Refunded)]
    [InlineData(false, RefundStatus.Rejected)]
    public async Task ARefundThatWaitedWhileTheWorkflowWasChangedCanStillBeDecided(bool approved, RefundStatus expected)
    {
        var paid = new ConcurrentQueue<string>();
        string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
        // As an earlier version of the app left it, whose first step had another name.
        IMongoCollection<BsonDocument> checkpoints = Collection("workflow_checkpoints");
        int changes = 0;
        foreach (BsonDocument stored in await checkpoints.Find(new BsonDocument("user_id", Ines.Id)).ToListAsync())
        {
            string changed = stored.ToJson().Replace("\"assess\"", "\"check\"", StringComparison.Ordinal);
            changes += changed == stored.ToJson() ? 0 : 1;
            await checkpoints.ReplaceOneAsync(new BsonDocument("_id", stored["_id"]), BsonDocument.Parse(changed));
        }

        Assert.NotEqual(0, changes);

        RefundResult decided = await Service(paid).DecideAsync(id, approved, "maja");

        Assert.Equal((expected, "maja"), (decided.Refund!.Status, decided.Refund.DecidedBy));
        Assert.Equal(approved ? [id] : [], paid);
    }

    // A small refund, which a workflow that started again would pay at once: as if the limit had been raised while it waited.
    [Fact]
    public async Task ARejectedRefundIsNotPaidWhenItsWorkflowIsGone()
    {
        var paid = new ConcurrentQueue<string>();
        string id = NewId();
        Assert.True(await App.Shop.TryAddRefundAsync(new Refund(
            id, Ines.Id, "SW-1001", RefundService.AutomaticLimit, "wrong size", RefundStatus.Requested, DateTimeOffset.UtcNow)));
        await App.Shop.PauseRefundAsync(id, "gone", "gone");

        RefundResult decided = await Service(paid).DecideAsync(id, approved: false, "maja");

        Assert.Equal((RefundStatus.Rejected, "maja"), (decided.Refund!.Status, decided.Refund.DecidedBy));
        Assert.Empty(paid);
    }

    [Fact]
    public async Task TwoManagersDecidingAtOnceAboutALostWorkflowGiveOneDecisionAndAtMostOnePayment()
    {
        for (int round = 0; round < 8; round++)
        {
            var paid = new ConcurrentQueue<string>();
            string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
            await App.Checkpoints.ForUser(Ines.Id).DeleteAllCheckpointsAsync();

            await Task.WhenAll(
                Service(paid).DecideAsync(id, approved: true, "maja"),
                Service(paid).DecideAsync(id, approved: false, "piotr"));

            Refund decided = (await App.Shop.GetRefundAsync(id))!;
            Assert.Equal(decided.Status == RefundStatus.Refunded ? "maja" : "piotr", decided.DecidedBy);
            Assert.Equal(decided.Status == RefundStatus.Refunded ? [id] : [], paid);
            await Collection("refunds").DeleteManyAsync(new BsonDocument());
        }
    }

    [Fact]
    public async Task ADecisionIsFinalBeforeTheMoneyMoves()
    {
        string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
        var approving = Refunds(App, pay: async (_, _) => await Refunds(App).DecideAsync(id, approved: false, "piotr"));

        RefundResult decided = await approving.DecideAsync(id, approved: true, "maja");

        Assert.Equal((RefundStatus.Refunded, "maja"), (decided.Refund!.Status, decided.Refund.DecidedBy));
    }

    [Fact]
    public async Task APaymentThatFailedAfterTheApprovalIsMadeLater()
    {
        string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => FailingToPay().DecideAsync(id, approved: true, "maja"));
        Assert.Equal(RefundStatus.Approved, (await App.Shop.GetRefundAsync(id))!.Status);

        var paid = new ConcurrentQueue<string>();
        await Service(paid, Later()).RecoverAsync();

        Refund refund = (await App.Shop.GetRefundAsync(id))!;
        Assert.Equal((RefundStatus.Refunded, "maja"), (refund.Status, refund.DecidedBy));
        Assert.Equal([id], paid);
    }

    [Fact]
    public async Task TheCustomerIsToldThatARefundIsUnderWayWhenItsPaymentFails()
    {
        RefundResult requested = await FailingToPay().RequestAsync(Ines.Id, "SW-1001", "wrong size");

        Assert.Equal(RefundStatus.Approved, requested.Refund!.Status);
        Assert.Contains("is approved", requested.Message, StringComparison.Ordinal);
        RefundResult again = await Refunds(App).RequestAsync(Ines.Id, "SW-1001", "again");
        Assert.Null(again.Refund);
        Assert.Contains("already has a refund", again.Message, StringComparison.Ordinal);
        Assert.Contains("is approved", again.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefundApprovedLateIsNotTakenForAStuckOneWhileItIsBeingPaid()
    {
        string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "spokes keep breaking")).Refund!.Id;
        var paid = new ConcurrentQueue<string>();
        var approving = Refunds(App, Later(), async (refund, _) =>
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
        await App.Shop.TryAddRefundAsync(Stuck("r-1", "SW-1002", 489m));

        await Refunds(App, Later()).RecoverAsync();

        Assert.Equal(RefundStatus.AwaitingApproval, (await App.Shop.GetRefundAsync("r-1"))!.Status);
    }

    [Fact]
    public async Task ARefundThatIsBeingProcessedRightNowIsNotRecovered()
    {
        await App.Shop.TryAddRefundAsync(Stuck("r-1", "SW-1002", 489m));

        await Refunds(App).RecoverAsync();

        Assert.Equal(RefundStatus.Requested, (await App.Shop.GetRefundAsync("r-1"))!.Status);
    }

    [Fact]
    public async Task ARefundThatCannotBeRecoveredDoesNotHoldUpTheOthers()
    {
        await App.Shop.TryAddRefundAsync(Stuck("r-1", "SW-1001", 54m));
        await App.Shop.TryAddRefundAsync(Stuck("r-2", "SW-1002", 489m));

        await Assert.ThrowsAsync<AggregateException>(() => FailingToPay(Later()).RecoverAsync());

        Assert.Equal(RefundStatus.Approved, (await App.Shop.GetRefundAsync("r-1"))!.Status);
        Assert.Equal(RefundStatus.AwaitingApproval, (await App.Shop.GetRefundAsync("r-2"))!.Status);
    }

    private static Refund Stuck(string id, string orderNumber, decimal amount) =>
        new(id, Ines.Id, orderNumber, amount, "crashed", RefundStatus.Requested, DateTimeOffset.UtcNow);

    private static FakeTimeProvider Later() => new(DateTimeOffset.UtcNow.AddMinutes(2));

    private RefundService Service(ConcurrentQueue<string> paid, TimeProvider? clock = null) => Refunds(App, clock, (refund, _) =>
    {
        paid.Enqueue(refund.Id);
        return Task.CompletedTask;
    });

    private RefundService FailingToPay(TimeProvider? clock = null) =>
        Refunds(App, clock, static (_, _) => throw new HttpRequestException("The payment service is down."));
}
