using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>Deleting everything one user said, across their sessions.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "integration-history")]
public sealed class MongoDBChatHistoryClearUserTests : HistoryRealServerTestBase
{
    // Each session's one message names whose it is; only the first two are user u's, of no tenant, at this agent.
    private static readonly (string Text, string AgentId, MongoDBSessionIdentity Identity)[] Saved =
    [
        ("u first", "agent", new("first", "u")),
        ("u second", "agent", new("second", "u")),
        ("v", "agent", new("first", "v")),
        ("nobody", "agent", new("first")),
        ("u of tenant t", "agent", new("first", "u", "t")),
        ("u at another agent", "other-agent", new("first", "u")),
    ];

    [Theory]
    [InlineData("u", null, new[] { "u first", "u second" })]
    [InlineData(" u ", null, new[] { "u first", "u second" })]
    [InlineData("u", "t", new[] { "u of tenant t" })]
    [InlineData("u", " t ", new[] { "u of tenant t" })]
    [InlineData("w", null, new string[0])]
    public async Task ClearingAUserDeletesEverySessionOfThatUserAndNothingElse(
        string userId, string? tenantId, string[] deleted)
    {
        await SaveAllAsync();
        int before = (await AllDocumentsAsync()).Count;

        Assert.Equal(deleted.Length, await CreateProvider().ClearUserMessagesAsync(userId, tenantId));

        Assert.Equal(
            Saved.Select(saved => saved.Text).Except(deleted).Order(StringComparer.Ordinal),
            (await MessageDocumentsAsync()).Select(Text).Order(StringComparer.Ordinal));
        // Each cleared session's counter went with its message.
        Assert.Equal(before - (2 * deleted.Length), (await AllDocumentsAsync()).Count);
    }

    [Fact]
    public async Task ASessionOfAClearedUserStartsAnew()
    {
        await SaveAllAsync();
        MongoDBChatHistoryProvider provider = CreateProvider();
        await provider.ClearUserMessagesAsync("u");

        await provider.SaveMessagesAsync(new("first", "u"), [new ChatMessage(ChatRole.User, "again")]);

        Assert.Equal("again", Assert.Single(await provider.GetMessagesAsync(new("first", "u"))).Text);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("u", "")]
    [InlineData("u", "  ")]
    public async Task ClearingAUserNeedsTheUserAndRefusesABlankTenant(string? userId, string? tenantId)
    {
        await SaveAllAsync();

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => CreateProvider().ClearUserMessagesAsync(userId!, tenantId));

        Assert.Equal(Saved.Length, (await MessageDocumentsAsync()).Count);
    }

    // A session is found by its messages: whatever a failed clear leaves must still have one, or its counter, which names
    // the user, stays for good.
    [Fact(Timeout = 60_000)]
    public async Task AClearOfAUserThatFailsAtItsLastStepIsFinishedByRunningItAgain()
    {
        await PrepareAsync();
        await CreateProvider().SaveMessagesAsync(new("session", "u"), [new ChatMessage(ChatRole.User, "hello")]);
        // A whole number of batches, so that nothing is left over for the transaction.
        await LargeHistory.SeedAsync(Collection, MongoDBChatHistoryProvider.ClearBatchSize);
        var injector = FaultInjector.Over(Collection)
            .FailBefore("DeleteOneAsync", 1, new TimeoutException("the counter delete"));

        await Assert.ThrowsAnyAsync<MongoDBAgentFrameworkException>(
            () => CreateProvider(injector.Collection).ClearUserMessagesAsync("u"));
        await CreateProvider().ClearUserMessagesAsync("u");

        Assert.Empty(await AllDocumentsAsync());
    }

    [Fact]
    public async Task ClearingAUserReadsOnlyThatUsersDocuments()
    {
        var recorder = new CommandRecorder { DatabaseName = Db.Name };
        using MongoClient recording = RecordingClients.Create(MongoTestEnvironment.Uri, recorder);
        MongoDBChatHistoryProvider provider = CreateProvider(RecordingCollection(recording));
        await provider.EnsureIndexesAsync();
        foreach (string user in new[] { "v", "w" })
        {
            await provider.SaveMessagesAsync(new("s", user), Enumerable.Range(0, 20)
                .Select(i => new ChatMessage(ChatRole.User, $"m{i}")).ToArray());
        }

        foreach (string session in new[] { "first", "second" })
        {
            await provider.SaveMessagesAsync(new(session, "u"), [new ChatMessage(ChatRole.User, "mine")]);
        }

        List<BsonDocument> before = await AllDocumentsAsync();
        recorder.Clear();
        await provider.ClearUserMessagesAsync("u");
        IReadOnlyList<BsonDocument> commands = recorder.Documents;
        // Put the documents back, so each command is explained against at least what it saw.
        await Collection.DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        await LargeHistory.InsertAsync(Collection, before);

        string[] sessionFields = ["lsid", "txnNumber", "startTransaction", "autocommit", "$db", "$clusterTime",
            "readConcern", "writeConcern", "$readPreference", "maxTimeMS"];
        int explained = 0;
        foreach (BsonDocument command in commands)
        {
            string name = command.GetElement(0).Name;
            if (name is "getMore" or "killCursors" or "commitTransaction" or "abortTransaction")
            {
                continue;
            }

            BsonDocument explainable =
                MongoDB.Bson.Serialization.BsonSerializer.Deserialize<BsonDocument>(command.ToBson());
            foreach (string field in sessionFields)
            {
                explainable.Remove(field);
            }

            BsonDocument explain = await Db.Database.RunCommandAsync<BsonDocument>(
                new BsonDocument { { "explain", explainable }, { "verbosity", "executionStats" } });
            string plan = explain["queryPlanner"]["winningPlan"].ToJson();
            long examined = explain["executionStats"]["totalDocsExamined"].ToInt64();
            // The user has two messages and two counters; the other users have 42 documents.
            Assert.False(plan.Contains("COLLSCAN"), $"{command}: {plan}");
            Assert.True(examined <= 4, $"{command} examined {examined}: {plan}");
            explained++;
        }

        // The search for each session, and each session's counter and message deletes.
        Assert.True(explained >= 7, $"{explained} commands were explained.");
    }

    private static string Text(BsonDocument message) =>
        Saved.Select(saved => saved.Text)
            .Single(text => message.ToJson().Contains($"\"{text}\"", StringComparison.Ordinal));

    private async Task SaveAllAsync()
    {
        await PrepareAsync();
        foreach ((string text, string agentId, MongoDBSessionIdentity identity) in Saved)
        {
            MongoDBChatHistoryProviderOptions options = Options();
            options.AgentId = agentId;
            await CreateProvider(options: options)
                .SaveMessagesAsync(identity, [new ChatMessage(ChatRole.User, text)]);
        }
    }
}
