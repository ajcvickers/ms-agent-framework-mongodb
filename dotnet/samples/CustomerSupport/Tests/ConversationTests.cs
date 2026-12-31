using BehindTheScenes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

public sealed class ConversationTests(SupportDatabase database) : SupportAppTest(database)
{
    [Fact]
    public async Task AConversationContinuesAfterARestart()
    {
        Customer ines = NewCustomer("Ines");
        SupportConversation conversation = Open(App, new ScriptedModel(new TextContent("Hello Ines")), ines, "a");
        await conversation.SendAsync("My gravel bike is a Tarn 3").ToAgentResponseAsync();

        SupportApp restarted = Reopen();
        var model = new ScriptedModel(new TextContent("A Tarn 3"));
        SupportConversation reopened = Open(restarted, model, ines, "a");
        await reopened.SendAsync("Which bike do I have?").ToAgentResponseAsync();

        Assert.Contains(model.Requests[0], static message => message.Text == "Hello Ines");
        Assert.Equal(4, (await reopened.GetTranscriptAsync()).Count);
        Assert.Equal("a", Assert.Single((await restarted.Sessions.ListAsync(ines.Id)).Items).SessionId);
        Assert.Empty((await restarted.Sessions.ListAsync(NewCustomer("Tomasz").Id)).Items);
    }

    [Fact]
    public async Task ACustomersConversationsAreListedNewestFirstAndTheirIdsAreTheirOwn()
    {
        Customer ines = NewCustomer("Ines");
        Customer tomasz = NewCustomer("Tomasz");
        foreach ((Customer customer, string id, string text) in new[]
                 { (ines, "a", "one"), (ines, "b", "two"), (tomasz, "a", "three"), (ines, "a", "four") })
        {
            SupportConversation conversation = Open(App, new ScriptedModel(new TextContent("ok")), customer, id);
            await conversation.SendAsync(text).ToAgentResponseAsync();
        }

        Assert.Equal(["a", "b"], (await App.Sessions.ListAsync(ines.Id)).Items.Select(static conversation => conversation.SessionId));
        SupportConversation reopened = Open(App, new ScriptedModel(new TextContent("ok")), ines, "a");
        Assert.Equal(["one", "ok", "four", "ok"], (await reopened.GetTranscriptAsync()).Select(static message => message.Text));
    }

    [Fact]
    public async Task ANewConversationRecallsWhatTheCustomerSaidAndNobodyElses()
    {
        Customer ines = NewCustomer("Ines");
        SupportConversation earlier = Open(App, new ScriptedModel(new TextContent("Then you need an 11-speed chain")), ines, "a");
        await earlier.SendAsync("My gravel bike has an 11-speed cassette").ToAgentResponseAsync();

        await EventuallyAsync(() => RecalledAsync(ines, "b"), static recalled => recalled);
        Assert.False(await RecalledAsync(NewCustomer("Tomasz"), "c"));
    }

    [Fact]
    public async Task ATurnSaysWhatItRecalledAndLeavesOutWhatHasNothingToDoWithIt()
    {
        Customer ines = NewCustomer("Ines");
        SupportConversation earlier = Open(App, new ScriptedModel(new TextContent("ok"), new TextContent("ok")), ines, "a");
        await earlier.SendAsync("Nobody home before six").ToAgentResponseAsync();
        await earlier.SendAsync("My gravel bike has an 11-speed cassette").ToAgentResponseAsync();

        // Not through a conversation: what it asks would become a memory too. With only two, both would fit in the answer, so
        // only the minimum score can leave one out.
        await EventuallyAsync(
            () => App.Memory.SearchAsync("bike", new MongoDBMemoryScope { ApplicationId = "customer-support", UserId = ines.Id }),
            static found => found.Count == 2);

        SupportConversation asking = Open(App, new ScriptedModel(new TextContent("ok")), ines, "asking");
        Activity activity = await RecordAsync(asking.SendAsync("Which cassette do I need a chain for?"));

        MongoDBMemorySearchResult recalled = Assert.Single(Assert.Single(activity.Recalls).Results);
        Assert.Equal("My gravel bike has an 11-speed cassette", recalled.Message.Text);
        Assert.InRange(recalled.Score, 0.55, 1);
    }

    [Fact]
    public async Task ARefundInChatRunsOnlyAfterTheCustomerConfirmsEvenAcrossARestart()
    {
        var call = RefundCall("call-1", "SW-1002");
        SupportConversation conversation = Open(App, new ScriptedModel(call), Ines, "a");
        AgentResponse asked = await conversation.SendAsync("Please refund my wheels").ToAgentResponseAsync();
        ToolApprovalRequestContent request = asked.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().Single();

        Assert.Empty(await App.Shop.GetRefundsAsync(RefundStatus.AwaitingApproval));

        SupportApp restarted = Reopen();
        var model = new ScriptedModel(new TextContent("A manager will look at it."));
        SupportConversation reopened = Open(restarted, model, Ines, "a");
        Assert.Equal(request.RequestId, Assert.Single(await reopened.GetPendingConfirmationsAsync()).RequestId);
        await reopened.ConfirmAsync(new Dictionary<string, bool> { [request.RequestId] = true }).ToAgentResponseAsync();
        Assert.Empty(await reopened.GetPendingConfirmationsAsync());

        Assert.Equal("SW-1002", Assert.Single(await restarted.Shop.GetRefundsAsync(RefundStatus.AwaitingApproval)).OrderNumber);
        FunctionResultContent result = model.Requests[0].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Single();
        Assert.Contains("waiting for a manager", result.Result?.ToString());
    }

    [Fact]
    public async Task TheModelIsToldThatTheCustomerCancelledARefund()
    {
        var model = new ScriptedModel(RefundCall("call-1", "SW-1002"), new TextContent("Nothing was requested."));
        SupportConversation conversation = Open(App, model, Ines, NewId());
        await conversation.SendAsync("Please refund my wheels").ToAgentResponseAsync();
        ToolApprovalRequestContent request = Assert.Single(await conversation.GetPendingConfirmationsAsync());

        await conversation.ConfirmAsync(new Dictionary<string, bool> { [request.RequestId] = false }).ToAgentResponseAsync();

        Assert.Empty(await RefundedOrdersAsync());
        // Without it, a model takes the refusal for one of the shop.
        FunctionResultContent result = model.Requests[1].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Single();
        Assert.Contains("The customer cancelled", result.Result?.ToString());
    }

    [Fact]
    public async Task TwoRefundsAskedForInOneAnswerAreAnsweredTogether()
    {
        var model = new ScriptedModel(new AIContent[] { RefundCall("call-1", "SW-1002"), RefundCall("call-2", "SW-1001") }, new TextContent("Done"));
        SupportConversation conversation = Open(App, model, Ines, NewId());
        await conversation.SendAsync("Please refund both").ToAgentResponseAsync();
        IReadOnlyList<ToolApprovalRequestContent> pending = await conversation.GetPendingConfirmationsAsync();
        Assert.Equal(2, pending.Count);

        // The framework takes an answer to one of them for a refusal of the other.
        await Assert.ThrowsAsync<InvalidOperationException>(() => conversation.ConfirmAsync(
            new Dictionary<string, bool> { [pending[0].RequestId] = true }).ToAgentResponseAsync());
        Assert.Equal(2, (await conversation.GetPendingConfirmationsAsync()).Count);

        await conversation.ConfirmAsync(pending.ToDictionary(static request => request.RequestId, static _ => true)).ToAgentResponseAsync();

        Assert.Empty(await conversation.GetPendingConfirmationsAsync());
        Assert.Equal(["SW-1001", "SW-1002"], (await RefundedOrdersAsync()).Order());
    }

    [Fact]
    public async Task ALookupNextToARefundNeedsNoConfirmation()
    {
        var lookup = new FunctionCallContent("call-1", "get_order", new Dictionary<string, object?> { ["orderNumber"] = "SW-1001" });
        var model = new ScriptedModel(new AIContent[] { lookup, RefundCall("call-2", "SW-1001") }, new TextContent("Done"));
        SupportConversation conversation = Open(App, model, Ines, NewId());
        await conversation.SendAsync("Please refund my chain").ToAgentResponseAsync();

        ToolApprovalRequestContent request = Assert.Single(await conversation.GetPendingConfirmationsAsync());
        Assert.Equal("call-2", request.ToolCall.CallId);
        await conversation.ConfirmAsync(new Dictionary<string, bool> { [request.RequestId] = true }).ToAgentResponseAsync();

        Assert.Equal(["SW-1001"], await RefundedOrdersAsync());
    }

    [Fact]
    public async Task AConfirmationAnsweredInAnotherWindowIsNotAnsweredAgain()
    {
        string id = NewId();
        var model = new ScriptedModel(RefundCall("call-1", "SW-1001"), new TextContent("Done"));
        SupportConversation first = Open(App, model, Ines, id);
        SupportConversation second = Open(App, model, Ines, id);
        await first.SendAsync("Please refund my chain").ToAgentResponseAsync();
        var answer = new Dictionary<string, bool> { [Assert.Single(await second.GetPendingConfirmationsAsync()).RequestId] = true };
        await first.ConfirmAsync(answer).ToAgentResponseAsync();

        await second.ConfirmAsync(answer).ToAgentResponseAsync();

        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task AConfirmationAnsweredInTwoWindowsAtOnceIsKeptOnce()
    {
        string id = NewId();
        await Open(App, new ScriptedModel(RefundCall("call-1", "SW-1001")), Ines, id).SendAsync("Please refund my chain").ToAgentResponseAsync();
        TaskCompletionSource release = new(), releaseOther = new();
        ScriptedReply done = new TextContent("Done");
        ScriptedModel one = new(new ScriptedReply(done.Contents, after: release.Task)),
            other = new(new ScriptedReply(done.Contents, after: releaseOther.Task));
        SupportConversation first = Open(App, one, Ines, id), second = Open(App, other, Ines, id);
        var answer = new Dictionary<string, bool> { [Assert.Single(await first.GetPendingConfirmationsAsync()).RequestId] = true };
        Task<AgentResponse> confirming = first.ConfirmAsync(answer).ToAgentResponseAsync();
        Task<AgentResponse> alsoConfirming = second.ConfirmAsync(answer).ToAgentResponseAsync();
        // Both are past the pending check and have run the tool once they wait for the model.
        for (int i = 0; (one.Requests.Count == 0 || other.Requests.Count == 0) && i < 500; i++)
        {
            await Task.Delay(20);
        }

        // Both asked the model before either stored anything; one answer arrives after the other.
        release.SetResult();
        await confirming;
        releaseOther.SetResult();
        await alsoConfirming;

        var model = new ScriptedModel(new TextContent("You're welcome"));
        await Open(App, model, Ines, id).SendAsync("Thanks").ToAgentResponseAsync();

        Assert.Single(await RefundedOrdersAsync());
        Assert.Single(one.Requests);
        Assert.Single(other.Requests);
        Assert.Single(model.Requests[^1].SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        Assert.Single(model.Requests[^1].SelectMany(message => message.Contents).OfType<FunctionResultContent>());
        HashSet<string> open = [];
        foreach (ChatMessage message in model.Requests[^1])
        {
            foreach (FunctionResultContent result in message.Contents.OfType<FunctionResultContent>())
            {
                Assert.True(open.Remove(result.CallId), "A tool result without its call: " + Describe(model.Requests[^1]));
            }

            if (message.Role != ChatRole.Tool)
            {
                Assert.True(open.Count == 0, "A tool call without a result: " + Describe(model.Requests[^1]));
                open.UnionWith(message.Contents.OfType<FunctionCallContent>().Select(call => call.CallId));
            }
        }

        static string Describe(IEnumerable<ChatMessage> messages) => string.Join(" | ", messages.Select(message =>
            message.Role + ": " + string.Join("+", message.Contents.Select(content => content.GetType().Name))));
    }

    [Fact]
    public async Task AConfirmationWhoseTurnFailedCanBeGivenAgain()
    {
        var model = new ScriptedModel(RefundCall("call-1", "SW-1002"), new HttpRequestException("The model server is gone."), new TextContent("Done"));
        SupportConversation conversation = Open(App, model, Ines, NewId());
        await conversation.SendAsync("Please refund my wheels").ToAgentResponseAsync();
        var answer = new Dictionary<string, bool> { [Assert.Single(await conversation.GetPendingConfirmationsAsync()).RequestId] = true };
        await Assert.ThrowsAsync<HttpRequestException>(() => conversation.ConfirmAsync(answer).ToAgentResponseAsync());

        await conversation.ConfirmAsync(answer).ToAgentResponseAsync();

        // The refund was requested by the turn that failed, so the model has to be told that it exists and how it stands.
        Assert.Single(await RefundedOrdersAsync());
        Assert.Contains("already has a refund", ToolResult(model.Requests[^1]), StringComparison.Ordinal);
        Assert.Contains("waiting for a manager", ToolResult(model.Requests[^1]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoWindowsCanTakeTurnsInOneConversation()
    {
        Customer ines = NewCustomer("Ines");
        var model = new ScriptedModel([.. Enumerable.Repeat<ScriptedReply>(new TextContent("ok"), 4)]);
        SupportConversation first = Open(App, model, ines, "a");
        await first.SendAsync("one").ToAgentResponseAsync();
        SupportConversation second = Open(App, model, ines, "a");

        await first.SendAsync("two").ToAgentResponseAsync();
        await second.SendAsync("three").ToAgentResponseAsync();
        await first.SendAsync("four").ToAgentResponseAsync();

        Assert.False(first.ContinuedElsewhere || second.ContinuedElsewhere);
        Assert.Equal(["one", "ok", "two", "ok", "three", "ok", "four", "ok"], (await first.GetTranscriptAsync()).Select(static message => message.Text));
    }

    [Fact]
    public async Task TwoWindowsAnsweringAtOnceKeepBothTurnsAndSaySo()
    {
        Customer ines = NewCustomer("Ines");
        var release = new TaskCompletionSource();
        SupportConversation slow = Open(App, new ScriptedModel(new ScriptedReply([new TextContent("slow")], after: release.Task), new TextContent("ok")), ines, "a");
        SupportConversation quick = Open(App, new ScriptedModel(new TextContent("quick")), ines, "a");

        Task<AgentResponse> waiting = slow.SendAsync("one").ToAgentResponseAsync();
        await quick.SendAsync("two").ToAgentResponseAsync();
        release.SetResult();
        await waiting;

        Assert.True(slow.ContinuedElsewhere);
        Assert.Equal(["one", "quick", "slow", "two"], (await slow.GetTranscriptAsync()).Select(static message => message.Text).Order());

        await slow.SendAsync("three").ToAgentResponseAsync();
        Assert.False(slow.ContinuedElsewhere);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefundAskedForWhileAnotherWindowAnswersCanStillBeConfirmed(bool refundFinishesLast)
    {
        string id = NewId();
        var release = new TaskCompletionSource();
        ScriptedReply refund = RefundCall("call-1", "SW-1001"), plain = new TextContent("ok");
        SupportConversation slow = Open(App, new ScriptedModel(new ScriptedReply((refundFinishesLast ? refund : plain).Contents, after: release.Task)), Ines, id);
        SupportConversation quick = Open(App, new ScriptedModel(refundFinishesLast ? plain : refund), Ines, id);
        Task<AgentResponse> waiting = slow.SendAsync("one").ToAgentResponseAsync();
        await quick.SendAsync("two").ToAgentResponseAsync();
        release.SetResult();
        await waiting;

        SupportConversation later = Open(App, new ScriptedModel(new TextContent("Done")), Ines, id);
        ToolApprovalRequestContent request = Assert.Single(await later.GetPendingConfirmationsAsync());
        await later.ConfirmAsync(new Dictionary<string, bool> { [request.RequestId] = true }).ToAgentResponseAsync();

        Assert.Equal(["SW-1001"], await RefundedOrdersAsync());
        Assert.Empty(await later.GetPendingConfirmationsAsync());
    }

    // The History is saved before the session, and without the session nobody can answer the question any more.
    [Fact]
    public async Task ARefundQuestionWhoseSessionWasLostIsDroppedAndTheConversationGoesOn()
    {
        string id = NewId();
        var model = new ScriptedModel(RefundCall("call-1", "SW-1001"), new TextContent("Yes?"));
        SupportConversation conversation = Open(App, model, Ines, id);
        await conversation.SendAsync("Please refund my chain").ToAgentResponseAsync();
        DeleteResult lost = await Collection("agent_sessions").DeleteManyAsync(new BsonDocument("session_id", id));
        Assert.Equal(1, lost.DeletedCount);

        Assert.Empty(await conversation.GetPendingConfirmationsAsync());
        await conversation.SendAsync("Are you there?").ToAgentResponseAsync();

        Assert.Equal(2, model.Requests.Count);
        Assert.Empty(await RefundedOrdersAsync());
    }

    [Fact]
    public async Task OfTwoRefundQuestionsAskedAtOnceOnlyTheOneThatCanBeAnsweredWaits()
    {
        string id = NewId();
        var release = new TaskCompletionSource();
        SupportConversation slow = Open(App, new ScriptedModel(new ScriptedReply([RefundCall("call-1", "SW-1001")], after: release.Task)), Ines, id);
        SupportConversation quick = Open(App, new ScriptedModel(RefundCall("call-2", "SW-1002")), Ines, id);
        Task<AgentResponse> waiting = slow.SendAsync("one").ToAgentResponseAsync();
        await quick.SendAsync("two").ToAgentResponseAsync();
        release.SetResult();
        await waiting;

        SupportConversation later = Open(App, new ScriptedModel(new TextContent("Done")), Ines, id);
        ToolApprovalRequestContent request = Assert.Single(await later.GetPendingConfirmationsAsync());
        Assert.Equal("call-1", request.ToolCall.CallId);
        await later.ConfirmAsync(new Dictionary<string, bool> { [request.RequestId] = true }).ToAgentResponseAsync();

        Assert.Equal(["SW-1001"], await RefundedOrdersAsync());
    }

    [Fact]
    public async Task AMessageDoesNotDeclineARefundThatWaitsForConfirmation()
    {
        var model = new ScriptedModel(RefundCall("call-1", "SW-1001"), new TextContent("Declined"));
        SupportConversation conversation = Open(App, model, Ines, NewId());
        await conversation.SendAsync("Please refund my chain").ToAgentResponseAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => conversation.SendAsync("Anything else?").ToAgentResponseAsync());

        Assert.Single(await conversation.GetPendingConfirmationsAsync());
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task TheAgentSeesWhatHappenedToARefund()
    {
        await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes");
        var model = new ScriptedModel(
            new AIContent[]
            {
                new FunctionCallContent("call-1", "get_order", new Dictionary<string, object?> { ["orderNumber"] = "SW-1002" }),
                new FunctionCallContent("call-2", "list_orders"),
            },
            new TextContent("A manager is looking at it."));

        await Open(App, model, Ines, NewId()).SendAsync("What happened to my refund?").ToAgentResponseAsync();

        FunctionResultContent[] results = [.. model.Requests[^1].SelectMany(static message => message.Contents).OfType<FunctionResultContent>()];
        Assert.Equal(2, results.Length);
        Assert.All(results, static result => Assert.Contains("waiting for a manager", result.Result!.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhatTheAppStoresCanBeReadInTheDatabase()
    {
        var call = RefundCall("call-1", "SW-1002");
        SupportConversation conversation = Open(App, new ScriptedModel(call, new TextContent("A manager will look at it.")), Ines, "readable");
        await conversation.SendAsync("Please refund my squeaky wheels").ToAgentResponseAsync();
        ToolApprovalRequestContent request = Assert.Single(await conversation.GetPendingConfirmationsAsync());
        await conversation.ConfirmAsync(new Dictionary<string, bool> { [request.RequestId] = true }).ToAgentResponseAsync();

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
        SupportConversation conversation = Open(App, model, NewCustomer("Ines"), "a");

        await conversation.SendAsync("Does the warranty cover broken spokes?").ToAgentResponseAsync();

        string result = model.Requests[1].SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.Contains("Wheel warranty", result, StringComparison.Ordinal);
        Assert.DoesNotContain("wheel-warranty", result, StringComparison.Ordinal);
    }

    private static string ToolResult(IReadOnlyList<ChatMessage> request) =>
        request.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().Last().Result!.ToString()!;

    private async Task<string[]> RefundedOrdersAsync() =>
        [.. (await Collection("refunds").Find(new BsonDocument()).ToListAsync()).Select(static refund => refund["OrderNumber"].AsString)];

    private async Task<bool> RecalledAsync(Customer customer, string conversationId)
    {
        var model = new ScriptedModel(new TextContent("ok"));
        SupportConversation conversation = Open(App, model, customer, $"{conversationId}-{Guid.NewGuid():N}");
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
