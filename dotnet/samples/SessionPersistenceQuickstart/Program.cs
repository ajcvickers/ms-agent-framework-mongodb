using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;

// Session Store: save an agent's session, load it elsewhere, and notice when someone else saved it in between.

var agent = new ChatClientAgent(
    SampleSettings.ChatClient(),
    instructions: "You help the customers of a bicycle shop. Answer in one sentence.");
var store = new MongoDBAgentSessionStore(SampleSettings.Database(), new MongoDBAgentSessionStoreOptions
{
    CollectionName = "session_quickstart",
    ApplicationId = "session-quickstart",
    AgentId = "assistant",
    Retention = TimeSpan.FromDays(30),   // MongoDB deletes a session that has not been saved for this long.
});
await store.EnsureIndexesAsync();   // Once, at deployment.

// Whose session this is. In an application, the user comes from the authenticated caller.
var identity = new MongoDBSessionIdentity("conversation-1", userId: "user-123");

// CreateAsync refuses a session that is already there, as when an earlier run of this sample was interrupted.
await store.DeleteAsync(identity);

AgentSession session = await agent.CreateSessionAsync();
await AskAsync("My order is SW-1042, and it has not arrived.", session);
MongoDBAgentSessionRecord created = await store.CreateAsync(identity, session, agent);
Console.WriteLine($"Saved the session. It expires on {created.ExpiresAt:d}.");

// As in another process: everything the agent knows comes from the stored session.
MongoDBAgentSessionRecord loaded = await store.GetAsync(identity, agent)
    ?? throw new InvalidOperationException("The session is gone.");
await AskAsync("Which order was I asking about?", loaded.Session);
await store.SetAsync(identity, loaded.Session, agent, expectedVersion: loaded.Version);

// The first copy knows nothing of that turn. Saving it would lose the turn, and its version says so.
try
{
    await store.SetAsync(identity, session, agent, expectedVersion: created.Version);
}
catch (MongoDBConcurrencyException)
{
    Console.WriteLine("The older copy was refused: load the session again and repeat the turn.");
}

// A session is found only with the identity that it was stored under.
MongoDBAgentSessionRecord? stolen = await store.GetAsync(new MongoDBSessionIdentity("conversation-1", userId: "user-456"), agent);
Console.WriteLine($"Another user finds a session: {stolen is not null}");

MongoDBAgentSessionPage page = await store.ListAsync("user-123", limit: 10);
Console.WriteLine($"user-123 has {page.Items.Count} session(s).");
Console.WriteLine($"Deleted: {await store.DeleteAsync(identity)}");

async Task AskAsync(string question, AgentSession session)
{
    Console.WriteLine($"User: {question}");
    Console.WriteLine($"Agent: {await agent.RunAsync(question, session)}");
}
