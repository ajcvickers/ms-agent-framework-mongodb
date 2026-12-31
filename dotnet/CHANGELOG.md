# Changelog

All notable changes to the `MongoDB.AgentFramework` NuGet package are
documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this package
uses [Semantic Versioning](https://semver.org/) independently from the
Python `agent-framework-mongodb` distribution (see
[compatibility and migration](../docs/spec/compatibility-migration.md)).

Releases are published by Evergreen when a `dotnet-v<version>` tag is pushed;
see [evergreen/README.md](evergreen/README.md).

## [0.1.0-preview.1]

Pre-1.0 preview. This is **not** a first stable release and does not
establish a public API compatibility baseline in the SemVer sense -- see
[PublicAPI baseline (pre-1.0)](../docs/development/release/dotnet-packaging-release.md#publicapi-baseline-pre-10).

### Added

- `AutoEmbedModel` on Memory and the retriever: MongoDB makes the embeddings, with a Voyage AI model, and no embedding
  generator is needed. Off by default, because MongoDB then sends the text to that service and bills for it.
- Large attachments: `Attachments = new MongoDBGridFSAttachments(database)` on Chat History (`StoreAttachmentsInGridFS()`
  in DI) keeps files over `MaxInlineAttachmentBytes` in GridFS, or in a `MongoDBAttachmentStore` of the application's own,
  and `DeleteUnreferencedAttachmentsAsync` removes files that no message names. Without it, a run whose files are too
  large to store now fails before the model is called, and so does a run with one file over about 125,000,000 bytes, with or
  without it.
- `CreateTextSearchProvider` logs to the retriever's logger factory unless it is given one: failed searches as errors, and the
  number of results of each search at `Information`.
- A hybrid search works with an index whose last change failed, while the version before it still answers.
- `EnsureIndexesAsync` waits for a search index that is being deleted and then creates it.
- `MongoDBRunReport` lists what Memory recalled and RAG retrieved while it is open: each query and its scored results.
  `Follow` reads a stream of updates for it inside an iterator.
- A retriever filters each search by its request: `TenantFieldName` (the tenant of the session's identity), `FilterFactory`
  and a `SearchAsync` overload that takes a session and a filter, over the fields in `FilterFieldNames`. `MinScore` leaves
  out low results.
- `MongoDBRetriever.AddChunksAsync` embeds and stores chunks, `ReplaceSourceAsync` replaces all of a source's chunks in one
  transaction, and `DeleteSourceAsync` deletes them.
- To show and delete a user's data: Memory's `ListAsync` returns each memory's text and message id, `ClearAsync` takes
  creation-time bounds and `DeleteByMessageIdAsync` deletes by message;
  `MongoDBChatHistoryProvider.ClearUserMessagesAsync` clears every session of a user, and
  `MongoDBCheckpointStore.ForUser(userId).DeleteAllCheckpointsAsync()` every checkpoint. The Checkpoint Store needs one
  more index, `checkpoint_user_lookup`: a collection that an earlier build set up fails until `EnsureIndexesAsync` runs
  again.
- Memory's `MaxMessageLength` leaves out longer messages. A storage filter may change a message before it is remembered,
  and is not given what context providers added, which is never remembered.
- Memory's lists and deletes, and the Checkpoint Store's deletes, compare names exactly in a collection whose collation
  ignores case.
- A filter of a full-text or hybrid search is exact whatever the Search index does with its field: an exclusion holds
  over a field that the index does not map, and a filter does not ignore case where the index does.
- `MongoDBAgentFrameworkTelemetry` names the `ActivitySource` and `Meter`. Span tags and metric dimensions are
  `mongodb.agentframework.*` and `error.type`; a completed operation is logged at `Debug`, and a failure is reported once.
- A session's `Version` is an opaque token that no two saves share, so an `expectedVersion` from before a delete cannot
  match the session created after it.
- `MongoDBCheckpointStore.ForUser(userId, tenantId)` is the store as one user sees it: its checkpoints are kept apart from
  every other user's and from the store's own.
- `MongoDBCheckpointStore.DeleteCheckpointsAsync(sessionId)` removes a session's checkpoints. The store's public API is
  otherwise the framework's `JsonCheckpointStore` contract and index setup.
- Memory and retriever searches stop after five seconds unless `RetrievalTimeout` says otherwise. Every other read and
  write, or each step of a long one, stops after one minute unless `RetrievalTimeout` or `PersistenceTimeout` says
  otherwise. `DeleteUnreferencedAttachmentsAsync` and index setup have neither.
- Public exceptions: `MongoDBAgentFrameworkException` (the base, with `IsTransient`), `MongoDBConfigurationException`,
  `MongoDBConcurrencyException`, `MongoDBCapabilityException`, `MongoDBIndexException` (with `Reason`) and
  `MongoDBUnavailableException`. Bad arguments are `ArgumentException`; a run without an identity is
  `InvalidOperationException`.

- `services.AddMongoDBAgentFramework(...)` registers the providers and stores, by type or keyed by a name, with standard
  .NET options. `EnsureIndexesOnStartup` and `ValidateIndexesOnStartup` set up or check their indexes when the host
  starts; without them nothing runs at start. New dependencies: `Microsoft.Extensions.DependencyInjection.Abstractions`,
  `Microsoft.Extensions.Hosting.Abstractions` and `Microsoft.Extensions.Options`.
- `MongoDBSessionIdentity`: the session, user and tenant of a conversation, set once with `session.SetMongoDBIdentity(...)`
  and read by Chat History and Memory, so one agent with one set of providers serves every user. The Session Store sets it
  on the sessions it returns. A run without one fails, and so does one whose identity was only restored with the session,
  unless the provider's `TrustStoredIdentity` option is set. It replaces `SessionId` and `TenantId` on
  `MongoDBChatHistoryProviderOptions`, `UserId` and `TenantId` on `MongoDBAgentSessionStoreOptions`, the session ids that
  methods took, and the state factory that `MongoDBMemoryProvider` constructors took (now
  `MongoDBMemoryProviderOptions.StateFactory`, for scopes other than the default ones). An existing database needs its
  indexes updated: Memory's has a new filter field, `tenant_id` (drop the index and run `EnsureIndexesAsync` again, which
  reports the old one as a mismatch), and the Session Store has a new index (`EnsureIndexesAsync` creates it).
- `MongoDBMemoryProvider` (`MessageAIContextProvider`, so it also works with `AIAgentBuilder`)
  for scoped semantic conversation recall over MongoDB Vector Search.
  `MongoDBMemoryProviderOptions.DiagnoseEmptySearch` (default on) logs a warning when a search that returns nothing
  finds the Vector Search index missing, not yet queryable or failed; it adds one `listSearchIndexes` call to such searches.
  Recalled memories reach the model as one user message that starts with `ContextPrompt` and lists each memory with its
  date and original role, instead of as separate messages with their original roles. Memories of the current
  conversation (the session of the storage scope) are left out unless `MongoDBMemoryProviderOptions.IncludeCurrentSession`
  is set. `SearchInputMessageFilter`, `StorageInputRequestMessageFilter` and `StorageInputResponseMessageFilter` choose which
  messages are searched for and stored. The framework hooks store only what the user said, unless
  `StorageInputResponseMessageFilter = static messages => messages` asks for the replies too. Of a transcript that is what
  the user said after the last reply, and a user message with an `AuthorName` is left out, as it can be another agent's.
  When MongoDB can't be reached, every operation reports `MongoDBUnavailableException` instead of the driver's
  `TimeoutException`, so an agent run goes on without recalled or retrieved context instead of failing. A message too
  big for one document is a `MongoDBAgentFrameworkException`.
  `EnsureIndexesAsync` creates the collection when it does not exist yet, so it works on a new database.
- `MongoDBMemoryProviderOptions.MinScore` leaves memories that are not close enough out of an agent's context, and each
  recalled entry carries its score as `_memory_score`.
- `MongoDBMemoryScope.AnyUser`, `AnyAgent` and `AnyTenant` (see Changed).
- `MongoDBRetrieverOptions.DiagnoseEmptySearch` (default on) does the same for RAG: a search that returns nothing
  inspects the index or indexes its mode queries (vector, search, or both for hybrid) and logs a warning for one that is
  missing, not yet queryable or failed; it adds one `listSearchIndexes` call per inspected index to such searches.
- `MongoDBChatHistoryProvider` (`ChatHistoryProvider`) for lossless, ordered
  exact chat-history replay. Saving and clearing use transactions, so it needs a
  replica set or sharded cluster: **a plain standalone `mongod` fails every save and
  clear with `MongoDBCapabilityException`** (loading still works). A very large session
  is cleared in batches, so a clear that fails part way is finished by running it again.
  A driver `TimeoutException` (no server could be selected) from History surfaces as
  `MongoDBUnavailableException`.
- `MongoDBRetriever` (VectorAnn/ENN, FullText, HybridRrf), typed
  `MongoDBSearchFilter`, for read-only authoritative knowledge retrieval.
- `MongoDBAgentSessionStore` lists a user's most recently saved sessions first.
- `MongoDBAgentSessionStore`, an Agent Framework `AgentSessionStore` that the framework's web hosts can use, with methods of its
  own for versions, expiration and listing. A host's isolation key becomes the session's user, so Chat History and Memory
  know it; `MongoDBAgentSessionStoreOptions.MapSessionKey` reads a key differently. When two requests continue the same
  session, the second save succeeds if it would store what is already there and otherwise fails with
  `MongoDBConcurrencyException`. See
  [Session Store](../dotnet/README.md#session-store). On the store's main read
  and write paths a driver `TimeoutException` surfaces as
  `MongoDBUnavailableException`. An exception thrown by the
  agent's own `DeserializeSessionAsync` is not wrapped: `GetAsync` lets it reach the caller as thrown.
  The reads that check for an existing session after a conflicting write go to the primary.
- `MongoDBCheckpointStore` -- a real `JsonCheckpointStore` implementation for
  resumable Agent Framework workflow checkpoint state and lineage. Its save uses a
  transaction (replica set or sharded cluster; the driver's client-side standalone
  error is reported as `MongoDBCapabilityException`), pins read concern, read
  preference and write concern for it, and a driver `TimeoutException` surfaces as
  `MongoDBUnavailableException`. A save that is cancelled or times out ends its
  server transaction (it can return up to about 5 s late on a stalled link).
- Documented the expected `InvalidOperationException` ("Only ConversationId or ChatHistoryProvider may be used")
  raised by MAF's `ChatClientAgent` when a service-managed-history chat client (the OpenAI/Azure OpenAI Responses
  client with stored output, OpenAI Conversations, Foundry agents) is combined with `MongoDBChatHistoryProvider`,
  with the three resolutions (disable stored output, drop the provider, or set
  `ChatClientAgentOptions.ThrowOnChatHistoryProviderConflict = false`). See the
  [.NET Chat History developer guide](../docs/development/history/dotnet-history.md).
- Native reranking for `MongoDBRetriever`: `MongoDBRetrieverOptions.EnableReranking`,
  `RerankModel` (default `rerank-2.5`), and `RerankCandidateCount` append MongoDB's native `$rerank` stage
  (Atlas Native Reranking, GA on MongoDB Atlas with MongoDB 9.0+; requires Native Reranking enabled in Project
  Settings) after VectorAnn, FullText, and HybridRrf retrieval. `MongoDBSearchResult.RerankScore` surfaces the
  rerank score, and `ScoreDetails` carries `{ retrievalScore, rerankScore, rerankModel }`.
  Searches and `ValidateIndexesAsync` fail fast with a clear capability error on a server older than 9.0, and a
  recognized server rejection of `$rerank` (self-managed, Atlas Local, or the feature disabled) is the same error. VectorEnn is excluded (exact search cannot over-fetch a rerank candidate pool).
  See the `RAGReranking` sample for a side-by-side quality comparison.
- `net11.0` and `net472` (.NET Framework 4.7.2 and later) targets.
- Finalized NuGet package metadata: authors, license (MIT), project/
  repository URLs, tags, release notes, README embedding, symbol packages
  (`.snupkg`), and SourceLink (built into the .NET SDK).
- Deterministic package builds.
- A pre-1.0 Roslyn PublicAPI analyzer baseline
  (`PublicAPI.Shipped.txt`/`PublicAPI.Unshipped.txt`).
- Evergreen packaging and release (`dotnet/evergreen/`), modelled on
  `mongo-mevd-provider`: Windows and Ubuntu test variants, an
  Authenticode-signed (Garasign) package on every commit, and on a
  `dotnet-v*` tag smoke tests against the packed package, NuGet push and
  SSDLC reports. A minimal GitHub Actions pull-request build
  (`dotnet-build.yml`), plus `dotnet-integration.yml` (weekly real-Atlas
  integration tests), `dotnet-security.yml` and
  `dotnet-agent-framework-compatibility.yml`.

### Changed

- `MongoDBSearchResult.RawDocument` no longer holds the vector field: searches leave it on the server.
- A message that Chat History cannot serialize is still a `MongoDBMappingException`, and now names the part.
- The Session Store refuses a host's `AgentSessionStoreKey` that has no `isolation` partition, which would be a session
  with no user that everyone with its id shares. Set `AllowSessionsWithoutUser` for an application with one user, or
  `MapSessionKey` to read keys yourself.
- Index setup is one interface, `IMongoDBIndexSetup` (`EnsureIndexesAsync`, `ValidateIndexesAsync`), on every provider and
  store, RAG included, with `MongoDBIndexSetup` to run several at once. The index managers, index definitions and
  `Ensure*`/`Validate*` methods for single indexes are gone from the public API. An existing index is never changed: one
  that differs is a `MongoDBIndexException` (reason `Mismatch`).
- History, Memory, the Session Store and the Checkpoint Store that were never set up fail at their first use with
  `MongoDBIndexException` (reason `Missing`).
- When `MaxMessages`, `MaxAge` or expiry cuts a conversation, `MongoDBChatHistoryProvider` no longer returns a start that
  a model service may refuse: a tool result without its call, or a confirmation without its request.
- An embedding model that times out no longer fails the agent run as a cancellation: it is a `MongoDBAgentFrameworkException`.
- Memory and RAG leave out a stored document they cannot read, with a warning, instead of failing the search. A search that
  finds nothing else still throws `MongoDBAgentFrameworkException`. RAG accepts ids of any type but null, `Guid` included.
- Memory does not recall expired memories, and its warnings about a failed recall or save name the cause.
- Of a very long text, `MongoDBRetriever.CreateTextSearchProvider` searches for the last 4,000 characters.
- Hybrid searches keep working while one of their indexes is being rebuilt.

- Target frameworks are now `net11.0`, `net10.0` and `net472`. The `net8.0` and
  `net9.0` targets are dropped: Agent Framework 1.29 has neither, and both .NET
  versions are out of support.
- The assembly is now strong-named with the MongoDB C# driver's checked-in key
  (`MongoDB.Driver.snk`), giving it public key token `94992a530f44e321` — the
  same identity as `MongoDB.Driver`. The key must never change once published:
  that changes the assembly identity and breaks compiled consumers.
- Dependencies are now minimums with no upper bound: Microsoft Agent Framework
  (`Microsoft.Agents.AI`, `Microsoft.Agents.AI.Abstractions`, `Microsoft.Agents.AI.Workflows`) 1.29.0,
  `Microsoft.Extensions.AI.Abstractions` 11.0.1,
  `Microsoft.Extensions.Logging.Abstractions` 11.0.0, `MongoDB.Driver`
  3.14.1 and `System.Text.Json` 11.0.1 (declared for `net472` only; on `net10.0` and later it is part of the runtime, so the floor
  cannot protect those apps: they need the 10.0.16 or 11.0.1 runtime for
  GHSA-jhxf-6qff-p2jg). Previously Agent Framework was capped below 1.17.0.
- `MongoDBRetriever.CreateTextSearchProvider` replaces `MongoDBRetrieverContextProvider` and its options. It creates Agent
  Framework's `TextSearchProvider`, which searches before each model call or gives the model a search tool. The model now
  sees each passage's source name and its URL (`http` and `https` only), and a search before a model call also uses the last
  three things the user said. Such a search that fails for any reason, a wrong option or index included, is logged by the
  framework and the agent goes on without passages; `SearchAsync` and the `Validate*` methods still throw.
- `MongoDBChatHistoryProvider` stores only `External` request messages by
  default, so injected context (RAG, Memory) is neither stored nor replayed; set
  `StoreInputRequestMessageFilter` to store more.
- `MongoDBChatHistoryProvider`, `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` store messages, sessions and
  checkpoints as documents that can be read and queried, and that give exactly the same JSON back (large `ulong` and `decimal`
  values, `1.50` and `-0.0` included). What a document could not give back exactly, or what fits MongoDB's size limit only
  as text, is stored as its JSON text in the same field. The schema versions are 6 (History), 2 (sessions) and 2
  (checkpoints); documents from earlier builds are not read. Stop old writers before upgrading.
- `MongoDBChatHistoryProvider`, `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` reject a document over MongoDB's 16 MiB
  limit with `MongoDBAgentFrameworkException`, before anything is sent, instead of a raw driver `FormatException` (or, for
  `SetAsync`, a generic persistence error wrapping the server's refusal). Sizes are serialized document bytes, not characters; the message never contains the content.
- `MongoDBChatHistoryProvider` saves each message on its own terms, so a turn can be sent again after a failure: a message with an
  id is stored once and the new answer is added. It used to fail as "partly stored". The same id with different content is
  another message, which tool approval (`ApprovalRequiredAIFunction`) needs. A message without an id is always new.
- `MongoDBMemoryProvider` stores the same text by the same author in the same scope once. A repeat moves its expiry on, and
  `StoreAsync` does not count it.
- The providers no longer keep unfinished saves in the session. `mongodb_history_pending_batches` and
  `mongodb_memory_pending_batches` in stored sessions are ignored.
- A tool approval request whose session was not saved no longer fails every later turn of the conversation:
  `MongoDBChatHistoryProvider` leaves it out of what the model is sent. For this it records the calls that wait for an
  approval in the session (`mongodb_history_unanswered`).
- The ids of History messages and of memories are made in a new way, which no driver setting changes. Memories stored by earlier
  builds are still found, but the same text can be stored once more.
- Each provider and store has one constructor, which takes an `IMongoDatabase`, the options and an optional `ILoggerFactory`
  (and an embedding generator, for Memory and RAG). None of them is disposable any more. With a connection string, write
  `new MongoClient(uri).GetDatabase(name)`.
- The options are classes with setters. `CollectionName` and, for Memory and RAG, `VectorDimensions` moved there from the
  constructors. `VectorDimensions` can be left out when the embedding generator reports it.
- Renamed options: `DefaultExpiration` is `Retention`, `TopK` is `MaxResults`, Memory's `IndexName` is `VectorIndexName`, and
  History's `StoreInputRequestMessageFilter` and `StoreInputResponseMessageFilter` start with `StorageInput`. Memory's
  `Similarity` is a `MongoDBVectorSimilarity`. RAG's `SearchMode` defaults to `VectorAnn`.
- `MongoDBCheckpointStoreOptions.ContinuationTokenSigningKey` is gone. Tokens of earlier builds are refused.
- Memories have a `schema_version`, 1. A search leaves out one of another version with a warning; it can still be listed and
  deleted. Memories without a version, from earlier builds, are read as before.
- A stored message, session or checkpoint of another `schema_version` is not read, and the exception names both versions.
  Deleting and clearing work on any version, and so does `SetAsync` without an expected version, which replaces the
  session. It also tries again when another writer inserts the session at the same moment.
- `MongoDBAgentSessionStore.ListAsync` filters on the scope discriminator, so it uses an index instead of
  scanning the collection.
- `MongoDBChatHistoryProvider.ClearMessagesAsync` no longer deletes the `_kind: "reservation"` documents that pre-release builds wrote
  before saves used transactions: deleting them scanned the whole collection on every clear. Reads and indexes ignore them; delete
  them by hand if you want the space back.
- `MongoDBMemoryScope` has no constructor that takes the identities. Name them:
  `new MongoDBMemoryScope { ApplicationId = "my-app", UserId = userId }`. The second argument was the agent, so
  `new("my-app", userId)` compiled and filed the memories under an agent.
- `DeleteUnreferencedAttachmentsAsync` returns a `long`, as the other deletes of many documents do.
- Applications cannot create a `MongoDBSearchResult` any more, so that it can get more properties.
- A `MongoDBMemoryScope` that leaves out the user, agent, tenant or application now matches only memories stored without
  one. It used to match everyone's, in deletes as well. Set `AnyUser`, `AnyAgent` or `AnyTenant` to reach them all.
- `MongoDBMemoryProvider` no longer stores or recalls system messages. Ones stored earlier are not shown but still take up
  places in a search, so delete them: `deleteMany({ role: "system" })`.
- An approximate vector search considers 20 candidates for each result by default, in Memory and RAG, and at least 100. It
  was 30 in all in Memory, and 10 for each result (at least 100) in RAG. With reranking, the results counted are those handed to the reranker.
  `MongoDBMemoryProviderOptions.NumCandidates` is now `int?`; `null` means this default.
- `MongoDBMemoryProvider.StoreAsync` ignores messages that context providers added to a run, so retrieved chunks passed by a direct
  caller are not stored as memories.
- `MongoDBAgentSessionStore` treats a logically expired session (its `expires_at` is not in the future) as absent
  before the TTL index deletes it, which can lag. `GetAsync` returns `null` for it; `CreateAsync` replaces it
  atomically (a compare-and-swap on the version read) with a new session whose version is the expired one's plus one,
  instead of throwing `MongoDBConcurrencyException`; and `SetAsync` with an expected version fails as if no session
  existed. `ListAsync` already hid such sessions. `SetAsync` without an expected version and `DeleteAsync` are
  unchanged. Expiry is judged by the store's clock (an `expires_at` equal to the current time is expired), which can
  differ from the server's clock that the TTL index uses.

### Removed

- `MongoDBAgentSessionStore.FrameworkSerializationVersion` and `MongoDBChatHistoryProvider.FrameworkSerializationVersion`, and the
  stored field `framework_version`.
- The runtime Agent Framework assembly-version check in
  `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` constructors; they no
  longer throw `MongoDBConfigurationException` for Agent Framework 1.17 or later.

### Known limitations

- Five sample scenarios from `docs/spec/samples.md`
  (`OnDemandRetrievalTool`, `WorkflowRetrieval`, `MemoryAndRAG`,
  `StructuredMetadataRetrieval`, standalone `MongoDBDocumentLoader`) are not
  yet implemented; see the
  [.NET samples inventory](../docs/development/release/dotnet-samples-inventory.md).

[0.1.0-preview.1]: https://github.com/mongodb/ms-agent-framework-mongodb/releases/tag/dotnet-v0.1.0-preview.1
