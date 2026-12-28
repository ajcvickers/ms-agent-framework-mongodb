using AngleSharp.Dom;
using BehindTheScenes;
using Bunit;
using CustomerSupport.Stores;
using CustomerSupport.Web;
using CustomerSupport.Web.Components;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MongoDB.AgentFramework;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

/// <summary>What the pages do when something happens twice, late, elsewhere or not at all.</summary>
public sealed class PageTests(SupportDatabase database) : SupportStoreTest(database)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task EveryRefundOfOneAnswerIsAskedAboutBeforeAnyIsAnswered()
    {
        var model = new ScriptedModel(new AIContent[] { RefundCall("call-1", "SW-1002"), RefundCall("call-2", "SW-1001") }, new TextContent("Done"));
        await using BunitContext page = await PageAsync(model);
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Please refund both");
        chat.WaitForAssertion(() => Assert.Equal(2, chat.FindAll(".confirm").Count), Patience);

        await Button(chat, "Request refund").ClickAsync();
        Assert.Single(model.Requests);
        await Button(chat, "Cancel").ClickAsync();

        chat.WaitForAssertion(() => Assert.Equal("Done", chat.FindAll(".message").Last().TextContent.Trim()), Patience);
        Assert.Empty(chat.FindAll(".confirm"));
        Assert.Equal("SW-1002", Assert.Single(await Store.GetCustomerRefundsAsync(Ines.Id)).OrderNumber);
    }

    [Fact]
    public async Task AFailedConfirmationIsAskedAgain()
    {
        var model = new ScriptedModel(RefundCall("call-1", "SW-1002"), new HttpRequestException("The model server is gone."), new TextContent("Done"));
        await using BunitContext page = await PageAsync(model);
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Please refund my wheels");
        chat.WaitForElement(".confirm", Patience);

        await Button(chat, "Request refund").ClickAsync();
        chat.WaitForElement(".error", Patience);
        Assert.True(chat.Find("form input").HasAttribute("disabled"));
        await Button(chat, "Request refund").ClickAsync();

        chat.WaitForAssertion(() => Assert.Equal("Done", chat.FindAll(".message").Last().TextContent.Trim()), Patience);
        Assert.Empty(chat.FindAll(".error"));
    }

    [Fact]
    public async Task AMessageThatWasNotAnsweredCanBeSentAgain()
    {
        await using BunitContext page = await PageAsync(new ScriptedModel(new HttpRequestException("The model server is gone."), new TextContent("Hello")));
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Good morning");
        chat.WaitForElement(".error", Patience);

        Assert.Equal("Good morning", chat.Find("form input").GetAttribute("value"));
        Assert.Empty(chat.FindAll(".message"));
        await chat.Find("form").SubmitAsync();

        chat.WaitForAssertion(() => Assert.Equal(["Good morning", "Hello"], Messages(chat)), Patience);
    }

    [Fact]
    public async Task PressingEnterTwiceSendsOnce()
    {
        var answer = new TaskCompletionSource();
        var model = new ScriptedModel(new ScriptedReply([new TextContent("Hello")], after: answer.Task), new TextContent("Twice"));
        await using BunitContext page = await PageAsync(model);
        IRenderedComponent<Chat> chat = OpenChat(page);

        Send(chat, "Good morning");
        _ = chat.Find("form").SubmitAsync();
        answer.SetResult();

        chat.WaitForAssertion(() => Assert.Equal(["Good morning", "Hello"], Messages(chat)), Patience);
        WaitUntilIdle(chat);
        await chat.Find("form").SubmitAsync();
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task ATurnCanBeStopped()
    {
        var model = new ScriptedModel(new ScriptedReply([], after: new TaskCompletionSource().Task));
        await using BunitContext page = await PageAsync(model);
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Good morning");
        await EventuallyAsync(() => Task.FromResult(model.Requests.Count), static requests => requests == 1);

        await Button(chat, "Stop").ClickAsync();

        await model.Cancelled.WaitAsync(Patience);
        chat.WaitForAssertion(() => Assert.Equal("Good morning", chat.Find("form input").GetAttribute("value")), Patience);
        Assert.Empty(chat.FindAll(".message"));
        Assert.Empty(chat.FindAll(".error"));
    }

    [Fact]
    public async Task LeavingThePageStopsTheModel()
    {
        var model = new ScriptedModel(new ScriptedReply([], after: new TaskCompletionSource().Task));
        await using BunitContext page = await PageAsync(model);
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Good morning");
        await EventuallyAsync(() => Task.FromResult(model.Requests.Count), static requests => requests == 1);

        await page.DisposeComponentsAsync();

        await model.Cancelled.WaitAsync(Patience);
    }

    [Fact]
    public async Task AConfirmationAskedForInAnotherWindowShowsUpHere()
    {
        await using BunitContext page = await PageAsync(new ScriptedModel(new TextContent("Hello"), new TextContent("never sent")));
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Good morning");
        WaitUntilIdle(chat);
        string id = Assert.Single(await Store.GetConversationsAsync(Ines.Id)).Id;
        await Open(Store, new ScriptedModel(RefundCall("call-1", "SW-1002")), Ines, id).SendAsync("Please refund my wheels").ToAgentResponseAsync();

        Send(chat, "Anything else?");

        chat.WaitForElement(".confirm", Patience);
        Assert.Contains("answer the request", chat.Find(".error").TextContent, StringComparison.Ordinal);
        Assert.Equal("Anything else?", chat.Find("form input").GetAttribute("value"));
    }

    [Fact]
    public async Task ThePageSaysWhenAConversationWasContinuedInAnotherWindow()
    {
        var answer = new TaskCompletionSource();
        await using BunitContext page = await PageAsync(new ScriptedModel(new TextContent("Hello"), new ScriptedReply([new TextContent("Yes")], after: answer.Task)));
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Good morning");
        WaitUntilIdle(chat);
        string id = Assert.Single(await Store.GetConversationsAsync(Ines.Id)).Id;

        Send(chat, "Are you there?");
        await Open(Store, new ScriptedModel(new TextContent("In both")), Ines, id).SendAsync("Here too?").ToAgentResponseAsync();
        answer.SetResult();

        chat.WaitForAssertion(() => Assert.Contains("another window", chat.Find("[role=status]").TextContent, StringComparison.Ordinal), Patience);
        Assert.Contains("In both", Messages(chat));
        Assert.Contains("Yes", Messages(chat));
    }

    [Fact]
    public async Task TheDemoCanBeResetFromTheChatPage()
    {
        await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "broken spokes");
        await using BunitContext page = await PageAsync(new ScriptedModel(new TextContent("Hello")));
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Good morning");
        WaitUntilIdle(chat);

        await Button(chat, "Reset demo data").ClickAsync();
        Assert.Single(await Store.GetCustomerRefundsAsync(Ines.Id));
        await Button(chat, "Delete everything").ClickAsync();

        chat.WaitForAssertion(() => Assert.Empty(chat.FindAll(".message")), Patience);
        Assert.Empty(await Store.GetCustomerRefundsAsync(Ines.Id));
        Assert.Empty(await Store.GetConversationsAsync(Ines.Id));
    }

    [Fact]
    public async Task ThePageShowsWhatTheTurnDidUntilAnotherConversationIsOpened()
    {
        await using BunitContext page = await PageAsync(new ScriptedModel(new FunctionCallContent("call-1", "list_orders"), new TextContent("Three orders")));
        IRenderedComponent<Chat> chat = OpenChat(page);
        Assert.Contains("Send a message", chat.Find(".activity").TextContent, StringComparison.Ordinal);

        Send(chat, "What did I order?");
        WaitUntilIdle(chat);

        Assert.Equal("list_orders", chat.Find(".activity .tool code").TextContent);
        IElement history = chat.FindAll(".activity .write").Single(static write => write.QuerySelector("code")!.TextContent == "chat_history");
        Assert.Contains("word for word", history.TextContent, StringComparison.Ordinal);
        Assert.Contains("What did I order?", history.TextContent, StringComparison.Ordinal);

        await Button(chat, "New conversation").ClickAsync();
        chat.WaitForAssertion(() => Assert.Empty(chat.FindAll(".activity .write")), Patience);
    }

    [Fact]
    public async Task ATurnThatFailsStillShowsHowFarItGot()
    {
        await using BunitContext page = await PageAsync(new ScriptedModel(new FunctionCallContent("call-1", "list_orders"), new HttpRequestException("The model server is gone.")));
        IRenderedComponent<Chat> chat = OpenChat(page);

        Send(chat, "What did I order?");
        chat.WaitForElement(".error", Patience);

        Assert.Equal("list_orders", chat.Find(".activity .tool code").TextContent);
    }

    [Fact]
    public async Task ThePanelTellsNothingRememberedFromNotSearched()
    {
        await using var page = new BunitContext();
        string Panel(params MongoDBMemoryRecall[] recalls) =>
            page.Render<ActivityPanel>(panel => panel.Add(static shown => shown.Activity, new Activity(recalls, [], [], []))).Markup;

        Assert.Contains("Nothing from earlier", Panel(new MongoDBMemoryRecall { Query = "bike", Results = [] }), StringComparison.Ordinal);
        Assert.Contains("not searched", Panel(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADecisionShowsWhatTheWorkflowWrote()
    {
        await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "broken spokes");
        await using BunitContext page = Context(Store, new ScriptedModel(), new RefundService(Store));
        IRenderedComponent<Refunds> refunds = page.Render<Refunds>();
        refunds.WaitForElement("tbody button", Patience);

        await Button(refunds, "Approve").ClickAsync();

        refunds.WaitForElement(".activity", Patience);
        string[] written = [.. refunds.FindAll(".activity .write code").Select(static code => code.TextContent)];
        Assert.Contains("workflow_checkpoints", written);
        Assert.Contains("refunds", written);
        Assert.DoesNotContain("Remembered", refunds.Find(".activity").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APageWithoutADatabaseSaysSo()
    {
        using var gone = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=200");
        var store = AtlasLocal.OpenStore(gone, new WordEmbeddings(), new MongoSupportStoreOptions
        {
            EmbeddingModel = "words",
            EmbeddingDimensions = 256,
        });
        await using BunitContext page = Context(store, new ScriptedModel(), new RefundService(store));

        page.Render<Chat>().WaitForElement(".error", Patience);
        page.Render<Refunds>().WaitForElement(".error", Patience);
    }

    [Fact]
    public async Task AManagerSeesWhenAPaymentFailed()
    {
        await new RefundService(Store).RequestAsync(Ines.Id, "SW-1002", "broken spokes");
        await using BunitContext page = Context(
            Store, new ScriptedModel(), new RefundService(Store, pay: static (_, _) => throw new HttpRequestException("The payment service is down.")));
        IRenderedComponent<Refunds> refunds = page.Render<Refunds>();
        refunds.WaitForElement("tbody button", Patience);

        await Button(refunds, "Approve").ClickAsync();

        refunds.WaitForElement(".error", Patience);
        Assert.Empty(refunds.FindAll("tbody tr"));
    }

    [Fact]
    public async Task RefundsThatGetStuckAreFinishedWhileTheAppRuns()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(1));
        var refund = new Refund("r-1", Ines.Id, "SW-1001", 54m, "crashed", RefundStatus.Requested, DateTimeOffset.UtcNow);
        await Store.TryAddRefundAsync(refund);
        int payments = 0;
        // The first attempt fails, which must not keep the app from starting.
        var service = new RefundService(Store, clock, (_, _) => ++payments == 1 ? throw new HttpRequestException("The payment service is down.") : Task.CompletedTask);
        using var setup = new StoreSetup(Store, service, NullLogger<StoreSetup>.Instance, clock);
        await setup.StartAsync(CancellationToken.None);
        await setup.Ready.WaitAsync(Patience);
        await EventuallyAsync(() => Store.GetRefundAsync("r-1"), static stuck => stuck!.Status == RefundStatus.Approved);

        await EventuallyAsync(
            () =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return Store.GetRefundAsync("r-1");
            },
            static finished => finished!.Status == RefundStatus.Refunded);
        await setup.StopAsync(CancellationToken.None);
    }

    private async Task<BunitContext> PageAsync(ScriptedModel model)
    {
        foreach (string collection in (string[])["chat_history", "agent_sessions"])
        {
            await Collection(collection).DeleteManyAsync(new MongoDB.Bson.BsonDocument());
        }

        return Context(Store, model, new RefundService(Store));
    }

    private BunitContext Context(ISupportStore store, ScriptedModel model, RefundService refunds)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLogging().AddSingleton(store).AddSingleton(refunds).AddSingleton(Recorder).AddSingleton<IChatClient>(model);
        return context;
    }

    private static IRenderedComponent<Chat> OpenChat(BunitContext page)
    {
        IRenderedComponent<Chat> chat = page.Render<Chat>();
        WaitUntilIdle(chat);
        return chat;
    }

    private static void WaitUntilIdle(IRenderedComponent<Chat> chat) =>
        chat.WaitForAssertion(() => Assert.False(chat.Find("form input").HasAttribute("disabled")), Patience);

    // Not awaited: the turn may be waiting for something the test does next.
    private static void Send(IRenderedComponent<Chat> chat, string text)
    {
        chat.Find("form input").Input(text);
        _ = chat.Find("form").SubmitAsync();
    }

    private static string[] Messages(IRenderedComponent<Chat> chat) =>
        [.. chat.FindAll(".message").Select(static message => message.TextContent.Trim())];

    private static IElement Button(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> page, string text) =>
        page.FindAll("button").First(button => button.TextContent.Trim() == text);
}
