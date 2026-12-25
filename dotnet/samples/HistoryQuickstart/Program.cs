using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Driver;

string uri = Environment.GetEnvironmentVariable("MONGODB_URI") ??
    throw new InvalidOperationException("Set MONGODB_URI.");
string database = Environment.GetEnvironmentVariable("MONGODB_DATABASE") ??
    throw new InvalidOperationException("Set MONGODB_DATABASE.");
string collection = Environment.GetEnvironmentVariable("MONGODB_HISTORY_COLLECTION") ??
    "chat_history";
// Whose conversation this is. In an application, the user comes from the authenticated caller. For an agent run, set it
// on the session instead: session.SetMongoDBIdentity(conversation).
var conversation = new MongoDBSessionIdentity(
    Environment.GetEnvironmentVariable("MONGODB_HISTORY_SESSION_ID") ?? "history-quickstart-session",
    userId: "user-123");

var history = new MongoDBChatHistoryProvider(
    new MongoClient(uri).GetDatabase(database),
    new MongoDBChatHistoryProviderOptions
    {
        CollectionName = collection,
        ApplicationId = Environment.GetEnvironmentVariable("MONGODB_HISTORY_APPLICATION_ID") ??
            "history-quickstart",
        AgentId = Environment.GetEnvironmentVariable("MONGODB_HISTORY_AGENT_ID") ??
            "sample-agent",
        MaxMessages = 20,
    });

// SaveMessagesAsync and ClearMessagesAsync use a transaction, so MONGODB_URI must point at a replica set, sharded
// cluster or mongos (Atlas Local works). Against a standalone mongod they throw MongoDBCapabilityException.
await history.EnsureIndexesAsync();
await history.SaveMessagesAsync(
    conversation,
    [
        new ChatMessage(ChatRole.User, "Hello from MongoDB Chat History.")
        {
            MessageId = $"sample-{Guid.NewGuid():N}",
        },
    ]);

foreach (ChatMessage message in await history.GetMessagesAsync(conversation))
{
    Console.WriteLine($"{message.Role}: {message.Text}");
}

if (string.Equals(
    Environment.GetEnvironmentVariable("MONGODB_HISTORY_CLEAR"),
    "true",
    StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine($"Cleared {await history.ClearMessagesAsync(conversation)} messages.");
}
