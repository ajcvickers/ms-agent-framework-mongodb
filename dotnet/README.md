# MongoDB.AgentFramework

`MongoDB.AgentFramework` provides MongoDB-backed integrations for Microsoft Agent Framework.

## Status

The package version is a **pre-1.0 preview** (`0.1.0-preview.*`). The public
API surface, package metadata, and symbols/SourceLink are implemented.

| Area | Packaging readiness | Notes |
| --- | --- | --- |
| Semantic Memory | Packageable | See [Semantic Memory](#semantic-memory) below. |
| Exact Chat History | Packageable | See [Exact Chat History](#exact-chat-history) below. |
| RAG (Vector/FullText/HybridRrf) | Packageable | See [RAG contracts, typed filters, Vector Search (ANN/ENN), FullText, and HybridRrf](#rag-contracts-typed-filters-vector-search-annenn-fulltext-and-hybridrrf) below. |
| Index Management | Packageable | See [Index Management](#index-management) below. |
| Workflow Checkpoint Store | Packageable, complete | Derives from the real public `JsonCheckpointStore` extension point; see [Workflow Checkpoint Store](#workflow-checkpoint-store) below. |
| Session Store | Packageable | An Agent Framework `AgentSessionStore`, which the framework's web hosts can use. See [Session Store](#session-store) below. |

## Supported frameworks

The package targets `net11.0`, `net10.0` and `net472` (.NET Framework 4.7.2 and later). .NET 8 and 9 are not supported,
because Agent Framework 1.29 dropped them. There is no
.NET Standard target: `MongoDB.Driver` 3.x does not ship one that this package could use.

## Creating a provider or store

Each one is created from an `IMongoDatabase`, its options, and optionally an `ILoggerFactory`. Memory and RAG also take an
embedding generator.

```csharp
IMongoDatabase database = new MongoClient(connectionString).GetDatabase("my_app");
```

- **Nothing here is disposable.** The client and the embedding generator stay yours. One `MongoClient` serves the whole
  application.
- **The options are copied and checked at once.** A missing or invalid one is a `MongoDBConfigurationException` from the
  constructor. Changing the options object later has no effect.
- **`CollectionName`** is an option. It has a default everywhere except for RAG, which searches a collection of yours.
- **Read and write concern** are those of the database, unless a section below says otherwise. Use
  `database.WithReadConcern(...)` and `database.WithWriteConcern(...)`.

## Dependency injection

`AddMongoDBAgentFramework` registers the same types in a service collection:

```csharp
builder.Services.AddSingleton<IMongoClient>(new MongoClient(connectionString));
// An IEmbeddingGenerator<string, Embedding<float>> must be registered too, for Memory and RAG.

builder.Services.AddMongoDBAgentFramework("my_app")
    .AddChatHistory(o => { o.ApplicationId = "my-app"; o.AgentId = "assistant"; })
    .AddMemory(o => o.ApplicationId = "my-app")
    .AddSessionStore(o => { o.ApplicationId = "my-app"; o.AgentId = "assistant"; })
    .AddRetriever("help", o => o.CollectionName = "help_articles")
    .AddCheckpointStore("refund", o => o.WorkflowId = "refund")
    .EnsureIndexesOnStartup();   // or ValidateIndexesOnStartup()
```

- Each component is a singleton of its own type: ask for `MongoDBMemoryProvider`, not `AIContextProvider`, which is not
  registered. Each is also listed as an `IMongoDBIndexSetup`.
- A name makes it a keyed singleton (`[FromKeyedServices("help")] MongoDBRetriever`), so there can be several of one
  type. For Chat History and the Session Store the name is also the `AgentId`, unless one is set.
- The options are standard .NET options under that name, so `builder.Services.Configure<MongoDBMemoryProviderOptions>(section)`
  binds them from configuration. The `Add*` call still needs a delegate, which can be `_ => { }`.
- For another database, give `AddMongoDBAgentFramework` a function that returns it. For several, call it once for each: what
  `StoreAttachmentsInGridFS` turns on is only for the components added to the same call.
- Without a startup call nothing runs at start. `EnsureIndexesOnStartup` creates what is missing and holds the start until
  the search indexes are ready, logging each state. `ValidateIndexesOnStartup` changes nothing and stops the start if an
  index is missing, differs or is not ready. The last of the two calls wins.

## Whose conversation is it?

One agent with one set of providers serves every user. Say whose conversation a run belongs to by setting an identity on
its session:

```csharp
AgentSession session = await agent.CreateSessionAsync();
session.SetMongoDBIdentity(new MongoDBSessionIdentity("conversation-42", userId: "user-123", tenantId: "contoso"));

await agent.RunAsync("Hello", session);
```

Chat History and Memory read it from there. The user and the tenant are optional for Chat History; Memory needs a user.
A run without an identity fails with `InvalidOperationException`: nothing is guessed.

Take the values from the authenticated caller, never from the model or the message. The identity is stored with the
session, but Chat History and Memory don't act on one that was only read back: a run with a session you restored fails
until you set the identity again. The [Session Store](#session-store) does that for you: a session it returns has the
identity you asked for, whatever was stored.

A workflow creates and restores the sessions of the agents it hosts. To give them an identity, wrap the agent in a
`DelegatingAIAgent` that calls `SetMongoDBIdentity` in `CreateSessionCoreAsync` and `DeserializeSessionCoreAsync`. If only
your application can write the stored sessions and checkpoints, you can instead set `TrustStoredIdentity` on the Chat
History and Memory options, and set the identity only when a session is created.

An agent used as a tool (`AsAIFunction`) gets a session from Agent Framework too. Unless you pass it one that has an
identity, Chat History can't be used there, and Memory only with a `StateFactory` that doesn't need one.

## Showing and deleting a user's data

Each store deletes what it holds about one user. Take the user and tenant from the authenticated caller.

```csharp
// Memory: AnyAgent reaches the memories that single agents keep.
await memory.ClearAsync(new MongoDBMemoryScope
{
    ApplicationId = "my-app",
    UserId = userId,
    TenantId = tenantId,
    AnyAgent = true,
});

// Chat History: every session of this provider's application and agent.
await history.ClearUserMessagesAsync(userId, tenantId);

// Session Store: delete what it lists.
string? page = null;
do
{
    MongoDBAgentSessionPage listed = await sessions.ListAsync(userId, tenantId, continuationToken: page);
    foreach (MongoDBAgentSessionSummary session in listed.Items)
    {
        await sessions.DeleteAsync(new MongoDBSessionIdentity(session.SessionId, userId, tenantId));
    }

    page = listed.ContinuationToken;
}
while (page is not null);

// Checkpoints: those saved through ForUser, for this store's workflow.
await checkpoints.ForUser(userId, tenantId).DeleteAllCheckpointsAsync();
```

With [large attachments](#large-attachments) these delete the files too. Files of messages, sessions and checkpoints that
expired go with the next `DeleteUnreferencedAttachmentsAsync`.

Repeat the calls for every agent and workflow your application has, and run them when nothing of the user's is running:
a run that is still going can store again. They do not reach logs, telemetry, a `MongoDBRunReport` or the model service.
Shared memories and RAG chunks that mention the user are not the user's and stay.

To show a user what is remembered about them, `memory.ListAsync(scope)` returns each memory's text, a page at a time,
and `DeleteByIdAsync` removes the one they pick. The [support app](samples/CustomerSupport/Core/CustomerData.cs) has a page
for both.

## Errors

Every exception of the package derives from `MongoDBAgentFrameworkException`, which has `IsTransient`: whether the same
call may succeed later. A driver failure is the inner exception.

| Exception | Raised when |
| --- | --- |
| `MongoDBUnavailableException` | MongoDB can't be reached, the connection is lost, or a deadline passes |
| `MongoDBConfigurationException` | An option is missing or invalid, or does not fit what is stored |
| `MongoDBConcurrencyException` | Someone else changed the session or checkpoint first |
| `MongoDBCapabilityException` | The deployment can't do what was asked, such as a transaction on a standalone server |
| `MongoDBIndexException` | An index is missing, different, not ready, failed or not permitted; see `Reason` |
| `MongoDBAgentFrameworkException` | Anything else, such as a stored document that can't be read |

When MongoDB fails during an agent's run:

| Part | The run |
| --- | --- |
| Chat History | Fails. Without the conversation the answer could be wrong, and an answer that was not saved would be missing from the next one |
| Memory | Goes on without memories, or without storing any, and a warning is logged. `PersistenceFailFast` makes a failure to store them fail the run |
| A search before the model call (`CreateTextSearchProvider`) | Goes on without passages, and an error is logged |
| A search as a tool | The model is told that the tool failed. After a few failures in a row the framework fails the run |
| Session Store, Workflow Checkpoint Store | The call that loads or saves fails, because the session or the workflow could not go on from what was not stored |

A missing identity fails the run in Memory too, and so does a collection that was never set up. When only its vector index
is missing, the run goes on without memories, and a warning says so.

A bad argument is an `ArgumentException`. A run that does not say whose conversation it is raises
`InvalidOperationException`. Cancellation stays `OperationCanceledException`.

## Telemetry

Every operation is traced, measured and logged. Nothing is exported unless your application subscribes:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(MongoDBAgentFrameworkTelemetry.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(MongoDBAgentFrameworkTelemetry.MeterName));
```

Tags are `mongodb.agentframework.*`, and `error.type` for a failure's category. They never carry content, identifiers or
index names. Each completed operation is logged at
`Debug`, with its outcome. A failure reaches you once: as the exception, or, where an agent goes on without the result, as
a `Warning`. The exception is a retriever's `TextSearchProvider`, which is Agent Framework's and logs in its own way: see
[RAG in an agent](#rag-in-an-agent).

## What a run recalled and retrieved

To show what an answer came from, open a `MongoDBRunReport` around the run:

```csharp
using MongoDBRunReport report = MongoDBRunReport.Start();
AgentResponse response = await agent.RunAsync(question, session);

foreach (MongoDBMemoryRecall recall in report.MemoryRecalls)
{
    foreach (MongoDBMemorySearchResult memory in recall.Results)
    {
        Console.WriteLine($"remembered {memory.Score:0.00} {memory.Message.Text}");
    }
}

foreach (MongoDBRetrieval retrieval in report.Retrievals)
{
    foreach (MongoDBSearchResult passage in retrieval.Results)
    {
        Console.WriteLine($"read {passage.Score:0.00} {passage.SourceName} from {retrieval.CollectionName}");
    }
}
```

Nothing needs setting up on the providers. A report follows the asynchronous flow of the code that started it, so with
providers that serve every user each request sees only its own searches, including those the model asks for as tool calls.
Start it in the method that runs the agent, or in one that calls that method. An iterator (a method with `yield`, as a
streaming endpoint often is) loses it at the first `yield`, and does not list what the model searched for. Read the run through the report there:

```csharp
using MongoDBRunReport report = MongoDBRunReport.Start();
await foreach (AgentResponseUpdate update in report.Follow(agent.RunStreamingAsync(question, session)))
{
    yield return update.Text;
}
```

A search is listed once it completes, with its query and the results it returned. For the Memory search made before the
model call, the results are the memories the model was given. A failed search is not listed, though
[telemetry](#telemetry) counts it. The report holds what users said and what is stored, so handle it as you handle
those. Tool calls are in the agent's response, not in the report.

## Semantic Memory

`MongoDBMemoryProvider : MessageAIContextProvider` recalls scoped conversation
messages before an invocation and stores what the user said afterward
(set `StorageInputResponseMessageFilter = static messages => messages` to keep replies too). Of a transcript that a caller
sends whole, that is what the user said after the last reply. A user message with an `AuthorName` is not stored, because
another agent's reply in a workflow looks the same: set `StorageInputRequestMessageFilter` if your application names its
users. It is semantic recall, not exact chat-history replay or RAG.
Give it to a `ChatClientAgent` in `ChatClientAgentOptions.AIContextProviders`, or to any other agent with
`agent.AsBuilder().UseAIContextProviders(memory).Build()`.

**With a workflow, put Memory around it**, not on the agents in it:

```csharp
AIAgent agent = workflow.AsAIAgent().AsBuilder().UseAIContextProviders(memory).Build();
```

It then stores what the user said and nothing else, and the workflow is given what it recalls. An agent inside a workflow also
gets instructions that look just like the user's messages, and in a Magentic workflow a model writes them: Memory on that
agent would store them as the user's words.

Reads and writes have deadlines. A search, of memories or by the retriever, stops after `RetrievalTimeout`, five seconds by
default. Everything else has one minute (`RetrievalTimeout`, `PersistenceTimeout`): the whole call, or each step of one that
can be long, such as adding many chunks or deleting many files. Set either option to another value, or to `null` for none.
A write that passes its deadline may still have been committed. Two things go on until they are cancelled:
`DeleteUnreferencedAttachmentsAsync`, and index setup, except for its wait for search indexes, which has a `Timeout`.

```csharp
var memory = new MongoDBMemoryProvider(
    database,
    embeddingGenerator,
    new MongoDBMemoryProviderOptions
    {
        ApplicationId = "my-app",
        MaxResults = 3,
        Retention = TimeSpan.FromDays(365),
    });

await memory.EnsureIndexesAsync(); // Once, at deployment. See Index Management.
```

The vector index needs to know how many dimensions the embeddings have. That comes from the embedding generator; set
`VectorDimensions` when it does not report the number, or when you want another one. MongoDB can also make the embeddings:
see [Without an embedding generator](#without-an-embedding-generator).

A run searches what its user said in any conversation, and stores under the current one. The user comes from the
[session's identity](#whose-conversation-is-it). Recall leaves out the current conversation, because chat history already
replays it (set `IncludeCurrentSession` to keep it). Set `AgentId` to keep an agent's memories to itself; the
agents of an application that leave it unset share theirs.

For other scopes, such as memories shared by a team, set `StateFactory` instead of `ApplicationId`. It returns a storage
scope and, if different, a search scope for each run.

The model gets the recalled memories as one user message that starts with
`ContextPrompt`; each entry has its date and original role. The closest `MaxResults` memories, without repeats of the same words, are recalled however far from
the question they are; set `MinScore` to leave out the rest. What a good value is depends on the embedding model.

A memory can hold text that someone else wrote, such as an email the user pasted, and a model may follow instructions in
it even though `ContextPrompt` says not to. Require approval (`ApprovalRequiredAIFunction`) for every tool that does
something, such as paying, sending or deleting, and keep a shared scope for memories that people you trust write.
The scope's tenant, application, agent, user and session are placed inside
`$vectorSearch.filter`. An identity without a tenant recalls only memories stored without one.

### Direct APIs

- `StoreAsync` batches one embedding call and writes one document per eligible
  message.
- `SearchAsync` supports ANN by default and ENN with `exact: true`.
- `ListAsync` returns each memory's text, role, message id, time and scope, a page at a time.
- `DeleteByIdAsync` deletes one memory. `ClearAsync` deletes what a scope reaches, all of it or what was stored between
  `createdFrom` and `createdBefore`. `DeleteByMessageIdAsync` deletes the memories of messages the user removed; a
  message without an id is not found that way, so give messages a `MessageId` if you need it.
- All of these require a durable authorization scope, and the two that delete many require a session, or a user and an
  application or agent. A user, agent, tenant or application left out of a `MongoDBMemoryScope`
  matches only memories stored without one; set `AnyUser`, `AnyAgent` or `AnyTenant` to reach everyone's.
- Only `EnsureIndexesAsync` creates indexes; `ValidateIndexesAsync` is read-only.

Direct APIs raise the package's [exceptions](#errors).
Framework retrieval fails open only for operational retrieval/embedding
failures. Framework persistence fails open by default and can be made
fail-fast with `PersistenceFailFast`. Cancellation always propagates.
The same person saying the same thing in the same conversation is one memory,
however often it is stored; a repeat only moves its expiry on.

### What gets remembered

Set `MaxMessageLength` to leave out long messages, such as a pasted log: a longer one is not stored, a warning is
logged, and the rest of the turn is stored.

To change a message before it is remembered, return a changed one from the storage filter. It replaces the default, so
keep only what the user said, and keep the message id. A caller that sends the whole transcript needs a filter that also
leaves out its earlier messages:

```csharp
StorageInputRequestMessageFilter = static messages => messages
    .Where(static m => m.GetAgentRequestMessageSourceType() == AgentRequestMessageSourceType.External &&
        m.Role == ChatRole.User)
    .Select(static m => new ChatMessage(m.Role, RemoveCardNumbers(m.Text)) { MessageId = m.MessageId }),
```

Recalled memories and retrieved passages are never stored, and the filter is not given them. If you also remember
replies, which can repeat what the user said, change them in `StorageInputResponseMessageFilter` too.

### Without an embedding generator

MongoDB can embed the text itself, for Memory and for a [retriever](#rag-contracts-typed-filters-vector-search-annenn-fulltext-and-hybridrrf).
Name a model and leave out the generator:

```csharp
var memory = new MongoDBMemoryProvider(database, embeddingGenerator: null, new MongoDBMemoryProviderOptions
{
    ApplicationId = "my-app",
    AutoEmbedModel = "voyage-4",
});
await memory.EnsureIndexesAsync();   // creates an index that embeds the text
```

- **MongoDB sends every memory or chunk, and every search, to Voyage AI's models, and bills for it.** Nothing is sent unless
  you set `AutoEmbedModel`. Creating the index embeds everything that is in the collection.
- MongoDB's [Automated Embedding](https://www.mongodb.com/docs/vector-search/crud-embeddings/automated-embedding/) page says
  where it is available, which models there are and what they cost. A dedicated Atlas cluster needs storage auto-scaling
  turned on. A deployment that refuses the model fails setup with a
  `MongoDBCapabilityException`. Atlas Local 8 accepts the index and never builds it, so setup times out there.
- Setup waits until everything is embedded, and up to a minute more until the server says so. Give a large collection a
  longer `MongoDBIndexSetupOptions.Timeout`.
- To change a collection over from your own vectors, set another `VectorIndexName`. What is stored afterwards has no vector,
  so the old index does not find it.
- It works with every search mode but `FullText`, which embeds nothing.

### Running samples with `.env`

Each runnable project under `samples` includes a source-controlled
`.env.example`. Copy the relevant template to `.env`, populate any placeholders,
then use the shared runner:

```powershell
Copy-Item samples\MemoryQuickstart\.env.example samples\MemoryQuickstart\.env
.\samples\run-sample.ps1 -Sample MemoryQuickstart -ValidateOnly
.\samples\run-sample.ps1 -Sample MemoryQuickstart
```

The runner parses `NAME=VALUE` entries without evaluating their contents and
sets them only for the child process. Existing process environment variables
take precedence. Real `.env` files are ignored by Git; only `.env.example`
templates are committed.

Run the sample after setting `MONGODB_URI`, `MONGODB_DATABASE`, and optionally
`MONGODB_MEMORY_COLLECTION`:

```powershell
dotnet run --project samples\MemoryQuickstart\MemoryQuickstart.csproj
```

The sample uses a deterministic three-dimensional demonstration embedding
generator; replace it for production. It explicitly creates a Vector Search
index after the first write has created the collection, bounded-polls for
Atlas indexing lag, and prints the closest stored message. A timeout fails the
sample rather than reporting an empty recall as success. It leaves the
configured collection intact; remove that collection when finished only if it
is dedicated to the sample. The MongoDB principal therefore needs collection
read/write and Search index-management privileges. See the
[.NET Memory developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/memory/dotnet-memory.md) and
[implementation specifications](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/spec/README.md).

See [Status](#status) above for packaging readiness and publishing blockers.

## Exact Chat History

`MongoDBChatHistoryProvider : ChatHistoryProvider` stores lossless, ordered
`ChatMessage` payloads. Each conversation is kept apart by application, agent,
tenant, user and session. It uses Agent Framework's public JSON serialization and
delegates lifecycle filtering, merging, and source attribution to the framework base provider.

```csharp
var history = new MongoDBChatHistoryProvider(
    database,
    new MongoDBChatHistoryProviderOptions
    {
        ApplicationId = "my-app",
        AgentId = "assistant",
        MaxMessages = 100,
    });

await history.EnsureIndexesAsync();

// An agent run takes the conversation from its session. The methods called directly take it as an argument.
var conversation = new MongoDBSessionIdentity("conversation-42", userId: "user-123");
await history.SaveMessagesAsync(
    conversation,
    [new ChatMessage(ChatRole.User, "Hello") { MessageId = "message-1" }]);
IReadOnlyList<ChatMessage> messages =
    await history.GetMessagesAsync(conversation);
```

Give it to an agent as its `ChatHistoryProvider`. Each run then loads the conversation before the model call and saves the
new messages after it:

```csharp
var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions { ChatHistoryProvider = history });
AgentSession session = await agent.CreateSessionAsync();
session.SetMongoDBIdentity(conversation);

await agent.RunAsync("What did I say first?", session);
```

By default the provider stores only messages whose source type is `External`: messages injected by context
providers (RAG chunks, recalled memories), messages replayed from history and messages with a custom source type are
left out. Set `StorageInputRequestMessageFilter` to change that. Agent Framework's own `InMemoryChatHistoryProvider`
stores injected context, so with it set its own `StorageInputRequestMessageFilter` to keep only `External` messages.

Saving history runs in one transaction, so a batch is atomic, and clearing uses one for the counter and the last messages
(a very large session is deleted in batches first, so a clear that fails part way is finished by running it again). The deployment
must support multi-document transactions: a replica set or sharded cluster (a single-node replica set, including Atlas Local,
works). A plain standalone `mongod` fails with `MongoDBCapabilityException`. The transactions use majority write concern, so on a
replica set that cannot reach a majority they wait until `PersistenceTimeout`, one minute by default. Clearing a very large
session can take longer; running the clear again finishes it.

`ClearMessagesAsync` clears one session, and `ClearUserMessagesAsync(userId, tenantId)` every session of one user.

### Large attachments

A message is one document, which MongoDB limits to 16 MiB. A run whose request holds a message with more than that in
files fails before the model is called. To store large files, keep them in GridFS:

```csharp
var history = new MongoDBChatHistoryProvider(
    database,
    new MongoDBChatHistoryProviderOptions
    {
        ApplicationId = "my-app",
        AgentId = "assistant",
        Attachments = new MongoDBGridFSAttachments(database),
    });
```

With [dependency injection](#dependency-injection), add `.StoreAttachmentsInGridFS()`.

- Files over `MaxInlineAttachmentBytes` (1 MiB) move to GridFS, those in tool results too. A loaded message is the message
  that was saved, so the application and the model see no difference. Smaller files stay in their messages.
- GridFS has two collections of its own, `agent_attachments.files` and `.chunks`, in the database you give it, which need
  not be History's. `EnsureIndexesAsync` covers them; run it again after turning this on.
- Clearing a session or a user deletes its files, if the provider that clears has the same `Attachments`. Expired messages (`Retention`), and a process that stops during a save,
  leave files behind: run `DeleteUnreferencedAttachmentsAsync()` from time to time, or add
  `.DeleteUnreferencedAttachmentsOnStartup()`. It deletes files that no message names and that are over a day old.
- A copy of a collection (a restored backup, say) takes the original's files for its own: do not clean up from the copy
  against a store the original still uses.
- A file that is no longer in the store is replaced in the loaded message by a text that says so.
- One file can have at most about 125,000,000 bytes, because Agent Framework writes it as one string of JSON. A run with a
  larger one fails before the model is called. Keep such a file yourself and send a link.
- To use a blob service instead, derive from `MongoDBAttachmentStore`: save, open, delete and list by key.
- Files count towards `RetrievalTimeout` and `PersistenceTimeout`, and loading a history downloads every file in it.

**Sessions and checkpoints** have the same two options, and `StoreAttachmentsInGridFS()` turns them on too. They need it when
the files are in them: a session holds the whole conversation when the agent has no `MongoDBChatHistoryProvider`, and a
workflow's checkpoint holds the messages on their way, once for each agent they go to. A workflow of three agents that is
sent one 2 MB photo writes checkpoints of almost 11 MiB. What differs:

- A file is a base64 data URI in the JSON, which is how Agent Framework writes the files of messages. A `byte[]` of your own
  state is not recognized and stays.
- A file that is several times in one session or checkpoint is stored once. Every save stores its files again, though, as it
  stores everything else again: ten checkpoints of a workflow with a 20 MB video hold ten copies. Set
  [`Retention`](#workflow-checkpoint-store), or delete checkpoints once a workflow is done.
- Saving a session deletes the files of the one it replaces. `DeleteAsync`, `DeleteCheckpointsAsync` and
  `DeleteAllCheckpointsAsync` delete files as well, and each store has its own `DeleteUnreferencedAttachmentsAsync`.
- A checkpoint that has lost a file cannot be loaded, because the workflow would go on from a state it was never in. A
  session gets a text in the file's place, as a message does.
- An earlier build cannot read a session or checkpoint with files kept apart. Update every instance before turning it on.

`EnsureIndexesAsync` is the only mutating provisioning operation. Runtime history
does not use MongoDB Search or the Memory collection. Unknown stored versions
fail with migration guidance.

Each message is stored as a document that you can read in `mongosh` or Compass and query, for example
`{ "message.contents.text": /refund/ }`. It reads back exactly. Whole numbers are stored as integers, and fractions and
very large whole numbers as `Decimal128`. A message that a document could not give back exactly (an unusually written
number, a repeated name, very deep nesting) is stored as its JSON text in the same field instead. Such messages are rare,
but a query on the content does not find them. Session snapshots and checkpoints are stored the same way. Anyone who can
read the collection can read the conversations in it.

The History schema version is 6, and 7 for a message whose files are kept apart. Documents from earlier versions are rejected when they are read (a session whose latest
window holds one fails to load): clear the session with `ClearMessagesAsync`.
Version 1 documents have no scope discriminator, so a scoped provider never matches
them. Stop every older writer before upgrading: a build that reads an earlier version cannot
read what this one writes, and rolling back means clearing the sessions this build wrote.

**Tool approvals.** History is saved before the session. When a turn asks for approval of a tool and its session is then
not saved (another request saved first, the process stopped, the write failed), the framework can no longer take an answer.
History then leaves the request out of what it sends to the model, so the conversation goes on, and an answer that arrives
for it is ignored and not stored. `GetMessagesAsync` still returns the request, so an app that shows what waits for an
answer should check that the session remembers it, as the [support app](samples/CustomerSupport/Core/SupportAgent.cs) does.
Nothing is left out when `DisableApprovalResponseBinding` is on.

**Server-side (service-managed) history.** A `ChatHistoryProvider` keeps history
*client-side*, in MongoDB. Some chat clients keep history on the *service* instead
and return a `ConversationId` -- the OpenAI/Azure OpenAI **Responses** client (with
stored output enabled), OpenAI Conversations, and Microsoft Foundry agents. MAF's
`ChatClientAgent` refuses to combine the two stores for one conversation and throws
`InvalidOperationException` ("Only ConversationId or ChatHistoryProvider may be
used, but not both") when a service-managed client returns a conversation id while a
`ChatHistoryProvider` is configured. This is expected framework behavior, not a
defect in this package. Choose one history owner:

- To keep MongoDB as the history store, disable the client's stored output so it
  stops returning a conversation id (for the Responses client, use the
  stored-output-disabled chat client), and keep `MongoDBChatHistoryProvider`.
- To let the service own the history, remove the `ChatHistoryProvider` (the
  `ConversationId` then points at server-side state you do not control).
- To share one agent definition across both client-managed and service-managed
  frontends (for example AG-UI, which delegates history to the server), set
  `ChatClientAgentOptions.ThrowOnChatHistoryProviderConflict = false` (with
  `WarnOnChatHistoryProviderConflict`/`ClearOnChatHistoryProviderConflict`) so the
  conflict resolves by disengaging the provider for that invocation instead of
  throwing.

Run the sample after setting `MONGODB_URI` and `MONGODB_DATABASE`. The deployment must support transactions (a replica set or
sharded cluster, such as Atlas Local); a plain standalone `mongod` fails with `MongoDBCapabilityException`:

```powershell
dotnet run --project samples\HistoryQuickstart\HistoryQuickstart.csproj
```

Optional variables are `MONGODB_HISTORY_COLLECTION`,
`MONGODB_HISTORY_APPLICATION_ID`, `MONGODB_HISTORY_AGENT_ID`, and
`MONGODB_HISTORY_SESSION_ID`. Set `MONGODB_HISTORY_CLEAR=true` only when the
sample's authorized session should be removed. If the session was written by an older
build, use a new `MONGODB_HISTORY_SESSION_ID`: the sample reads before it clears. See the
[.NET Chat History developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/history/dotnet-history.md).

## Session Store

`MongoDBAgentSessionStore` keeps the state of agent sessions, so a conversation can continue in another process. It is an
Agent Framework `AgentSessionStore`, so the framework's web hosts can use it. That contract is experimental (`MAAI001`). The
store also has methods of its own, for versions, an expiration for one session, and listing.

```csharp
var store = new MongoDBAgentSessionStore(
    database,
    new MongoDBAgentSessionStoreOptions
    {
        ApplicationId = "my-app",
        AgentId = "assistant",
        Retention = TimeSpan.FromDays(30),
    });

await store.EnsureIndexesAsync();

var identity = new MongoDBSessionIdentity("conversation-42", userId: "user-123");
MongoDBAgentSessionRecord created = await store.CreateAsync(identity, session, agent);

// The loaded session has this identity, so it is ready to run.
MongoDBAgentSessionRecord? loaded = await store.GetAsync(identity, agent);

// Optimistic compare-and-swap: throws MongoDBConcurrencyException on a real
// conflict; a retried, already-applied write converges instead of throwing
// (identical content, and either an identical explicit expiry or -- when
// expiresAt is omitted and Retention is configured -- a still-future
// persisted expiry that is not extended).
MongoDBAgentSessionRecord updated = await store.SetAsync(
    identity, session, agent, expectedVersion: loaded!.Version);

// This user's sessions, the most recently saved first.
MongoDBAgentSessionPage recent = await store.ListAsync("user-123", limit: 20);

await store.DeleteAsync(identity, expectedVersion: updated.Version);
```

### In a web host

With `Microsoft.Agents.AI.Hosting` and one of its protocols (AG-UI, A2A or OpenAI Responses):

```csharp
builder.Services.AddHttpContextAccessor();
builder.Services.UseClaimsBasedAgentIsolation();   // the signed-in user's id becomes the isolation key

builder.AddAIAgent("assistant", (services, name) => CreateAgent(name))
    .WithSessionStore(store);
```

- **Agent:** the name the agent is hosted by must be the store's `AgentId`, and every agent needs its own store. The store
  refuses a session of another agent.
- **User:** the isolation key becomes the session's user, so Chat History and Memory know it without more code. A key
  without one is refused, because everyone who knows a session's id would share it. An application with one user sets
  `AllowSessionsWithoutUser`. Agent Framework 1.29 can ignore the isolation settings of a store resolved from dependency
  injection ([agent-framework#10681](https://github.com/microsoft/agent-framework/issues/10681)); this refusal is what you
  see then.
- **Tenant:** set `MapSessionKey` on the options to read a key differently, for example a tenant and a user from one
  isolation key. By default a partition that the store does not know is an error.
- **Two requests at once:** when two requests continue the same session, a save that would store exactly what the other
  one stored succeeds and writes nothing. With History and Memory in MongoDB the session holds only the identity, so such
  requests both succeed. When the sessions differ, as with history kept in the session, the first save wins and the second
  fails with `MongoDBConcurrencyException`. The hosts save after the answer, so the user who lost has already seen it; the
  AG-UI host then drops the connection. A change that both made in the same way, such as a counter that each increased by
  one, is stored once. So a successful save does not mean that nobody else continued the session: look at the History for
  that.
- **OpenAI Responses:** the host stores a session for each response, so set `Retention`. Responses that continue
  each other share one Chat History, and so do two that continue the same earlier one: each sees the other's messages.
- **Foundry hosting** is not supported. It adds a partition of its own, and creates new sessions itself, without an identity.

To call the same methods yourself, make the key a host would make:

```csharp
AgentSessionStoreKey key = new AgentSessionStoreKey("conversation-42").WithPartition("isolation", userId);
AgentSession session = await store.GetOrCreateSessionAsync(agent, key);
await agent.RunAsync(message, session);
await store.SaveSessionAsync(agent, key, session);
```

### What is stored

Every stored document is a single versioned snapshot (not a message log): a
canonical application/agent/session scope, optional tenant/user scope, an
incrementing `version` for compare-and-swap, optional `expires_at` backed by
an explicit TTL index, and the complete framework-serialized session --
stored as a readable document, or as JSON text when a document could not
give the same JSON back (see Chat History above) -- so unknown or future
`AgentSessionStateBag` entries (including numeric literals beyond double
precision) round-trip exactly. `CreateAsync` and `SetAsync` never
silently last-write-wins: a genuine conflict always throws
`MongoDBConcurrencyException`, while a retried call whose payload is already
durably stored converges instead of erroring. The expiry half of that
comparison depends on how it was derived: an explicit caller `expiresAt` must
match the stored value exactly, and a *different* explicit intended expiry is
a genuine conflict, not silently converged; a default-derived expiry (no
`expiresAt` supplied, `Retention` configured) is instead recomputed
from "now" on every call, so a retry converges whenever the persisted
`expires_at` is still non-null and in the future, and the retry never extends
it -- only a genuine content change gets a freshly computed default expiry.
`session_id` is opaque and never trimmed -- only null/empty/whitespace-only
values are rejected, so leading/trailing-space session IDs remain distinct and
independently reachable. `EnsureIndexesAsync` is the only mutating
provisioning operation; `ValidateIndexesAsync` is read-only. `ListAsync` lists one user's sessions, the most recently
saved first, and excludes those whose `expires_at` has already passed. Without a user it lists the sessions stored
without one, never everyone's.

A session that another version of this package stored in a different format (its
`schema_version`) is not read: the exception names both versions. `ListAsync` lists it, `DeleteAsync` deletes
it, and `SetAsync` without an expected version replaces it. There is no migration; see
[what to do](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-session-store-migration.md).

Run the sample after setting `MONGODB_URI` and `MONGODB_DATABASE`:

```powershell
dotnet run --project samples\SessionPersistenceQuickstart\SessionPersistenceQuickstart.csproj
```

Optional variables are `MONGODB_SESSION_COLLECTION`,
`MONGODB_SESSION_APPLICATION_ID`, `MONGODB_SESSION_AGENT_ID`, and
`MONGODB_SESSION_ID`. Set `MONGODB_SESSION_CLEAR=true` only when the sample's
authorized session should be removed. The MongoDB principal needs collection
read/write privileges, plus index-management privileges to run
`EnsureIndexesAsync`. See the
[.NET Session Store developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-session-store.md),
the
[.NET Session Store contract verification](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-contract-research.md),
and the
[.NET Session Store migration guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-session-store-migration.md).


## Workflow Checkpoint Store

A workflow hosted as an agent keeps its checkpoints inside the agent's session unless you give it a store, and that
session grows with every turn: a nested handoff can pass MongoDB's 16 MiB document limit within ten. Pass
`executionEnvironment: InProcessExecution.OffThread.WithCheckpointing(CheckpointManager.CreateJson(store))`
to `AsAIAgent`.

Checkpoints add up, so delete those of finished sessions, or set `Retention`. A conversation goes on from the latest
checkpoint of its session. Once that has expired, every further message fails with a `KeyNotFoundException`, and only a new
session helps. `Retention` counts from when a checkpoint was saved, so make it longer than the `Retention` of the Session
Store, which then ends the conversation first. If sessions are kept for good, make it longer than a user may stay away.

`Microsoft.Agents.AI.Workflows` (tested at MAF 1.29; see
[contract verification](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-checkpoint-contract-research.md))
publishes a real public checkpoint-storage extension point,
`Microsoft.Agents.AI.Workflows.Checkpointing.JsonCheckpointStore`, and
`MongoDBCheckpointStore` derives from it directly and implements all three
required abstract hooks. The package depends on Agent Framework 1.29.0 or
later; there is no upper bound and no runtime version check.

```csharp
var store = new MongoDBCheckpointStore(
    database,
    new MongoDBCheckpointStoreOptions
    {
        WorkflowId = "my-workflow",
        Retention = TimeSpan.FromDays(60), // Longer than the sessions'.
    });

await store.EnsureIndexesAsync();

// CheckpointManager.CreateJson accepts MongoDBCheckpointStore as a real
// ICheckpointStore<JsonElement> -- a drop-in JsonCheckpointStore.
CheckpointManager manager = CheckpointManager.CreateJson(store);

CheckpointInfo root = await store.CreateCheckpointAsync("run-7", payload);
CheckpointInfo next = await store.CreateCheckpointAsync("run-7", nextPayload, root);

// The one thing the framework's contract can't do: remove a session's checkpoints.
long deleted = await store.DeleteCheckpointsAsync("run-7");

// Or, on one user's view, the checkpoints of all their sessions.
await store.ForUser("user-123").DeleteAllCheckpointsAsync();
```

Checkpoints are **immutable historical records** stored in a collection and
document `_kind` kept entirely separate from Session Store's session
documents. A canonical tenant (optional)/workflow (required) authorization
scope is applied to every query before any sort, limit, or delete. When applications share a database, set
`ApplicationId` too: without it, two that use the same `WorkflowId` reach each other's checkpoints. To keep users
apart too, make each run's manager from that user's view, `CheckpointManager.CreateJson(store.ForUser(userId))`: a view
reaches only its own user's checkpoints, and the store itself reaches none of them. Each
checkpoint carries a monotonically, atomically allocated `sequence` number
that establishes commit order independent of wall-clock timestamps, so the last
element of `RetrieveIndexAsync` is the latest checkpoint. Sequence allocation
and the checkpoint write commit together inside one MongoDB transaction, so
concurrent writers for the same session never observe the same sequence. This
requires a deployment that supports multi-document transactions (a replica set,
sharded cluster, or `mongos`); against a standalone `mongod`,
`CreateCheckpointAsync` fails with `MongoDBCapabilityException`. The
framework's checkpoint JSON is stored as a readable document, or as JSON text
when a document could not give the same JSON back (see Chat History above).
Checkpoints are never changed once written, and branched lineage (several
children of one parent) is supported.

The framework's methods take no `CancellationToken`, so `PersistenceTimeout` and
`RetrievalTimeout` are what bounds them; a hung write fails with a
`MongoDBUnavailableException`. `RetrieveCheckpointAsync` throws
`KeyNotFoundException` when there is no such checkpoint.

A checkpoint that another version of this package stored in a different format (its
`schema_version`) is not read: the exception names both versions. `DeleteCheckpointsAsync`
deletes it. There is no migration; see
[what to do](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-checkpoint-store-migration.md).

Run the sample after setting `MONGODB_URI` and `MONGODB_DATABASE`:

```powershell
dotnet run --project samples\WorkflowCheckpointResumeQuickstart\WorkflowCheckpointResumeQuickstart.csproj
```

Optional variables are `MONGODB_CHECKPOINT_COLLECTION`,
`MONGODB_CHECKPOINT_WORKFLOW_ID`, `MONGODB_CHECKPOINT_TENANT_ID`, and
`MONGODB_CHECKPOINT_SESSION_ID`. Set `MONGODB_CHECKPOINT_CLEAR=true` only when
the sample's checkpoints should be removed. The MongoDB principal needs
collection read/write privileges (including `update`/`findAndModify` for the
sequence-counter document), plus index-management privileges to run
`EnsureIndexesAsync`, and the target deployment must support multi-document
transactions (a replica set, sharded cluster, or `mongos`). See the
[.NET Workflow Checkpoint Store developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-checkpoint-store.md),
the
[.NET Workflow Checkpoint Store contract verification](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-checkpoint-contract-research.md),
and the
[.NET Workflow Checkpoint Store migration guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/persistence/dotnet-checkpoint-store-migration.md).



### A hosted workflow with many users

A host has one agent for every caller, but a hosted workflow binds its checkpoint manager to each session when it
creates or restores it. Wrap the agent so that each of those uses the current user's view:

```csharp
sealed class PerUserWorkflowAgent(Workflow workflow, MongoDBCheckpointStore store, Func<string> currentUser)
    : DelegatingAIAgent(Host(workflow, store))
{
    private static AIAgent Host(Workflow workflow, MongoDBCheckpointStore store) =>
        workflow.AsAIAgent("support", "support",
            executionEnvironment: InProcessExecution.OffThread.WithCheckpointing(CheckpointManager.CreateJson(store)));

    private AIAgent ForCurrentUser() => Host(workflow, store.ForUser(currentUser()));

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) =>
        ForCurrentUser().CreateSessionAsync(cancellationToken);

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement state, JsonSerializerOptions? options = null, CancellationToken cancellationToken = default) =>
        ForCurrentUser().DeserializeSessionAsync(state, options, cancellationToken);

    // Without a session the hosted agent would make one with the store that belongs to no user.
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages, AgentSession? session = null, AgentRunOptions? options = null,
        CancellationToken cancellationToken = default) =>
        await base.RunCoreAsync(
            messages, session ?? await CreateSessionAsync(cancellationToken), options, cancellationToken);

    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages, AgentSession? session = null, AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        session ??= await CreateSessionAsync(cancellationToken);
        await foreach (var update in base.RunCoreStreamingAsync(messages, session, options, cancellationToken))
        {
            yield return update;
        }
    }
}
```

`currentUser` must come from the host's authentication, such as `IHttpContextAccessor`, never from the request body or
the stored session. A session restored for another user fails to resume with a `KeyNotFoundException`. A hosted workflow
reports other failures, such as a checkpoint collection without its indexes, as an error in the response and does not
throw.

## RAG contracts, typed filters, Vector Search (ANN/ENN), FullText, and HybridRrf

### Quickstart

A retriever searches one collection. Give it a database, an embedding generator and the collection's name, and it can set
up the index, store your text and answer an agent:

```csharp
var rag = new MongoDBRetriever(database, embeddingGenerator, new MongoDBRetrieverOptions { CollectionName = "help_articles" });
await rag.EnsureIndexesAsync();   // once

await rag.AddChunksAsync(
[
    new MongoDBChunk
    {
        Id = "returns#1",
        SourceId = "returns",
        SourceName = "Returns policy",
        SourceUrl = "https://example.com/returns",
        Text = "You can return anything within 30 days.",
    },
]);

var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
{
    AIContextProviders = [rag.CreateTextSearchProvider()],
});
Console.WriteLine(await agent.RunAsync("How long do I have to return something?"));
```

The search index follows a write after a moment, so what was just added is not found at once.

**A collection is shared by everyone who searches it unless you filter it.** A retriever has no users or tenants of its
own: without one of the filters below, every run can read every chunk.

### Who can find what

| Option | What it limits a search to |
| --- | --- |
| `TenantFieldName` | The tenant of the session's identity. A search without one fails. |
| `MandatoryFilter` | What is always true of this retriever, such as published articles. |
| `FilterFactory` | What depends on the session: it is given the session of each search. |
| `filter` of `SearchAsync` | What one search asks for. |

All that apply have to hold, so none can widen what another leaves.

```csharp
var rag = new MongoDBRetriever(database, embeddingGenerator, new MongoDBRetrieverOptions
{
    CollectionName = "help_articles",
    TenantFieldName = "tenant_id",
    FilterFieldNames = ["product"],   // the fields of the two filters below: index setup declares them
    FilterFactory = session => session?.StateBag.TryGetValue("product", out string? product) == true
        ? MongoDBSearchFilter.Equal("product", product!)
        : null,
});

// In an agent run the session is the run's. Outside one, pass it.
session.SetMongoDBIdentity(new MongoDBSessionIdentity(conversationId, userId, tenantId));
IReadOnlyList<MongoDBSearchResult> found = await rag.SearchAsync(
    "How do I return it?", session, MongoDBSearchFilter.Equal("product", "helmet"));
```

- The tenant follows the rule of [Whose conversation is it?](#whose-conversation-is-it): a restored session's identity is
  not used unless `TrustStoredIdentity` is set.
- A filter of the factory or of one search can use only declared fields. Any other is a `MongoDBConfigurationException`.
- Never let the model write a filter. Let it choose values that your code checks.
- A search before a model call that fails, for want of a tenant too, leaves the model without passages and is only logged
  (see [RAG in an agent](#rag-in-an-agent)).
- An agent inside a hosted workflow has its own sessions: set the identity on those.

### Adding and deleting chunks

`AddChunksAsync` embeds and stores chunks. Splitting documents into chunks is your part.

- Only `Text` is embedded. A section headed "What is not covered" may not say what it is about, so start its text with the
  titles: `$"{document}: {heading}\n{text}"`. The [support app](samples/CustomerSupport/Core/HelpCentre.cs) does.
- A chunk with an `Id` that exists replaces it. `Metadata` adds fields, such as the ones you filter on.
- Every chunk has a `SourceId`, and `DeleteSourceAsync(sourceId)` deletes that source's chunks.
- For a document that changed, `ReplaceSourceAsync(sourceId, chunks)` stores its new chunks and deletes the others. It
  embeds first and writes in one transaction, so a failure leaves the document as it was. It needs a replica set or a
  sharded cluster, and the writes have to fit in the server's time limit for a transaction, a minute by default.
- With `TenantFieldName`, pass the `tenantId` to each.
- All stay within the tenant and `MandatoryFilter`. A chunk that the filter would not find is refused, and one outside
  them is neither replaced nor deleted. `FilterFactory` does not apply, since there is no session.
- An id names one chunk in the collection, whichever tenant has it: two tenants with a document of the same name need
  different ids. With an `IdFieldName` other than `_id`, give it a unique index.
- A retriever in `FullText` mode has no embedding generator and writes no vector. Where vector or hybrid search reads the
  same collection, add chunks with that retriever.

### Minimum score

`MinScore` leaves out results that score less. It has no default, because a score depends on the search mode, the
embedding model and your data: look at the scores of questions that should and should not find something before you set it.
Do not expect much of it. In a check with one small embedding model (nomic-embed-text v1.5) over twenty short help
articles, cosine scores all fell between 0.69 and 0.92. Messages that had nothing to do with the shop scored at most 0.75,
and the right article of a real question at least 0.80, so a minimum between the two dropped the former. A related question
that no article answered scored as high as a real one: a minimum does not tell you whether the answer is there. Other
models and other texts give other numbers.

### Search modes and filters

`MongoDBSearchMode` (`VectorAnn`, `VectorEnn`, `FullText`, `HybridRrf`), the bounded typed `MongoDBSearchFilter` AST,
the immutable `MongoDBSearchResult`, and `MongoDBRetrieverOptions` are available under
`dotnet/src/MongoDB.AgentFramework/RAG/`. `MongoDBSearchFilter` is created only through static factories
(`Equal`, `NotEqual`, `In`, `NotIn`, `Range`, `And`, `Or`) with bounded nesting depth and value counts, and is
completely translatable into a `$vectorSearch` match filter or a `$search` compound filter through the internal
`RAGFilterTranslator`. A value is a string, a Boolean, a whole or floating-point number, a date, an `ObjectId` or a
`Guid` (stored in the standard UUID representation). A `decimal` is refused, and so is an `In` list that mixes kinds.

`MongoDBRetriever` executes live `VectorAnn`/`VectorEnn`/`FullText`/`HybridRrf` retrieval through `SearchAsync`,
and `CreateTextSearchProvider` gives it to an agent (see [RAG in an agent](#rag-in-an-agent)). `HybridRrf` uses MongoDB's native `$rankFusion` stage to combine a
Vector Search ANN input and a Search text input (weighted reciprocal-rank fusion) and requires **both** an
embedding generator and Search index/field configuration; `ValidateIndexesAsync` checks MongoDB 8.0+, that the server
accepts `$rankFusion`, and both indexes, and `SearchAsync` checks the version and the indexes before a hybrid search.
A MongoDB 8.0 server can have `$rankFusion` switched off (Atlas Local 8.0.40 does): Hybrid search then fails with
`MongoDBCapabilityException`.
`FullText` never invokes the embedding generator, so it can be `null` there, and with `AutoEmbedModel` MongoDB
[makes the embeddings](#without-an-embedding-generator). `CollectionName` is required. The number of
dimensions comes from the embedding generator; set `VectorDimensions` when it does not report one.

```csharp
MongoDBSearchFilter filter = MongoDBSearchFilter.And(
    MongoDBSearchFilter.Equal("tenant_id", "tenant-a"),
    MongoDBSearchFilter.In("category", ["news", "docs"]));

var vectorOptions = new MongoDBRetrieverOptions
{
    CollectionName = "knowledge_chunks",
    SearchMode = MongoDBSearchMode.VectorAnn,   // the default
    VectorIndexName = "knowledge_vector_index",
    VectorFieldName = "embedding",
    MaxResults = 5,
    MandatoryFilter = filter,
};

var rag = new MongoDBRetriever(database, embeddingGenerator, vectorOptions);

IReadOnlyList<MongoDBSearchResult> results = await rag.SearchAsync("What color do widgets ship in?");

// FullText: no embedding generator required.
var fullTextOptions = new MongoDBRetrieverOptions
{
    CollectionName = "knowledge_chunks",
    SearchMode = MongoDBSearchMode.FullText,
    SearchIndexName = "knowledge_search_index",
    SearchTextFieldNames = ["text"],
    MaxResults = 5,
    MandatoryFilter = filter,
};

var fullTextRag = new MongoDBRetriever(database, embeddingGenerator: null, fullTextOptions);
IReadOnlyList<MongoDBSearchResult> fullTextResults = await fullTextRag.SearchAsync("What color do widgets ship in?");

// HybridRrf: native $rankFusion over both a Vector Search input and a Search input; requires both an embedding
// generator and Search index/field configuration.
var hybridOptions = new MongoDBRetrieverOptions
{
    CollectionName = "knowledge_chunks",
    SearchMode = MongoDBSearchMode.HybridRrf,
    VectorIndexName = "knowledge_vector_index",
    SearchIndexName = "knowledge_search_index",
    SearchTextFieldNames = ["text"],
    MaxResults = 5,
    MandatoryFilter = filter,
};

var hybridRag = new MongoDBRetriever(database, embeddingGenerator, hybridOptions);
IReadOnlyList<MongoDBSearchResult> hybridResults = await hybridRag.SearchAsync("What color do widgets ship in?");

// Native reranking ($rerank): one option reorders VectorAnn, FullText, or HybridRrf results with a Voyage AI
// reranking model running inside Atlas, so the most relevant chunks come first. Requires MongoDB Atlas on
// MongoDB 9.0+ with Native Reranking enabled in Project Settings (unavailable on self-managed/Atlas Local;
// rerank-3 models additionally require a dedicated M10+ cluster). The rerank score becomes Score and is also
// exposed as RerankScore; ScoreDetails carries { retrievalScore, rerankScore, rerankModel }.
var rerankOptions = new MongoDBRetrieverOptions
{
    CollectionName = "knowledge_chunks",
    SearchMode = MongoDBSearchMode.HybridRrf,
    VectorIndexName = "knowledge_vector_index",
    SearchIndexName = "knowledge_search_index",
    SearchTextFieldNames = ["text"],
    MaxResults = 5,
    EnableReranking = true,
    RerankModel = "rerank-2.5",       // default
    RerankCandidateCount = 100,       // reranked before narrowing to MaxResults; default 10 per result, at least 50
    MandatoryFilter = filter,
};

var rerankRag = new MongoDBRetriever(database, embeddingGenerator, rerankOptions);
await rerankRag.ValidateIndexesAsync();  // the indexes, and a server new enough for $rerank
IReadOnlyList<MongoDBSearchResult> rerankedResults = await rerankRag.SearchAsync("What color do widgets ship in?");
```

See `samples/RAGReranking` for a runnable side-by-side comparison of answer quality with and without reranking on
the same knowledge base.

### RAG in an agent

`CreateTextSearchProvider` creates Agent Framework's own `TextSearchProvider` over a `MongoDBRetriever`. By default it
searches before each model call. To let the model search when it needs to, give it the search as a tool:

```csharp
var agent = new ChatClientAgent(chatClient, new ChatClientAgentOptions
{
    AIContextProviders =
    [
        rag.CreateTextSearchProvider(
            options =>
            {
                options.SearchTime = TextSearchProviderOptions.TextSearchBehavior.OnDemandFunctionCalling;
                options.FunctionToolName = "search_help";
                options.FunctionToolDescription = "Searches the help centre.";
            },
            loggerFactory),
    ],
});
```

- The model sees each passage as a line of JSON with its source name, URL and text, so it can cite the source, and a passage
  cannot pose as another one. Set `ContextFormatter` for another format; each result's `RawRepresentation` is the
  `MongoDBSearchResult`.
- Only `http` and `https` source URLs are shown to the model.
- A search before a model call also uses the last three things the user said, so a follow-up question finds something. They are
  kept in the session. `RecentMessageMemoryLimit` changes that. Of a very long text, such as a pasted log, only the last 4,000
  characters are searched for.
- When a search before a model call fails, for any reason, the framework logs it as an error and the agent answers without
  passages. It logs to `loggerFactory`, or without one to the factory that the retriever was created with, and also writes the
  number of results of every search there, at `Information`. Set the log level of `Microsoft.Agents.AI` to change that. To find a wrong option or index, call `ValidateIndexesAsync` when the application starts. The log gets the whole
  exception, which can name the server. A failed tool call is reported to the model instead; after a few in a row the run
  fails.
- An agent with two of these needs a different `StateKey` for each, and with tools a different `FunctionToolName`.

See `samples/CustomerSupport` for an agent that uses the tool.

A search never creates an index. Create the indexes the search mode needs once, with `EnsureIndexesAsync` (see
[Index Management](#index-management)) or yourself.

Run the sample after setting `MONGODB_URI`, `MONGODB_DATABASE`, and a pre-provisioned Vector Search index
(`MONGODB_RAG_VECTOR_INDEX`, optionally `MONGODB_RAG_COLLECTION`). Additionally set `MONGODB_RAG_SEARCH_INDEX` to a
pre-provisioned Search index to also see the FullText and HybridRrf demonstrations (both skipped otherwise;
HybridRrf additionally requires a MongoDB 8.0+ deployment that accepts `$rankFusion`):

```powershell
dotnet run --project samples\RAGQuickstart\RAGQuickstart.csproj
```

See the [.NET RAG contracts developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/rag/dotnet-rag.md), the
[.NET Vector RAG developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/rag/dotnet-rag-vector-search.md), the
[.NET FullText RAG developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/rag/dotnet-rag-full-text-search.md), and the
[.NET HybridRrf RAG developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/rag/dotnet-rag-hybrid-rrf.md) for the full public
surface, pipeline shape, and deferred work.

## Index Management

Nothing creates an index on its own. Every provider and store implements `IMongoDBIndexSetup`: what its indexes have to be
follows from its options.

```csharp
// Deployment, as an identity that may create indexes: creates what is missing and waits for the search indexes.
await MongoDBIndexSetup.EnsureIndexesAsync([history, memory, sessions, checkpoints, rag]);

// Application start, as the runtime identity: changes nothing.
await MongoDBIndexSetup.ValidateIndexesAsync([history, memory, sessions, checkpoints, rag]);
```

- An existing index is never changed. One that differs is a `MongoDBIndexException` (reason `Mismatch`) that says how: change it
  yourself, or drop it and run setup again. Setup waits until a dropped search index is gone and then creates the new one; with
  `WaitUntilReady = false` it fails with reason `NotReady` instead, and has to be run again.
- History, Memory, Sessions and Checkpoints refuse a collection that was created with a collation, with
  `MongoDBConfigurationException`: under any collation MongoDB takes some different names for the same one (`Alice` for
  `alice`, or a name with an invisible character in it), so one user could reach another's data. `EnsureIndexesAsync`
  creates a collection without one.
- A retriever accepts one, and its filters still tell `Acme` from `acme`. On MongoDB 8.0 that makes a filtered text search slow there.
- History, Memory, Sessions and Checkpoints that were never set up fail at their first use with
  `MongoDBIndexException` (reason `Missing`).
- A search against a missing search index finds nothing and raises no error. Memory and RAG then warn in the log
  (`DiagnoseEmptySearch`, on by default).
- `MongoDBIndexSetupOptions` sets how long to wait, whether to wait, and who is told about progress.

**Least privilege:** the runtime identity needs to read and write its collections, query the search indexes and list
indexes (without `listIndexes` the first-use check is skipped). Only the identity that runs setup needs to create indexes.

The sample sets up and validates a Memory provider and a hybrid RAG provider, then drops their search indexes. Set
`MONGODB_URI` and `MONGODB_DATABASE` (optionally `MONGODB_MEMORY_COLLECTION` and `MONGODB_RAG_COLLECTION`):

```powershell
dotnet run --project samples\IndexManagementQuickstart\IndexManagementQuickstart.csproj
```

See the
[.NET Index Management developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/index-management/dotnet-index-management.md).

## Ingestion samples (sample-only, not part of the runtime package)

`dotnet/samples/IngestionSamples` is a **sample-only** class library (`MongoDB.AgentFramework.Samples.Ingestion`,
`IsPackable=false`) demonstrating deterministic, incremental, tenant-scoped knowledge ingestion and the
parent-document RAG pattern, per docs/spec/features/ingestion.md's "Knowledge ingestion and bootstrap boundary". It
adds **no public type to `MongoDB.AgentFramework`**; `dotnet pack` on the runtime project never includes any
ingestion sample type. For adding chunks and deleting a source's chunks without any of this, see
[Adding and deleting chunks](#adding-and-deleting-chunks). It calls the same public `IEmbeddingGenerator<string, Embedding<float>>` abstraction and the
existing `MongoDBRetriever` for querying and index setup, rather than duplicating them.

`IncrementalIngestionPipeline` (flat chunk schema) and `ParentDocumentIngestionPipeline` (parent + embedded child
chunk schema) share the same reconciliation shape: `DocumentChunker` produces bounded, overlap-configurable,
non-empty/non-duplicate chunks; `DeterministicId`/`ContentHash` derive stable IDs and change-detecting hashes from
canonical source identity via `CanonicalFraming`'s unambiguous length-prefixed binary encoding (never delimiter
concatenation, and never a random GUID or timestamp); `BatchEmbedder` embeds only new/changed text in bounded batches
with dimension/finite-value validation; and `IChunkStore.UpsertAsync`/`DeleteAsync` reconcile unchanged (skipped),
changed (re-embedded and upserted), and stale (deleted) records. `MongoChunkStore`'s upsert/delete filters always
match `_id` **and** `tenant_id` **and** `source_id` (upsert additionally matches `record_type`), so even an accidental
or hash-collided `_id` can never cross a tenant/source/record-type scope. `IChunkStore.DeleteSourceAsync` deletes an
entire source's records in bounded pages, and `SourceManifestReconciler` compares a caller-supplied "currently known
sources" manifest against `ListSourceIdsAsync` to tombstone whole sources that have disappeared from the corpus.
Cancellation propagates through every read/embed/write/cleanup step.

`ParentDocumentRetriever` performs the parent-document RAG pattern's retrieval half: a child-only
`IChildChunkSearcher.SearchAsync` (backed by `MongoDBRetrieverChildChunkSearcher` over an existing `MongoDBRetriever`
constrained to child records), then one bounded, de-duplicated, tenant-scoped `IParentLookup.FindParentsAsync` call
hydrating at most `maxParents` distinct best-scoring parents with source attribution -- never a per-child lookup,
unbounded fan-out, or caller-suppliable pipeline callback. An optional `ParentContextBoundingOptions`
(`MaxCharactersPerParent`, `MaxTotalContextCharacters`) truncates each returned parent's content and the total
returned context deterministically, after ordering/de-duplication/attribution are finalized, without ever splitting
a UTF-16 surrogate pair.

Run the samples after setting `MONGODB_URI` and `MONGODB_DATABASE`:

```powershell
dotnet run --project samples\IncrementalIngestionQuickstart\IncrementalIngestionQuickstart.csproj
dotnet run --project samples\IncrementalIngestionQuickstart\IncrementalIngestionQuickstart.csproj -- --keep-data
dotnet run --project samples\ParentDocumentRAGQuickstart\ParentDocumentRAGQuickstart.csproj
dotnet run --project samples\ParentDocumentRAGQuickstart\ParentDocumentRAGQuickstart.csproj -- --keep-data
```

Neither sample accepts a user-supplied Vector Search index name. Each generates its own unique, sample-prefixed
index name at startup (e.g. `agent_framework_sample_incr_<guid>` / `agent_framework_sample_pd_<guid>`), provisions
it with `MongoDBRetriever.EnsureIndexesAsync` only if it doesn't already exist,
and tracks whether this run created it so cleanup never drops a pre-existing or externally configured index.
`IncrementalIngestionQuickstart` runs four steps against the same tenant: three sequential ingestions of one source
(new, unchanged, changed+stale-deleted) printing upserted/unchanged/deleted counts, then a fourth run that ingests a
second source and demonstrates `SourceManifestReconciler` tombstoning it once a subsequent manifest omits it; a
`finally` block cleans up both sources unless `--keep-data` is passed and drops the index only if this run created it.
With `--keep-data`, the deletion-demonstration runs are also skipped so no existing tenant/source records are removed.
`ParentDocumentRAGQuickstart` ingests a parent+child document, searches and hydrates the parent via
`ParentDocumentRetriever`, and cleans up its own data unless `--keep-data` is passed; it always drops the temporary
index only if this run created it. Both samples require collection read/write and Search index-management privileges, and use a deterministic
demonstration embedding generator; replace it for any real embedding model. See the
[.NET Ingestion samples developer guide](https://github.com/mongodb/ms-agent-framework-mongodb/blob/main/docs/development/ingestion/dotnet-ingestion-samples.md).
