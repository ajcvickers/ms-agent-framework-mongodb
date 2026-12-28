using AngleSharp.Dom;
using BehindTheScenes;
using Bunit;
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
public sealed class PageTests(SupportDatabase database) : SupportAppTest(database)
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
        Assert.Equal("SW-1002", Assert.Single(await App.Shop.GetCustomerRefundsAsync(Ines.Id)).OrderNumber);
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
        string id = Assert.Single((await App.Sessions.ListAsync(Ines.Id)).Items).SessionId;
        await Open(App, new ScriptedModel(RefundCall("call-1", "SW-1002")), Ines, id).SendAsync("Please refund my wheels").ToAgentResponseAsync();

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
        string id = Assert.Single((await App.Sessions.ListAsync(Ines.Id)).Items).SessionId;

        Send(chat, "Are you there?");
        await Open(App, new ScriptedModel(new TextContent("In both")), Ines, id).SendAsync("Here too?").ToAgentResponseAsync();
        answer.SetResult();

        chat.WaitForAssertion(() => Assert.Contains("another window", chat.Find("[role=status]").TextContent, StringComparison.Ordinal), Patience);
        Assert.Contains("In both", Messages(chat));
        Assert.Contains("Yes", Messages(chat));
    }

    [Fact]
    public async Task TheDemoCanBeResetFromTheChatPage()
    {
        await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes");
        await using BunitContext page = await PageAsync(new ScriptedModel(new TextContent("Hello")));
        IRenderedComponent<Chat> chat = OpenChat(page);
        Send(chat, "Good morning");
        WaitUntilIdle(chat);

        await Button(chat, "Reset demo data").ClickAsync();
        Assert.Single(await App.Shop.GetCustomerRefundsAsync(Ines.Id));
        await Button(chat, "Delete everything").ClickAsync();

        chat.WaitForAssertion(() => Assert.Empty(chat.FindAll(".message")), Patience);
        Assert.Empty(await App.Shop.GetCustomerRefundsAsync(Ines.Id));
        Assert.Empty((await App.Sessions.ListAsync(Ines.Id)).Items);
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
        await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes");
        await using BunitContext page = Context(App, new ScriptedModel(), Refunds(App));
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
        var app = new SupportApp(gone, new WordEmbeddings(), new CustomerSupportOptions
        {
            EmbeddingModel = "words",
            EmbeddingDimensions = 256,
        });
        await using BunitContext page = Context(app, new ScriptedModel(), Refunds(app));

        page.Render<Chat>().WaitForElement(".error", Patience);
        page.Render<Refunds>().WaitForElement(".error", Patience);
        page.Render<YourData>().WaitForElement(".error", Patience);
    }

    [Fact]
    public async Task AManagerSeesWhenAPaymentFailed()
    {
        await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes");
        await using BunitContext page = Context(
            App, new ScriptedModel(), Refunds(App, pay: static (_, _) => throw new HttpRequestException("The payment service is down.")));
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
        await App.Shop.TryAddRefundAsync(refund);
        int payments = 0;
        // The first attempt fails, which must not keep the app from starting.
        var service = Refunds(App, clock, (_, _) => ++payments == 1 ? throw new HttpRequestException("The payment service is down.") : Task.CompletedTask);
        using var setup = new SetupService(App.Database, service, NullLogger<SetupService>.Instance, clock);
        await setup.StartAsync(CancellationToken.None);
        await setup.Ready.WaitAsync(Patience);
        await EventuallyAsync(() => App.Shop.GetRefundAsync("r-1"), static stuck => stuck!.Status == RefundStatus.Approved);

        await EventuallyAsync(
            () =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return App.Shop.GetRefundAsync("r-1");
            },
            static finished => finished!.Status == RefundStatus.Refunded);
        await setup.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TheCustomerChosenInTheChatSeesWhatIsRememberedAndCanForgetIt()
    {
        await Open(App, new ScriptedModel(new TextContent("ok")), Ines, NewId()).SendAsync("I have a tandem").ToAgentResponseAsync();
        await Open(App, new ScriptedModel(new TextContent("ok")), Tomasz, NewId()).SendAsync("Nobody is home before six").ToAgentResponseAsync();
        await using BunitContext page = await PageAsync(new ScriptedModel());
        IRenderedComponent<Chat> chat = OpenChat(page);
        await chat.Find("#customer").ChangeAsync(Tomasz.Id);
        WaitUntilIdle(chat);

        IRenderedComponent<YourData> data = page.Render<YourData>();
        data.WaitForAssertion(() => Assert.Contains("Nobody is home", Assert.Single(data.FindAll("tbody tr")).TextContent, StringComparison.Ordinal), Patience);
        await Button(data, "Forget").ClickAsync();

        data.WaitForAssertion(() => Assert.Contains("Nothing is remembered", data.Markup, StringComparison.Ordinal), Patience);
        Assert.Contains("memories", data.Find(".activity .write").TextContent, StringComparison.Ordinal);
        Assert.NotEmpty(await App.CustomerData.GetMemoriesAsync(Ines.Id));
        // The chat is shown anew when the customer goes back to it.
        IRenderedComponent<Chat> again = OpenChat(page);
        Assert.Equal(Tomasz.Id, again.Find("#customer").GetAttribute("value"));
    }

    [Fact]
    public async Task AChangeOfCustomerThatFailsDoesNotLeaveTheOtherCustomersConversationOpen()
    {
        MongoClientSettings settings = Collection("orders").Database.Client.Settings.Clone();
        // Another name gives the client connections of its own, so closing it does not close those of the other tests.
        settings.ApplicationName = nameof(AChangeOfCustomerThatFailsDoesNotLeaveTheOtherCustomersConversationOpen);
        using var client = new MongoClient(settings);
        SupportApp app = Reopen(client);
        var model = new ScriptedModel(new TextContent("Hello"), new TextContent("never sent"));
        await using BunitContext page = Context(app, model, Refunds(app));
        IRenderedComponent<Chat> chat = OpenChat(page);
        await Button(chat, "New conversation").ClickAsync();
        WaitUntilIdle(chat);
        Send(chat, "Good morning");
        chat.WaitForAssertion(() => Assert.Equal(["Good morning", "Hello"], Messages(chat)), Patience);
        WaitUntilIdle(chat);

        client.Dispose();
        await chat.Find("#customer").ChangeAsync(Tomasz.Id);

        chat.WaitForElement(".error", Patience);
        Assert.Empty(Messages(chat));
        Assert.True(chat.Find("form input").HasAttribute("disabled"));
    }

    [Fact]
    public async Task ACustomerDeletesTheirDataOnceNoRefundIsWaiting()
    {
        await Open(App, new ScriptedModel(new TextContent("ok")), Ines, NewId()).SendAsync("I have a tandem").ToAgentResponseAsync();
        Refund waiting = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes")).Refund!;
        await using BunitContext page = Context(App, new ScriptedModel(), Refunds(App));
        IRenderedComponent<YourData> data = page.Render<YourData>();
        data.WaitForElement("tbody tr", Patience);

        await Button(data, "Delete my data").ClickAsync();
        Assert.Contains("about Ines", data.Find(".confirm-delete").TextContent, StringComparison.Ordinal);
        Assert.NotEmpty(await App.CustomerData.GetMemoriesAsync(Ines.Id));
        await Button(data, "Delete everything").ClickAsync();
        data.WaitForAssertion(() => Assert.Contains("not finished", data.Find("[role=status]").TextContent, StringComparison.Ordinal), Patience);
        Assert.NotEmpty(data.FindAll("tbody tr"));

        await Refunds(App).DecideAsync(waiting.Id, approved: false, "maja");
        await Button(data, "Delete my data").ClickAsync();
        await Button(data, "Delete everything").ClickAsync();

        data.WaitForAssertion(() => Assert.Contains("is deleted", data.Find("[role=status]").TextContent, StringComparison.Ordinal), Patience);
        Assert.Empty(data.FindAll("tbody tr"));
        Assert.Empty((await App.Sessions.ListAsync(Ines.Id)).Items);
    }

    [Fact]
    public async Task AManagersDecisionShowsUpInTheCustomersOpenChat()
    {
        string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes")).Refund!.Id;
        await Refunds(App).RequestAsync(Tomasz.Id, "SW-1004", "wrong size");
        SupportApp app = Reopen();
        using RefundFeed feed = await StartFeedAsync(app);
        await using BunitContext page = await PageAsync(new ScriptedModel(new TextContent("You are welcome")), app);
        IRenderedComponent<Chat> chat = OpenChat(page);
        Assert.Equal("SW-1002: waiting for a manager", Assert.Single(chat.FindAll(".refunds li")).TextContent.Trim());
        Assert.Empty(chat.FindAll(".decided"));

        await Refunds(App).DecideAsync(id, approved: true, "maja");

        chat.WaitForAssertion(() => Assert.Contains("SW-1002 has been refunded", chat.Find(".decided").TextContent, StringComparison.Ordinal), Patience);
        Assert.Equal("SW-1002: refunded", Assert.Single(chat.FindAll(".refunds li")).TextContent.Trim());

        // The conversation goes on without it. The list keeps it.
        Send(chat, "Thank you");
        WaitUntilIdle(chat);
        Assert.Empty(chat.FindAll(".decided"));
        Assert.Single(chat.FindAll(".refunds li"));
        await feed.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ARefundThatNoManagerDecidedIsListedButNotAnnounced()
    {
        SupportApp app = Reopen();
        using RefundFeed feed = await StartFeedAsync(app);
        await using BunitContext page = await PageAsync(new ScriptedModel(), app);
        IRenderedComponent<Chat> chat = OpenChat(page);
        Assert.Empty(chat.FindAll(".refunds li"));

        await Refunds(App).RequestAsync(Ines.Id, "SW-1001", "wrong size");

        chat.WaitForAssertion(() => Assert.Equal("SW-1001: refunded", Assert.Single(chat.FindAll(".refunds li")).TextContent.Trim()), Patience);
        Assert.Empty(chat.FindAll(".decided"));
        await feed.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RefundsComeAndGoOnAManagersOpenPage()
    {
        SupportApp app = Reopen();
        using RefundFeed feed = await StartFeedAsync(app);
        await using BunitContext page = Context(app, new ScriptedModel(), Refunds(app));
        IRenderedComponent<Refunds> refunds = page.Render<Refunds>();
        refunds.WaitForAssertion(() => Assert.Contains("No refunds are waiting", refunds.Markup, StringComparison.Ordinal), Patience);

        string id = (await Refunds(App).RequestAsync(Ines.Id, "SW-1002", "broken spokes")).Refund!.Id;
        refunds.WaitForAssertion(() => Assert.Contains("SW-1002", Assert.Single(refunds.FindAll("tbody tr")).TextContent, StringComparison.Ordinal), Patience);

        await Refunds(App).DecideAsync(id, approved: false, "piotr");
        refunds.WaitForAssertion(() => Assert.Contains("No refunds are waiting", refunds.Markup, StringComparison.Ordinal), Patience);
        await feed.StopAsync(CancellationToken.None);
    }

    private async Task<BunitContext> PageAsync(ScriptedModel model, SupportApp? app = null)
    {
        foreach (string collection in (string[])["chat_history", "agent_sessions"])
        {
            await Collection(collection).DeleteManyAsync(new MongoDB.Bson.BsonDocument());
        }

        return Context(app ?? App, model, Refunds(app ?? App));
    }

    private BunitContext Context(SupportApp app, ScriptedModel model, RefundService refunds)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLogging().AddSingleton(Recorder).AddSingleton(refunds)
            .AddSingleton(app.Shop).AddSingleton(app.CustomerData).AddSingleton(app.Feed).AddScoped<SignedIn>().AddSingleton(app.Database).AddSingleton(app.Sessions).AddSingleton(app.Agent(model, refunds));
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
