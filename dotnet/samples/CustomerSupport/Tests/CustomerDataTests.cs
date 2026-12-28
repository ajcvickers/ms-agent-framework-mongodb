using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

/// <summary>What a customer can see and delete of what the app keeps about them.</summary>
public sealed class CustomerDataTests(SupportDatabase database) : SupportAppTest(database)
{
    private static readonly string[] AgentCollections = ["chat_history", "agent_sessions", "memories", "workflow_checkpoints"];

    [Fact]
    public async Task ACustomerSeesTheirOwnMemoriesNewestFirstAndCanDeleteOne()
    {
        Customer ines = NewCustomer("Ines"), tomasz = NewCustomer("Tomasz");
        string[] said = ["My bike is a Tarn 3", "It has an 11-speed cassette", "Nobody is home before six"];
        foreach (string text in said)
        {
            await SayAsync(ines, text);
        }

        await SayAsync(tomasz, "I ride a tandem");

        IReadOnlyList<MongoDBMemoryEntry> memories = await App.CustomerData.GetMemoriesAsync(ines.Id);
        Assert.Equal(said.Reverse(), memories.Select(static memory => memory.Text));

        Assert.False(await App.CustomerData.DeleteMemoryAsync(tomasz.Id, memories[1].MemoryId));
        Assert.True(await App.CustomerData.DeleteMemoryAsync(ines.Id, memories[1].MemoryId));

        Assert.Equal([said[2], said[0]], (await App.CustomerData.GetMemoriesAsync(ines.Id)).Select(static memory => memory.Text));
    }

    [Fact]
    public async Task EveryMemoryIsListedHoweverManyThereAre()
    {
        Customer ines = NewCustomer("Ines");
        await SayAsync(ines, "My bike is a Tarn 3");
        BsonDocument one = await Collection("memories").Find(new BsonDocument("user_id", ines.Id)).SingleAsync();
        await Collection("memories").InsertManyAsync(Enumerable.Range(0, 130).Select(number =>
        {
            var copy = (BsonDocument)one.DeepClone();
            copy["_id"] = $"{ines.Id}-{number}";
            return copy;
        }));

        Assert.Equal(131, (await App.CustomerData.GetMemoriesAsync(ines.Id)).Count);
    }

    [Fact]
    public async Task DeletingACustomersDataLeavesNothingTheAgentKeptAboutThemAndNothingOfOthersIsLost()
    {
        foreach ((Customer customer, string order) in new[] { (Ines, "SW-1001"), (Tomasz, "SW-1004") })
        {
            await SayAsync(customer, "My bike is a Tarn 3");
            await SayAsync(customer, "It has an 11-speed cassette");
            await Refunds(App).RequestAsync(customer.Id, order, "wrong size");
        }

        foreach (string collection in AgentCollections)
        {
            Assert.NotEqual(0, await CountNamingAsync(collection, Ines));
        }

        long[] others = await Task.WhenAll(AgentCollections.Select(collection => CountNamingAsync(collection, Tomasz)));

        Assert.True(await App.CustomerData.TryDeleteAllAsync(Ines.Id));

        // Every collection of the database, so one that is added later and forgotten here is found.
        List<string> naming = [];
        foreach (string collection in await (await Collection("orders").Database.ListCollectionNamesAsync()).ToListAsync())
        {
            if (await CountNamingAsync(collection, Ines) > 0)
            {
                naming.Add(collection);
            }
        }

        Assert.Equal(["customers", "orders", "refunds"], naming.Order());
        Assert.Equal(others, await Task.WhenAll(AgentCollections.Select(collection => CountNamingAsync(collection, Tomasz))));
    }

    [Fact]
    public async Task EveryConversationIsDeletedHoweverManyThereAre()
    {
        Customer ines = NewCustomer("Ines");
        await Task.WhenAll(Enumerable.Range(0, 60).Select(number => SayAsync(ines, $"Hello {number}")));
        // More than one page, or this shows nothing.
        Assert.NotNull((await App.Sessions.ListAsync(ines.Id)).ContinuationToken);

        Assert.True(await App.CustomerData.TryDeleteAllAsync(ines.Id));

        long[] left = await Task.WhenAll(AgentCollections.Select(collection => CountNamingAsync(collection, ines)));
        Assert.All(left, static count => Assert.Equal(0, count));
    }

    [Fact]
    public async Task NothingIsDeletedWhileARefundWaitsAndItCanStillBeDecided()
    {
        await SayAsync(Ines, "My bike is a Tarn 3");
        Refund waiting = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes")).Refund!;
        long[] before = await Task.WhenAll(AgentCollections.Select(collection => CountNamingAsync(collection, Ines)));

        Assert.False(await App.CustomerData.TryDeleteAllAsync(Ines.Id));

        Assert.Equal(before, await Task.WhenAll(AgentCollections.Select(collection => CountNamingAsync(collection, Ines))));
        Assert.Equal(RefundStatus.Refunded, (await Refunds(App).DecideAsync(waiting.Id, approved: true, "maja")).Refund!.Status);
        Assert.True(await App.CustomerData.TryDeleteAllAsync(Ines.Id));
    }

    [Theory]
    [InlineData(RefundStatus.Requested, false)]
    [InlineData(RefundStatus.Approved, false)]
    [InlineData(RefundStatus.Refunded, true)]
    [InlineData(RefundStatus.Rejected, true)]
    public async Task OnlyAFinishedRefundLetsTheDataGo(RefundStatus status, bool deleted)
    {
        await App.Shop.TryAddRefundAsync(new Refund("r-1", Ines.Id, "SW-1002", 489m, "broken spokes", status, DateTimeOffset.UtcNow));

        Assert.Equal(deleted, await App.CustomerData.TryDeleteAllAsync(Ines.Id));
    }

    private Task SayAsync(Customer customer, string text) =>
        Open(App, new ScriptedModel(new TextContent("ok")), customer, NewId()).SendAsync(text).ToAgentResponseAsync();

    // Wherever in a document the customer's id is.
    private async Task<long> CountNamingAsync(string collection, Customer customer) =>
        (await Collection(collection).Find(new BsonDocument()).ToListAsync()).Count(document => document.ToJson().Contains(customer.Id, StringComparison.Ordinal));
}
