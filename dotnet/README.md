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

The package targets `net11.0`, `net10.0`, `net8.0` and `net472` (.NET Framework 4.7.2 and later). There is no
.NET Standard target: `MongoDB.Driver` 3.x does not ship one that this package could use.

## Whose conversation is it?

One agent with one set of providers serves every user. Say whose conversation a run belongs to by setting an identity on
its session:

```csharp
AgentSession session = await agent.CreateSessionAsync();
session.SetMongoDBIdentity(new MongoDBSessionIdentity("conversation-42", userId: "user-123", tenantId: "contoso"));

await agent.RunAsync("Hello", session);
```

Chat History and Memory read it from there. The user and the tenant are optional for Chat History; Memory needs a user.
A run without an identity fails with `MongoDBConfigurationException`: nothing is guessed.

Take the values from the authenticated caller, never from the model or the message. The identity is stored with the
session, so after restoring a session yourself, set it again. The [Session Store](#session-store) does that for you: a
session it returns has the identity you asked for, whatever was stored.

Agent Framework creates the sessions of agents that run inside a workflow. There is no place to set an identity on
those, so Chat History can't be used there yet, and Memory only with a `StateFactory` that doesn't need one. The same
goes for an agent used as a tool (`AsAIFunction`), unless you pass it a session that has an identity.

## Semantic Memory

`MongoDBMemoryProvider : AIContextProvider` recalls scoped conversation
messages before an invocation and stores selected user and assistant
text afterward. It is semantic recall, not exact chat-history replay or RAG.

```csharp
var memory = new MongoDBMemoryProvider(
    database,
    "memories",
    embeddingGenerator,
    vectorDimensions: 1536,
    new MongoDBMemoryProviderOptions
    {
        ApplicationId = "my-app",
        MaxResults = 3,
        Retention = TimeSpan.FromDays(365),
    });

await memory.EnsureIndexesAsync(); // Without these, nothing deletes expired memories.
await memory.EnsureVectorSearchIndexAsync(waitUntilReady: true);
```

A run searches what its user said in any conversation, and stores under the current one. The user comes from the
[session's identity](#whose-conversation-is-it). Recall leaves out the current conversation, because chat history already
replays it (set `IncludeCurrentSession` to keep it). Set `AgentId` to keep an agent's memories to itself; the
agents of an application that leave it unset share theirs.

For other scopes, such as memories shared by a team, set `StateFactory` instead of `ApplicationId`. It returns a storage
scope and, if different, a search scope for each run.

The model gets the recalled memories as one user message that starts with
`ContextPrompt`; each entry has its date and original role. The closest `MaxResults` memories are recalled however far from
the question they are; set `MinScore` to leave out the rest. What a good value is depends on the embedding model.
The scope's tenant, application, agent, user and session are placed inside
`$vectorSearch.filter`. An identity without a tenant recalls only memories stored without one.

### Direct APIs

- `StoreAsync` batches one embedding call and writes one document per eligible
  message.
- `SearchAsync` supports ANN by default and ENN with `exact: true`.
- `DeleteByIdAsync`, `ClearSessionAsync`, `ClearUserAsync`, and `ListAsync`
  always require a durable authorization scope. A user, agent, tenant or application left out of a `MongoDBMemoryScope`
  matches only memories stored without one; set `AnyUser`, `AnyAgent` or `AnyTenant` to reach everyone's.
- Only `EnsureIndexesAsync` and `EnsureVectorSearchIndexAsync` create indexes;
  `ValidateIndexesAsync` and `ValidateVectorSearchIndexAsync` are read-only.

Direct APIs surface stable `MongoDBIntegrationException` categories.
Framework retrieval fails open only for operational retrieval/embedding
failures. Framework persistence fails open by default and can be made
fail-fast with `PersistenceFailFast`. Cancellation always propagates.
Fallback IDs used by framework persistence retries are versioned in
`AgentSession.StateBag` under the provider's advertised `StateKeys`, so they
survive session serialization and provider recreation.

Injected clients, databases, collections, and embedding generators remain
caller-owned. Only a client created by the connection-string constructor is
disposed by the provider.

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
templates are committed. The checkpoint sample deliberately requires replacing
its signing-key placeholder with a newly generated 32-byte base64 secret.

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
[.NET Memory developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/memory/dotnet-memory.md) and
[implementation specifications](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/spec/README.md).

See [Status](#status) above for packaging readiness and publishing blockers.

## Exact Chat History

`MongoDBChatHistoryProvider : ChatHistoryProvider` stores lossless, ordered
`ChatMessage` payloads. Each conversation is kept apart by application, agent,
tenant, user and session. It uses Agent Framework's public JSON serialization and
delegates lifecycle filtering, merging, and source attribution to the framework base provider.

```csharp
await using var history = new MongoDBChatHistoryProvider(
    collection,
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

By default the provider stores only messages whose source type is `External`: messages injected by context
providers (RAG chunks, recalled memories), messages replayed from history and messages with a custom source type are
left out. Set `StoreInputRequestMessageFilter` to change that. Agent Framework's own `InMemoryChatHistoryProvider`
stores injected context, so with it set `StorageInputRequestMessageFilter` to keep only `External` messages.

Saving history runs in one transaction, so a batch is atomic, and clearing uses one for the counter and the last messages
(a very large session is deleted in batches first, so a clear that fails part way is finished by running it again). The deployment
must support multi-document transactions: a replica set or sharded cluster (a single-node replica set, including Atlas Local,
works). A plain standalone `mongod` fails with `MongoDBCapabilityException`. The transactions use majority write concern, so on a
replica set that cannot reach a majority they wait until `PersistenceTimeout` (set one).

`EnsureIndexesAsync` is the only mutating provisioning operation. Runtime history
does not use MongoDB Search or the Memory collection. Unknown stored versions
fail with migration guidance.

Each message is stored as a document that you can read in `mongosh` or Compass and query, for example
`{ "message.contents.text": /refund/ }`. It reads back exactly. Whole numbers are stored as integers, and fractions and
very large whole numbers as `Decimal128`. A message that a document could not give back exactly (an unusually written
number, a repeated name, very deep nesting) is stored as its JSON text in the same field instead. Such messages are rare,
but a query on the content does not find them. Session snapshots and checkpoints are stored the same way. Anyone who can
read the collection can read the conversations in it.

The History schema version is 5. Documents from earlier versions are rejected when they are read (a session whose latest
window holds one fails to load): clear the session with `ClearMessagesAsync`.
Version 1 documents have no scope discriminator, so a scoped provider never matches
them. Stop every older writer before upgrading: a build that reads an earlier version cannot
read what this one writes, and rolling back means clearing the sessions this build wrote.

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
[.NET Chat History developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/history/dotnet-history.md).

## Session Store

`MongoDBAgentSessionStore` keeps the state of agent sessions, so a conversation can continue in another process. It is an
Agent Framework `AgentSessionStore`, so the framework's web hosts can use it. That contract is experimental (`MAAI001`). The
store also has methods of its own, for versions, an expiration for one session, and listing.

```csharp
await using var store = new MongoDBAgentSessionStore(
    collection,
    new MongoDBAgentSessionStoreOptions
    {
        ApplicationId = "my-app",
        AgentId = "assistant",
        DefaultExpiration = TimeSpan.FromDays(30),
    });

await store.EnsureIndexesAsync();

var identity = new MongoDBSessionIdentity("conversation-42", userId: "user-123");
MongoDBAgentSessionRecord created = await store.CreateAsync(identity, session, agent);

// The loaded session has this identity, so it is ready to run.
MongoDBAgentSessionRecord? loaded = await store.GetAsync(identity, agent);

// Optimistic compare-and-swap: throws MongoDBConcurrencyException on a real
// conflict; a retried, already-applied write converges instead of throwing
// (identical content, and either an identical explicit expiry or -- when
// expiresAt is omitted and DefaultExpiration is configured -- a still-future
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

- **Agent:** the name the agent is hosted by must be the store's `AgentId`, and every agent needs its own store. The hosts of
  Agent Framework 1.28 do not say which agent a session belongs to, so there agents that share a store share sessions.
- **User:** the isolation key becomes the session's user, so Chat History and Memory know it without more code. Without
  isolation there is no user, and everyone who knows a session's id shares it.
- **Tenant:** set `MapSessionKey` on the options to read a key differently, for example a tenant and a user from one
  isolation key. By default a partition that the store does not know is an error.
- **Two requests at once:** when two requests continue the same session, the first save wins and the second fails with
  `MongoDBConcurrencyException`. The hosts save after the answer, so the user who lost has already seen it; the AG-UI host
  then drops the connection. Send one message at a time in each conversation.
- **OpenAI Responses:** the host stores a session for each response, so set `DefaultExpiration`. Responses that continue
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
`expiresAt` supplied, `DefaultExpiration` configured) is instead recomputed
from "now" on every call, so a retry converges whenever the persisted
`expires_at` is still non-null and in the future, and the retry never extends
it -- only a genuine content change gets a freshly computed default expiry.
`session_id` is opaque and never trimmed -- only null/empty/whitespace-only
values are rejected, so leading/trailing-space session IDs remain distinct and
independently reachable. `EnsureIndexesAsync` is the only mutating
provisioning operation; `ValidateIndexesAsync` is read-only. `ListAsync` lists one user's sessions, the most recently
saved first, and excludes those whose `expires_at` has already passed. Without a user it lists the sessions stored
without one, never everyone's.

Every `CreateAsync`/`SetAsync`/`DeleteAsync` mutation filter also requires the
stored document's `schema_version`/`framework_version` to match this build's
supported markers. A scoped record that exists but carries an incompatible
marker is detected read-only, before any mutation is attempted, and raises a
migration exception distinct from a not-found result or a compare-and-swap
conflict; see the
[.NET Session Store migration guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-session-store-migration.md)
for the required manual remediation (there is no automated migration).

Injected clients, databases, and collections remain caller-owned; only a
client created by the connection-string constructor is disposed by the store,
including when a later construction step (such as resolving the
database/collection) fails after the client was created.

Run the sample after setting `MONGODB_URI` and `MONGODB_DATABASE`:

```powershell
dotnet run --project samples\SessionPersistenceQuickstart\SessionPersistenceQuickstart.csproj
```

Optional variables are `MONGODB_SESSION_COLLECTION`,
`MONGODB_SESSION_APPLICATION_ID`, `MONGODB_SESSION_AGENT_ID`, and
`MONGODB_SESSION_ID`. Set `MONGODB_SESSION_CLEAR=true` only when the sample's
authorized session should be removed. The MongoDB principal needs collection
read/write privileges, plus index-management privileges to run
`EnsureIndexesAsync`. No Python Session Store exists yet; see the
[implementation map](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/spec/implementation-map.md) for cross-language
sequencing. See the
[.NET Session Store developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-session-store.md),
the
[.NET Session Store contract verification](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-contract-research.md),
and the
[.NET Session Store migration guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-session-store-migration.md).


## Workflow Checkpoint Store

`Microsoft.Agents.AI.Workflows` (tested at MAF 1.28; see
[contract verification](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-checkpoint-contract-research.md))
publishes a real public checkpoint-storage extension point,
`Microsoft.Agents.AI.Workflows.Checkpointing.JsonCheckpointStore`, and
`MongoDBCheckpointStore` derives from it directly and implements all three
required abstract hooks. The package depends on Agent Framework 1.28.0 or
later; there is no upper bound and no runtime version check.

```csharp
byte[] signingKey = Convert.FromBase64String(
    Environment.GetEnvironmentVariable("MONGODB_CHECKPOINT_SIGNING_KEY")!); // >= 32 random bytes; see below

await using var store = new MongoDBCheckpointStore(
    collection,
    new MongoDBCheckpointStoreOptions
    {
        WorkflowId = "my-workflow",
        ContinuationTokenSigningKey = signingKey,
        DefaultExpiration = TimeSpan.FromDays(30),
    });

await store.EnsureIndexesAsync();

// CheckpointManager.CreateJson accepts MongoDBCheckpointStore as a real
// ICheckpointStore<JsonElement> -- a drop-in JsonCheckpointStore.
CheckpointManager manager = CheckpointManager.CreateJson(store);

CheckpointInfo root = await store.CreateCheckpointAsync("run-7", payload);
CheckpointInfo next = await store.CreateCheckpointAsync("run-7", nextPayload, root);

// Explicit, cancellable facade with a caller-supplied checkpoint id:
MongoDBCheckpointRecord saved = await store.SaveCheckpointAsync(
    "run-7", "checkpoint-42", payload, parentCheckpointId: root.CheckpointId);

MongoDBCheckpointRecord? latest = await store.GetLatestCheckpointAsync("run-7");
MongoDBCheckpointPage page = await store.ListCheckpointsAsync("run-7", limit: 100);
await store.DeleteCheckpointAsync("run-7", "checkpoint-42");
```

Checkpoints are **immutable historical records** stored in a collection and
document `doc_type` kept entirely separate from Session Store's session
documents. A canonical tenant (optional)/workflow (required) authorization
scope is applied to every query before any sort, limit, or delete. Each
checkpoint carries a monotonically, atomically allocated `sequence` number
that establishes commit order independent of wall-clock timestamps --
`GetLatestCheckpointAsync` and pagination always order by `sequence`, never
`created_at`. Sequence allocation and the checkpoint write commit together
inside one MongoDB transaction (`collection.Database.Client.StartSessionAsync`
+ `IClientSessionHandle.WithTransactionAsync`), so concurrent writers for the
same session genuinely serialize on the shared sequence counter and no two
checkpoints ever observe the same sequence, and a duplicate idempotent retry
never burns a sequence value. This requires a deployment that supports
multi-document transactions (a replica set, sharded cluster, or `mongos`); a
standalone `mongod` rejects transaction usage, and `SaveCheckpointAsync`/
`CreateCheckpointAsync` fail with `MongoDBCapabilityException` rather than
silently giving up the ordering guarantee. The exact framework-produced
checkpoint JSON payload is stored as a readable document, or as JSON text
when a document could not give the same JSON back (see Chat History above),
so unusual numeric literals round-trip exactly.

Saving under an already-used checkpoint identifier with identical payload
content and identical parent lineage converges (idempotent retry, no new
sequence allocated, `expires_at` never extended); saving with a *different*
payload or a *different* parent throws `MongoDBConcurrencyException` -- a
real conflict against an immutable record is never silently overwritten.
Branched lineage (multiple children of the same parent) is fully supported
and independently retrievable. Every document identifier, cache key, and
signed payload is built from length-prefixed binary framing of its
components (never delimiter-joined text), so an opaque caller-controlled
identifier containing any character -- including one this store could
otherwise have chosen as a delimiter -- can never collide with a different
logical identity. `ListCheckpointsAsync` is bounded per call and returns an
opaque, scoped, versioned, tamper-rejecting continuation token for the next
page; a token from a different tenant/workflow scope, or one that has been
altered, is rejected with `MongoDBConfigurationException` rather than
silently returning wrong-scope or skipped data. Continuation tokens are
HMAC-SHA256-signed with the required, server-held
`MongoDBCheckpointStoreOptions.ContinuationTokenSigningKey` (at least 32
cryptographically random bytes, generated for example with
`RandomNumberGenerator.GetBytes(32)`, loaded from a secret manager or
protected environment variable, and kept stable and identical across every
store instance that must accept each other's tokens) -- the key is combined
with this store's own tenant/workflow scope for domain separation and is
never derived from a token's own contents, so a token cannot be forged or
replayed across a differently scoped store without knowledge of the secret.
`ContinuationTokenSigningKey` is excluded from `MongoDBCheckpointStoreOptions.ToString()`
so it is never accidentally logged.

The raw framework hooks (`CreateCheckpointAsync`, `RetrieveCheckpointAsync`,
`RetrieveIndexAsync`) accept no `CancellationToken` -- a real, verified
`JsonCheckpointStore` contract constraint, not a design choice -- so
`MongoDBCheckpointStore` additionally exposes a richer, explicitly
cancellable facade (`SaveCheckpointAsync`, `LoadCheckpointAsync`,
`GetLatestCheckpointAsync`, `ListCheckpointsAsync`, `DeleteCheckpointAsync`)
sharing the same internal storage core. `RetrieveCheckpointAsync` throws
`KeyNotFoundException` when a checkpoint is absent (matching
`ICheckpointManager`'s documented convention); `LoadCheckpointAsync` instead
returns `null`. `CreateCheckpointAsync` still applies the configured
`PersistenceTimeout` even though the base contract gives it no
`CancellationToken` to observe an external one -- a hung write fails with a
stable `MongoDBTimeoutException` rather than blocking the caller indefinitely.

Every save/load/delete filter also requires the stored document's
`schema_version` to match this build's supported constant. A scoped
checkpoint that exists but carries an incompatible marker is detected
read-only, before any mutation is attempted, and raises a migration
exception; see the
[.NET Workflow Checkpoint Store migration guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-checkpoint-store-migration.md)
for the required manual remediation (there is no automated migration).

Injected clients, databases, and collections remain caller-owned; only a
client created by the connection-string constructor is disposed by the
store, including when a later construction step fails after the client was
created.

Run the sample after setting `MONGODB_URI`, `MONGODB_DATABASE`, and
`MONGODB_CHECKPOINT_SIGNING_KEY` (a base64-encoded, at least 32-byte
cryptographically random secret, for example generated with
`openssl rand -base64 32`):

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
transactions (a replica set, sharded cluster, or `mongos`). No Python
Workflow Checkpoint Store exists yet; see the
[implementation map](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/spec/implementation-map.md) for cross-language
sequencing. See the
[.NET Workflow Checkpoint Store developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-checkpoint-store.md),
the
[.NET Workflow Checkpoint Store contract verification](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-checkpoint-contract-research.md),
and the
[.NET Workflow Checkpoint Store migration guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/persistence/dotnet-checkpoint-store-migration.md).



## RAG contracts, typed filters, Vector Search (ANN/ENN), FullText, and HybridRrf

`MongoDBSearchMode` (`VectorAnn`, `VectorEnn`, `FullText`, `HybridRrf`), the bounded typed `MongoDBRAGFilter` AST,
the immutable `MongoDBRAGResult`, and `MongoDBRAGProviderOptions` are available under
`dotnet/src/MongoDB.AgentFramework/RAG/`. `MongoDBRAGFilter` is created only through static factories
(`Equal`, `NotEqual`, `In`, `NotIn`, `Range`, `And`, `Or`) with bounded nesting depth and value counts, and is
completely translatable into a `$vectorSearch` match filter or a `$search` compound filter through the internal
`RAGFilterTranslator`.

`MongoDBRAGProvider` executes live `VectorAnn`/`VectorEnn`/`FullText`/`HybridRrf` retrieval through `SearchAsync`,
and `CreateTextSearchProvider` gives it to an agent (see [RAG in an agent](#rag-in-an-agent)). `HybridRrf` uses MongoDB's native `$rankFusion` stage to combine a
Vector Search ANN input and a Search text input (weighted reciprocal-rank fusion) and requires **both** an
embedding generator/dimensions and Search index/field configuration; `ValidateHybridSearchCapabilityAsync` is an
opt-in seam validating MongoDB 8.0+ and both indexes without ever being called implicitly by `SearchAsync`.
`FullText` never requires or invokes an embedding generator: a dedicated constructor overload family
(`MongoDBRAGProvider(database, collectionName, options, ...)`, and the matching collection/client/connection-string
overloads) accepts no `embeddingGenerator`/`vectorDimensions` parameters at all.

```csharp
MongoDBRAGFilter filter = MongoDBRAGFilter.And(
    MongoDBRAGFilter.Equal("tenant_id", "tenant-a"),
    MongoDBRAGFilter.In("category", ["news", "docs"]));

var vectorOptions = new MongoDBRAGProviderOptions
{
    SearchMode = MongoDBSearchMode.VectorAnn,
    VectorIndexName = "knowledge_vector_index",
    VectorFieldName = "embedding",
    TopK = 5,
    MandatoryFilter = filter,
};

await using var rag = new MongoDBRAGProvider(
    database,
    "knowledge_chunks",
    embeddingGenerator,
    vectorDimensions: 1536,
    vectorOptions);

IReadOnlyList<MongoDBRAGResult> results = await rag.SearchAsync("What color do widgets ship in?");

// FullText: no embedding generator required.
var fullTextOptions = new MongoDBRAGProviderOptions
{
    SearchMode = MongoDBSearchMode.FullText,
    SearchIndexName = "knowledge_search_index",
    SearchTextFieldNames = ["text"],
    TopK = 5,
    MandatoryFilter = filter,
};

await using var fullTextRag = new MongoDBRAGProvider(database, "knowledge_chunks", fullTextOptions);
IReadOnlyList<MongoDBRAGResult> fullTextResults = await fullTextRag.SearchAsync("What color do widgets ship in?");

// HybridRrf: native $rankFusion over both a Vector Search input and a Search input; requires both an embedding
// generator/dimensions and Search index/field configuration.
var hybridOptions = new MongoDBRAGProviderOptions
{
    SearchMode = MongoDBSearchMode.HybridRrf,
    VectorIndexName = "knowledge_vector_index",
    SearchIndexName = "knowledge_search_index",
    SearchTextFieldNames = ["text"],
    TopK = 5,
    MandatoryFilter = filter,
};

await using var hybridRag = new MongoDBRAGProvider(
    database, "knowledge_chunks", embeddingGenerator, vectorDimensions: 1536, hybridOptions);
IReadOnlyList<MongoDBRAGResult> hybridResults = await hybridRag.SearchAsync("What color do widgets ship in?");

// Native reranking ($rerank): one option reorders VectorAnn, FullText, or HybridRrf results with a Voyage AI
// reranking model running inside Atlas, so the most relevant chunks come first. Requires MongoDB Atlas on
// MongoDB 9.0+ with Native Reranking enabled in Project Settings (unavailable on self-managed/Atlas Local;
// rerank-3 models additionally require a dedicated M10+ cluster). The rerank score becomes Score and is also
// exposed as RerankScore; ScoreDetails carries { retrievalScore, rerankScore, rerankModel }.
var rerankOptions = new MongoDBRAGProviderOptions
{
    SearchMode = MongoDBSearchMode.HybridRrf,
    VectorIndexName = "knowledge_vector_index",
    SearchIndexName = "knowledge_search_index",
    SearchTextFieldNames = ["text"],
    TopK = 5,
    EnableReranking = true,
    RerankModel = "rerank-2.5",       // default; MongoDBRAGProviderOptions.DefaultRerankModel
    RerankCandidateCount = 50,        // candidates reranked before narrowing to TopK (max 1000)
    MandatoryFilter = filter,
};

await using var rerankRag = new MongoDBRAGProvider(
    database, "knowledge_chunks", embeddingGenerator, vectorDimensions: 1536, rerankOptions);
await rerankRag.ValidateRerankCapabilityAsync();  // fails fast and clearly on an unsupported deployment
IReadOnlyList<MongoDBRAGResult> rerankedResults = await rerankRag.SearchAsync("What color do widgets ship in?");
```

See `samples/RAGReranking` for a runnable side-by-side comparison of answer quality with and without reranking on
the same knowledge base.

### RAG in an agent

`CreateTextSearchProvider` creates Agent Framework's own `TextSearchProvider` over a `MongoDBRAGProvider`. By default it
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
  `MongoDBRAGResult`.
- Only `http` and `https` source URLs are shown to the model.
- A search before a model call also uses the last three things the user said, so a follow-up question finds something. They are
  kept in the session. `RecentMessageMemoryLimit` changes that. Of a very long text, such as a pasted log, only the last 4,000
  characters are searched for.
- When a search before a model call fails, for any reason, the framework logs it to `loggerFactory` and the agent answers without
  passages. To find a wrong option or index, call a `Validate*` method when the application starts. The log gets the whole
  exception, which can name the server. A failed tool call is reported to the model instead; after a few in a row the run
  fails.
- An agent with two of these needs a different `StateKey` for each, and with tools a different `FunctionToolName`.

See `samples/CustomerSupport` for an agent that uses the tool.

This slice does not provision Vector Search or Search indexes itself; the target index/indexes must already exist
before `MongoDBRAGProvider` connects. See [Index Management](#index-management) below for the separate facade that
provisions them. Injected clients/databases/collections/embedding generators remain caller-owned; only a client
created by the connection-string constructor is disposed by the provider.

Run the sample after setting `MONGODB_URI`, `MONGODB_DATABASE`, and a pre-provisioned Vector Search index
(`MONGODB_RAG_VECTOR_INDEX`, optionally `MONGODB_RAG_COLLECTION`). Additionally set `MONGODB_RAG_SEARCH_INDEX` to a
pre-provisioned Search index to also see the FullText and HybridRrf demonstrations (both skipped otherwise;
HybridRrf additionally requires a MongoDB 8.0+ deployment):

```powershell
dotnet run --project samples\RAGQuickstart\RAGQuickstart.csproj
```

See the [.NET RAG contracts developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/rag/dotnet-rag.md), the
[.NET Vector RAG developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/rag/dotnet-rag-vector-search.md), the
[.NET FullText RAG developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/rag/dotnet-rag-full-text-search.md), and the
[.NET HybridRrf RAG developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/rag/dotnet-rag-hybrid-rrf.md) for the full public
surface, pipeline shape, and deferred work.

## Index Management

`MongoDBMemoryIndexManager` and `MongoDBRAGIndexManager` (`dotnet/src/MongoDB.AgentFramework/Memory/` and
`.../RAG/`) are explicit, feature-specific facades over the same shared internal index mechanics
`MongoDBMemoryProvider`/`MongoDBRAGProvider` use, independently constructible from a database, collection, client,
or connection string without requiring a provider or an embedding generator. They exist to keep the "provisioner"
role (creating, updating, waiting for, and dropping indexes) operationally and privilege-separate from the
"runtime" role a running provider plays (ADR
[0006](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/decisions/0006-make-index-provisioning-explicit.md)/[0016](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/decisions/0016-keep-index-facades-in-runtime-packages.md)):

```csharp
var definition = new MongoDBVectorSearchIndexDefinition(
    indexName: "agent_framework_memory",
    vectorFieldName: "content_embedding",
    vectorDimensions: 1536,
    filterFieldPaths: ["tenant_id", "application_id", "agent_id", "user_id", "session_id"]);

// Provisioner: run under a distinct, more privileged identity than the runtime provider connects with.
await using var provisioner = new MongoDBMemoryIndexManager(client, "my_database", "memories", definition);
await provisioner.EnsureIndexAsync(waitUntilReady: true, timeout: TimeSpan.FromMinutes(5));

// Runtime: read-only validation only -- never creates, updates, or drops.
await using var runtime = new MongoDBMemoryIndexManager(client, "my_database", "memories", definition);
MongoDBIndexComparison comparison = await runtime.ValidateIndexAsync();
```

Every `Get*`/`List*`/`Validate*` method never mutates MongoDB; only `Create*`/`Ensure*`/`Update*`/`Drop*` do, and only
when explicitly called -- never from a constructor or a framework lifecycle hook. `Create*` is a strict, non-idempotent
create-only operation (throws `MongoDBIndexAlreadyExistsException` if the index already exists); `Ensure*` is the
idempotent operation shown above and is what a deployment retry loop should call: it creates a missing index and never
changes an existing one, which can have analyzers or fields of its own. An index that does not match is a
`MongoDBIndexMismatchException` that says what differs; `Update*` replaces its whole definition. Both validate the index
afterwards, so a rival concurrent creator winning with an incompatible definition is still caught. Comparison is semantic and
order-insensitive, and distinguishes an actionable mismatch (`MongoDBIndexComparison.Mismatches`) from a merely
informational compatible difference (`CompatibleDifferences`). A terminal `Failed` build is never automatically
retried or repaired -- it surfaces immediately as `MongoDBIndexFailedException` and never enters the polling loop. `WaitUntilReadyAsync`/`Ensure*(waitUntilReady: true)` poll
with a bounded, cancellable exponential backoff whose per-attempt deadline bounds even a hung underlying call,
distinguishing the caller's own cancellation from the bounded timeout. A connected identity lacking
index-management privileges raises `MongoDBIndexPrivilegeException` distinctly from a generic deployment error.

**Least privilege:** runtime identities (what `MongoDBMemoryProvider`/`MongoDBRAGProvider` connect with) should only
ever need collection read/write/aggregate plus Search query permissions -- never `createSearchIndexes`/
`updateSearchIndexes`/`dropSearchIndexes`. Reserve those index-management privileges for a separate provisioner
identity that runs the `Ensure*`/`Update*`/`Drop*` calls, typically as a deployment-pipeline step. Exact
built-in/custom MongoDB roles must still be verified against the target deployment before package publication.

Run the sample after setting `MONGODB_URI` and `MONGODB_DATABASE` (optionally `MONGODB_MEMORY_COLLECTION` and
`MONGODB_RAG_COLLECTION`):

```powershell
dotnet run --project samples\IndexManagementQuickstart\IndexManagementQuickstart.csproj
```

The sample constructs separate provisioner and runtime facade instances side by side over both a Memory Vector
Search index and a RAG Hybrid (Vector Search + Search) index pair, then drops all three indexes at the end. See the
[.NET Index Management developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/index-management/dotnet-index-management.md).

## Ingestion samples (sample-only, not part of the runtime package)

`dotnet/samples/IngestionSamples` is a **sample-only** class library (`MongoDB.AgentFramework.Samples.Ingestion`,
`IsPackable=false`) demonstrating deterministic, incremental, tenant-scoped knowledge ingestion and the
parent-document RAG pattern, per docs/spec/features/ingestion.md's "Knowledge ingestion and bootstrap boundary". It
adds **no public type to `MongoDB.AgentFramework`**; `dotnet pack` on the runtime project never includes any
ingestion sample type. It calls the same public `IEmbeddingGenerator<string, Embedding<float>>` abstraction and the
existing `MongoDBRAGProvider`/`MongoDBRAGIndexManager` for querying and provisioning, rather than duplicating them.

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
`IChildChunkSearcher.SearchAsync` (backed by `MongoDBRAGChildChunkSearcher` over an existing `MongoDBRAGProvider`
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
it via `MongoDBRAGIndexManager.EnsureVectorSearchIndexAsync(waitUntilReady: true)` only if it doesn't already exist,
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
[.NET Ingestion samples developer guide](https://github.com/mongodb/mongo-maf-provider/blob/main/docs/development/ingestion/dotnet-ingestion-samples.md).
