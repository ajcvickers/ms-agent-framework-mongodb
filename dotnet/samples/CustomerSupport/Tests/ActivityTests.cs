using BehindTheScenes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;

namespace CustomerSupport.Tests;

/// <summary>What the "behind the scenes" panel is given about a turn.</summary>
public sealed class ActivityTests(SupportDatabase database) : SupportStoreTest(database)
{
    [Fact]
    public async Task ATurnListsItsToolCallAndThePassagesItFound()
    {
        await EventuallyAsync(() => SearchHelpAsync("broken spokes"), static found => found.Contains("Wheel warranty", StringComparison.Ordinal));
        var model = new ScriptedModel(
            new FunctionCallContent("call-1", "search_help", new Dictionary<string, object?> { ["userQuestion"] = "broken spokes" }),
            new TextContent("Yes [Wheel warranty]"));

        Activity activity = await RecordAsync(Open(Store, model, NewCustomer("Ines"), "a").SendAsync("Does the warranty cover broken spokes?"));

        ToolCall call = Assert.Single(activity.ToolCalls);
        Assert.Equal(("search_help", false), (call.Name, call.NeedsApproval));
        Assert.Contains("\"userQuestion\": \"broken spokes\"", call.Arguments, StringComparison.Ordinal);
        Assert.Contains("Wheel warranty", call.Result, StringComparison.Ordinal);
        MongoDBRetrieval retrieval = Assert.Single(activity.Retrievals);
        Assert.Equal("broken spokes", retrieval.Query);
        Assert.Contains(retrieval.Results, static passage => passage.SourceName == "Wheel warranty");
    }

    [Fact]
    public async Task ATurnListsTheDocumentsItWrote()
    {
        Activity activity = await RecordAsync(
            Open(Store, new ScriptedModel(new TextContent("Hello Inès")), NewCustomer("Inès"), "a").SendAsync("My bike is a “Tarn 3”"));

        string[] history = [.. Inserted(activity, "chat_history")];
        Assert.Equal(2, history.Length);
        Assert.Contains("My bike is a “Tarn 3”", history[0], StringComparison.Ordinal);
        Assert.Contains("Hello Inès", history[1], StringComparison.Ordinal);
        Assert.Contains("numbers]", Assert.Single(Inserted(activity, "memories")), StringComparison.Ordinal);
        Assert.Contains(activity.Writes, static write => write is { Collection: "agent_sessions", Count: 1 });
    }

    [Fact]
    public async Task ARefundIsListedAsWaitingAndThenWithItsResultAndItsWorkflow()
    {
        var model = new ScriptedModel(RefundCall("call-1", "SW-1002"), new TextContent("A manager will look at it."));
        SupportConversation conversation = Open(Store, model, Ines, Guid.NewGuid().ToString("N"));

        ToolCall asked = Assert.Single((await RecordAsync(conversation.SendAsync("Please refund my wheels"))).ToolCalls);
        string request = Assert.Single(await conversation.GetPendingConfirmationsAsync()).RequestId;
        Activity confirmed = await RecordAsync(conversation.ConfirmAsync(new Dictionary<string, bool> { [request] = true }));

        Assert.Equal(("request_refund", true, null), (asked.Name, asked.NeedsApproval, asked.Result));
        ToolCall ran = Assert.Single(confirmed.ToolCalls);
        Assert.Equal(("request_refund", false), (ran.Name, ran.NeedsApproval));
        Assert.Equal("The refund for order SW-1002 is waiting for a manager to approve it.", ran.Result);
        Assert.Contains("SW-1002", Assert.Single(Inserted(confirmed, "refunds")), StringComparison.Ordinal);
        Assert.NotEmpty(Inserted(confirmed, "workflow_checkpoints"));
    }

    [Fact]
    public async Task TurnsAtTheSameTimeEachListTheirOwn()
    {
        var release = new TaskCompletionSource();
        Task<Activity> first = RecordAsync(Open(
            Store, new ScriptedModel(new ScriptedReply([new TextContent("ok")], after: release.Task)), NewCustomer("Ines"), "a").SendAsync("from Ines"));
        Activity second = await RecordAsync(Open(Store, new ScriptedModel(new TextContent("ok")), NewCustomer("Tomasz"), "a").SendAsync("from Tomasz"));
        release.SetResult();

        Assert.Contains("from Tomasz", Inserted(second, "chat_history").First(), StringComparison.Ordinal);
        Assert.DoesNotContain(second.Writes, static write => write.Documents.Any(static document => document.Contains("from Ines", StringComparison.Ordinal)));
        Assert.Contains("from Ines", Inserted(await first, "chat_history").First(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyWhatWasReallyWrittenIsListed()
    {
        IMongoCollection<BsonDocument> scratch = Collection("scratch");
        await scratch.InsertOneAsync(new BsonDocument("_id", "before"));
        using ActivityRecording recording = Recorder.Start();

        await Assert.ThrowsAsync<MongoWriteException>(() => scratch.InsertOneAsync(new BsonDocument("_id", "before")));
        await scratch.DeleteOneAsync(new BsonDocument("_id", "missing"));
        await scratch.UpdateOneAsync(new BsonDocument("_id", "before"), new BsonDocument("$set", new BsonDocument("_id", "before")));
        using (IClientSessionHandle session = await scratch.Database.Client.StartSessionAsync())
        {
            session.StartTransaction();
            await scratch.InsertOneAsync(session, new BsonDocument("_id", "aborted"));
            await session.AbortTransactionAsync();
            session.StartTransaction();
            await scratch.InsertOneAsync(session, new BsonDocument("_id", "committed"));
            Assert.Empty(recording.Activity.Writes);
            await session.CommitTransactionAsync();
        }

        await scratch.FindOneAndUpdateAsync(new BsonDocument("_id", "before"), new BsonDocument("$set", new BsonDocument("seen", true)));
        await scratch.UpdateOneAsync(
            new BsonDocument("_id", "upserted"), new BsonDocument("$set", new BsonDocument("seen", true)), new UpdateOptions { IsUpsert = true });
        await scratch.FindOneAndDeleteAsync(new BsonDocument("_id", "before"));
        await scratch.DeleteManyAsync(new BsonDocument("_id", new BsonDocument("$in", new BsonArray { "upserted", "committed" })));
        recording.Dispose();
        await scratch.InsertOneAsync(new BsonDocument("_id", "after"));

        Assert.Equal(
            [(WriteKind.Inserted, 1), (WriteKind.Updated, 1), (WriteKind.Updated, 1), (WriteKind.Deleted, 1), (WriteKind.Deleted, 2)],
            recording.Activity.Writes.Select(static write => (write.Kind, write.Count)));
        Assert.Contains("committed", Assert.Single(recording.Activity.Writes[0].Documents), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASearchAfterTheTurnIsNotListed()
    {
        ActivityRecording recording = Recorder.Start();
        await SearchHelpAsync("broken spokes");
        recording.Dispose();
        await SearchHelpAsync("chain length");

        Assert.Equal("broken spokes", Assert.Single(recording.Activity.Retrievals).Query);
    }

    [Fact]
    public async Task LongValuesAreCutShort()
    {
        using ActivityRecording recording = Recorder.Start();
        await Collection("scratch").InsertOneAsync(new BsonDocument
        {
            { "text", new string('x', 5000) },
            { "nested", new BsonArray { new BsonDocument("vector", new BsonArray(Enumerable.Range(0, 768))) } },
            { "few", new BsonArray { 1, 2, 3 } },
            { "file", new BsonBinaryData(new byte[4000]) },
        });

        string document = Assert.Single(Assert.Single(recording.Activity.Writes).Documents);
        Assert.Contains("(5000 characters)", document, StringComparison.Ordinal);
        Assert.Contains("[768 numbers]", document, StringComparison.Ordinal);
        Assert.Contains("[1, 2, 3]", document, StringComparison.Ordinal);
        Assert.Contains("[4000 bytes]", document, StringComparison.Ordinal);
        Assert.InRange(document.Length, 1, 1000);
    }

    private static IEnumerable<string> Inserted(Activity activity, string collection) =>
        activity.Writes.Where(write => write.Collection == collection && write.Kind == WriteKind.Inserted).SelectMany(static write => write.Documents);
}
