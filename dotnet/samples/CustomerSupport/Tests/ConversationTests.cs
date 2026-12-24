using CustomerSupport.Stores;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

public sealed class ConversationTests(SupportDatabase database) : SupportStoreTest(database)
{
    [Fact]
    public async Task AConversationContinuesAfterARestart()
    {
        Customer ines = NewCustomer("Ines");
        SupportConversation conversation = await OpenAsync(Store, new ScriptedModel(new TextContent("Hello Ines")), ines, "a");
        await conversation.SendAsync("My gravel bike is a Tarn 3").ToAgentResponseAsync();

        await using MongoSupportStore restarted = Reopen();
        var model = new ScriptedModel(new TextContent("A Tarn 3"));
        SupportConversation reopened = await OpenAsync(restarted, model, ines, "a");
        await reopened.SendAsync("Which bike do I have?").ToAgentResponseAsync();

        Assert.Contains(model.Requests[0], static message => message.Text == "Hello Ines");
        Assert.Equal(4, (await reopened.GetTranscriptAsync()).Count);
        Assert.Equal("a", Assert.Single(await restarted.GetConversationsAsync(ines.Id)).Id);
        Assert.Empty(await restarted.GetConversationsAsync(NewCustomer("Tomasz").Id));
    }

    [Fact]
    public async Task ACustomersConversationsAreListedNewestFirstAndTheirIdsAreTheirOwn()
    {
        Customer ines = NewCustomer("Ines");
        Customer tomasz = NewCustomer("Tomasz");
        foreach ((Customer customer, string id, string text) in new[]
                 { (ines, "a", "one"), (ines, "b", "two"), (tomasz, "a", "three"), (ines, "a", "four") })
        {
            SupportConversation conversation = await OpenAsync(Store, new ScriptedModel(new TextContent("ok")), customer, id);
            await conversation.SendAsync(text).ToAgentResponseAsync();
        }

        Assert.Equal(["a", "b"], (await Store.GetConversationsAsync(ines.Id)).Select(static conversation => conversation.Id));
        SupportConversation reopened = await OpenAsync(Store, new ScriptedModel(new TextContent("ok")), ines, "a");
        Assert.Equal(["one", "ok", "four", "ok"], (await reopened.GetTranscriptAsync()).Select(static message => message.Text));
    }

    [Fact]
    public async Task ANewConversationRecallsWhatTheCustomerSaidAndNobodyElses()
    {
        Customer ines = NewCustomer("Ines");
        SupportConversation earlier = await OpenAsync(Store, new ScriptedModel(new TextContent("Then you need an 11-speed chain")), ines, "a");
        await earlier.SendAsync("My gravel bike has an 11-speed cassette").ToAgentResponseAsync();

        await EventuallyAsync(() => RecalledAsync(ines, "b"), static recalled => recalled);
        Assert.False(await RecalledAsync(NewCustomer("Tomasz"), "c"));
    }

    [Fact]
    public async Task ATurnSaysWhatItRecalledAndLeavesOutWhatHasNothingToDoWithIt()
    {
        Customer ines = NewCustomer("Ines");
        SupportConversation earlier = await OpenAsync(Store, new ScriptedModel(new TextContent("ok"), new TextContent("ok")), ines, "a");
        await earlier.SendAsync("Nobody home before six").ToAgentResponseAsync();
        await earlier.SendAsync("My gravel bike has an 11-speed cassette").ToAgentResponseAsync();
        Assert.Empty(earlier.Recalled);

        IReadOnlyList<RecalledMemory> recalled = await EventuallyAsync(
            async () =>
            {
                SupportConversation later = await OpenAsync(Store, new ScriptedModel(new TextContent("ok")), ines, $"{Guid.NewGuid():N}");
                // Matches both memories, so both are known to be searchable once two are recalled.
                await later.SendAsync("cassette home").ToAgentResponseAsync();
                return later.Recalled;
            },
            static recalled => recalled.Count(static memory => memory.Text.Contains("cassette") || memory.Text.Contains("six")) >= 2);
        Assert.All(recalled, static memory => Assert.InRange(memory.Score, 0.55, 1));

        SupportConversation asking = await OpenAsync(Store, new ScriptedModel(new TextContent("ok")), ines, "asking");
        await asking.SendAsync("Which cassette do I need a chain for?").ToAgentResponseAsync();

        Assert.Contains(asking.Recalled, static memory => memory.Text.EndsWith("user: My gravel bike has an 11-speed cassette", StringComparison.Ordinal));
        Assert.DoesNotContain(asking.Recalled, static memory => memory.Text.Contains("six", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefundInChatRunsOnlyAfterTheCustomerConfirmsEvenAcrossARestart()
    {
        var call = new FunctionCallContent("call-1", "request_refund", new Dictionary<string, object?> { ["orderNumber"] = "SW-1002", ["reason"] = "broken spokes" });
        SupportConversation conversation = await OpenAsync(Store, new ScriptedModel(call), Ines, "a");
        AgentResponse asked = await conversation.SendAsync("Please refund my wheels").ToAgentResponseAsync();
        ToolApprovalRequestContent request = asked.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().Single();

        Assert.Empty(await Store.GetRefundsAsync(RefundStatus.AwaitingApproval));

        await using MongoSupportStore restarted = Reopen();
        var model = new ScriptedModel(new TextContent("A manager will look at it."));
        SupportConversation reopened = await OpenAsync(restarted, model, Ines, "a");
        Assert.Equal(request.RequestId, Assert.Single(await reopened.GetPendingConfirmationsAsync()).RequestId);
        await reopened.ConfirmAsync(request, confirmed: true).ToAgentResponseAsync();
        Assert.Empty(await reopened.GetPendingConfirmationsAsync());

        Assert.Equal("SW-1002", Assert.Single(await restarted.GetRefundsAsync(RefundStatus.AwaitingApproval)).OrderNumber);
        FunctionResultContent result = model.Requests[0].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Single();
        Assert.Contains("waiting for a manager", result.Result?.ToString());
    }

    [Fact]
    public async Task WhatTheAppStoresCanBeReadInTheDatabase()
    {
        var call = new FunctionCallContent("call-1", "request_refund", new Dictionary<string, object?> { ["orderNumber"] = "SW-1002", ["reason"] = "broken spokes" });
        SupportConversation conversation = await OpenAsync(Store, new ScriptedModel(call, new TextContent("A manager will look at it.")), Ines, "readable");
        await conversation.SendAsync("Please refund my squeaky wheels").ToAgentResponseAsync();
        await conversation.ConfirmAsync(Assert.Single(await conversation.GetPendingConfirmationsAsync()), confirmed: true).ToAgentResponseAsync();

        BsonDocument asked = await Collection("chat_history").Find(BsonDocument.Parse("""{ "message.contents.text": /squeaky/ }""")).SingleAsync();
        Assert.Equal("user", asked["message"]["role"]);

        // Nothing needed the JSON-text form: not a message, a session or a step of the refund workflow.
        foreach ((string collection, string field) in new[] { ("chat_history", "message"), ("agent_sessions", "session"), ("workflow_checkpoints", "checkpoint") })
        {
            List<BsonDocument> stored = await Collection(collection).Find(new BsonDocument(field, new BsonDocument("$exists", true))).ToListAsync();
            Assert.NotEmpty(stored);
            Assert.All(stored, document => Assert.IsType<BsonDocument>(document[field]));
        }
    }

    [Fact]
    public async Task TheModelSeesOnlyWhatItShouldCiteFromAHelpArticle()
    {
        await EventuallyAsync(
            () => SearchHelpAsync("broken spokes"), static found => found.Contains("Wheel warranty", StringComparison.Ordinal));
        var model = new ScriptedModel(
            new FunctionCallContent("call-1", "search_help", new Dictionary<string, object?> { ["userQuestion"] = "broken spokes" }),
            new TextContent("Yes [Wheel warranty]"));
        SupportConversation conversation = await OpenAsync(Store, model, NewCustomer("Ines"), "a");

        await conversation.SendAsync("Does the warranty cover broken spokes?").ToAgentResponseAsync();

        string result = model.Requests[1].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.Contains("Wheel warranty", result, StringComparison.Ordinal);
        Assert.DoesNotContain("wheel-warranty", result, StringComparison.Ordinal);
    }

    private async Task<bool> RecalledAsync(Customer customer, string conversationId)
    {
        var model = new ScriptedModel(new TextContent("ok"));
        SupportConversation conversation = await OpenAsync(Store, model, customer, $"{conversationId}-{Guid.NewGuid():N}");
        await conversation.SendAsync("Which cassette do I need a chain for?").ToAgentResponseAsync();
        ChatMessage? recalled = model.Requests[0].SingleOrDefault(static message => message.Text.Contains("My gravel bike has an 11-speed cassette", StringComparison.Ordinal));
        if (recalled is not null)
        {
            // Labelled and from the user, so the model does not take an old answer for the end of this conversation.
            Assert.Equal(ChatRole.User, recalled.Role);
            Assert.StartsWith("Relevant memories from earlier conversations", recalled.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(model.Requests[0], static message => message.Role == ChatRole.Assistant);

            // Not what the assistant answered: a model repeats its old answer instead of searching the help centre again.
            Assert.DoesNotContain("Then you need", recalled.Text, StringComparison.Ordinal);
        }

        return recalled is not null;
    }
}
