using System.Net;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>One provider serves everyone, so an outage must not leave every failed save in it for good (R-088).</summary>
public sealed class MongoDBChatHistoryAbandonedSavesTests
{
    [Fact]
    public async Task OnlyTheMostRecentFailedSavesKeepTheirIds()
    {
        const int kept = AbandonedSaves.Max;
        string ids = "";
        FaultInjector injector = FaultInjector.Over(LazyCollection.Create());
        for (int call = 1; call <= kept + 4; call++)
        {
            // The first call of a save looks for its ids; nothing reaches a server.
            injector.OnCall("FindAsync", call, args =>
            {
                ids = args.OfType<FilterDefinition<BsonDocument>>().Single()
                    .Render(new(BsonDocumentSerializer.Instance, BsonSerializer.SerializerRegistry)).ToJson();
                throw new MongoConnectionException(
                    new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017))), "offline");
            });
        }

        await using var provider = new MongoDBChatHistoryProvider(
            injector.Collection, new MongoDBChatHistoryProviderOptions { ApplicationId = "app", AgentId = "agent" });
        string oldest = await FailAsync("oldest");
        string second = await FailAsync("second");
        for (int i = 2; i <= kept; i++)
        {
            await FailAsync($"message {i}");
        }

        // One more than is kept. The second is now the oldest one kept: this attempt reuses its id and makes it the newest.
        Assert.Equal(second, await FailAsync("second"));
        Assert.NotEqual(oldest, await FailAsync("oldest"));
        Assert.Equal(second, await FailAsync("second"));

        async Task<string> FailAsync(string text)
        {
            await Assert.ThrowsAsync<MongoDBPersistenceException>(
                () => provider.SaveMessagesAsync(new("session"), [new ChatMessage(ChatRole.User, text)]));
            return ids;
        }
    }
}
