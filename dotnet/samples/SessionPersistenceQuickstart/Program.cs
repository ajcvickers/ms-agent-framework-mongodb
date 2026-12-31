using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Driver;
using System.Runtime.CompilerServices;
using System.Text.Json;

#pragma warning disable MAAI001

string uri = Environment.GetEnvironmentVariable("MONGODB_URI") ??
    throw new InvalidOperationException("Set MONGODB_URI.");
string database = Environment.GetEnvironmentVariable("MONGODB_DATABASE") ??
    throw new InvalidOperationException("Set MONGODB_DATABASE.");
string collection = Environment.GetEnvironmentVariable("MONGODB_SESSION_COLLECTION") ??
    "agent_sessions";
// Whose session this is. In an application, the user comes from the authenticated caller.
var identity = new MongoDBSessionIdentity(
    Environment.GetEnvironmentVariable("MONGODB_SESSION_ID") ?? "session-quickstart-session",
    userId: "user-123");

var store = new MongoDBAgentSessionStore(
    new MongoClient(uri).GetDatabase(database),
    new MongoDBAgentSessionStoreOptions
    {
        CollectionName = collection,
        ApplicationId = Environment.GetEnvironmentVariable("MONGODB_SESSION_APPLICATION_ID") ??
            "session-quickstart",
        AgentId = Environment.GetEnvironmentVariable("MONGODB_SESSION_AGENT_ID") ??
            "sample-agent",
        Retention = TimeSpan.FromDays(30),
    });

await store.EnsureIndexesAsync();

// Only the agent can turn its sessions into JSON and back, so the store takes it on every call. DemoAgent below is the
// smallest one that can; an application passes its own agent.
var agent = new DemoAgent();

var bag = new AgentSessionStateBag();
bag.SetValue("turn_count", (object)1);
bag.SetValue("last_message", "Hello from MongoDB Session Store.");

// CreateAsync refuses a session that is there with other content, as an earlier run of this sample leaves it.
await store.DeleteAsync(identity);

MongoDBAgentSessionRecord created = await store.CreateAsync(identity, new DemoSession(bag), agent);
Console.WriteLine($"Created session '{created.SessionId}' at version {created.Version}.");

MongoDBAgentSessionRecord? loaded = await store.GetAsync(identity, agent);
if (loaded is not null)
{
    Console.WriteLine(
        $"Reloaded turn_count={((JsonElement)loaded.Session.StateBag.GetValue<object>("turn_count")!).GetInt32()}, " +
        $"last_message={loaded.Session.StateBag.GetValue<string>("last_message")}");

    var updatedBag = new AgentSessionStateBag();
    updatedBag.SetValue("turn_count", (object)2);
    updatedBag.SetValue("last_message", "Second turn, same session.");
    MongoDBAgentSessionRecord updated = await store.SetAsync(
        identity,
        new DemoSession(updatedBag),
        agent,
        expectedVersion: loaded.Version);
    Console.WriteLine($"Updated session '{updated.SessionId}' to version {updated.Version}.");
}

// The user's sessions, the most recently saved first.
MongoDBAgentSessionPage page = await store.ListAsync(identity.UserId, limit: 10);
foreach (MongoDBAgentSessionSummary summary in page.Items)
{
    Console.WriteLine($"Listed session '{summary.SessionId}' (version {summary.Version}).");
}

if (string.Equals(
    Environment.GetEnvironmentVariable("MONGODB_SESSION_CLEAR"),
    "true",
    StringComparison.OrdinalIgnoreCase))
{
    bool deleted = await store.DeleteAsync(identity);
    Console.WriteLine($"Deleted session: {deleted}.");
}

// AgentSession is abstract with no framework-provided concrete type; a minimal subclass is required to
// hold the AgentSessionStateBag instance passed to the Session Store.
internal sealed class DemoSession : AgentSession
{
    public DemoSession()
    {
    }

    public DemoSession(AgentSessionStateBag stateBag)
        : base(stateBag)
    {
    }
}

// AIAgent has no framework-provided concrete implementation in Microsoft.Agents.AI.Abstractions; this
// minimal agent exists only to exercise the public SerializeSessionAsync/DeserializeSessionAsync surface
// that MongoDBAgentSessionStore is built on.
internal sealed class DemoAgent : AIAgent
{
    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<AgentSession>(new DemoSession());

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(session.StateBag.Serialize());

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedSession,
        JsonSerializerOptions? jsonSerializerOptions,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<AgentSession>(new DemoSession(AgentSessionStateBag.Deserialize(serializedSession)));

    protected override Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? options,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("DemoAgent only demonstrates session persistence, not invocation.");

    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield break;
    }
}
