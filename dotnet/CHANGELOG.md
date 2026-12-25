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

- `MongoDBSessionIdentity`: the session, user and tenant of a conversation, set once with `session.SetMongoDBIdentity(...)`
  and read by Chat History and Memory, so one agent with one set of providers serves every user. The Session Store sets it
  on the sessions it returns. A run without one fails. It replaces `SessionId` and `TenantId` on
  `MongoDBChatHistoryProviderOptions`, `UserId` and `TenantId` on `MongoDBAgentSessionStoreOptions`, the session ids that
  methods took, and the state factory that `MongoDBMemoryProvider` constructors took (now
  `MongoDBMemoryProviderOptions.StateFactory`, for scopes other than the default ones). An existing database needs its
  indexes updated: Memory's has a new filter field, `tenant_id` (use `MongoDBMemoryIndexManager.UpdateIndexAsync`, or drop and
  create the index; the `Ensure*` methods report the old one as a mismatch), and the Session Store has a new index
  (`EnsureIndexesAsync` creates it).
- `MongoDBMemoryProvider` (`AIContextProvider`) and `MongoDBMemoryIndexManager`
  for scoped semantic conversation recall over MongoDB Vector Search.
  `MongoDBMemoryProviderOptions.DiagnoseEmptySearch` (default off) logs a warning when a search that returns nothing
  finds the Vector Search index missing, not yet queryable or failed; it adds one `listSearchIndexes` call to such searches.
  Recalled memories reach the model as one user message that starts with `ContextPrompt` and lists each memory with its
  date and original role, instead of as separate messages with their original roles. Memories of the current
  conversation (the session of the storage scope) are left out unless `MongoDBMemoryProviderOptions.IncludeCurrentSession`
  is set. `SearchInputMessageFilter`, `StorageInputRequestMessageFilter` and `StorageInputResponseMessageFilter` choose which
  messages are searched for and stored, for example only what the user said.
  When MongoDB can't be reached, Memory and RAG (every search mode) now report it as `MongoDBRetrievalException` or
  `MongoDBPersistenceException` instead of the driver's `TimeoutException`, so an agent run goes on without recalled or
  retrieved context instead of failing. A message too big for one document is a `MongoDBPersistenceException`.
  The index management and `Validate*` methods report it as the new `MongoDBConnectionException`, no longer as the
  driver's `TimeoutException` or as a missing capability.
  The Memory and RAG `Ensure*` index methods create the collection when it does not exist yet, so they work on a new
  database; the create-only methods do not.
- `MongoDBMemoryProvider.EnsureIndexesAsync` and `ValidateIndexesAsync`, for the ordinary indexes of the Memory collection.
  Call the first: until now nothing created the TTL index, so `Retention` never deleted anything.
- `MongoDBMemoryProviderOptions.MinScore` leaves memories that are not close enough out of an agent's context, and each
  recalled entry carries its score as `_memory_score`.
- `MongoDBMemoryScope.AnyUser`, `AnyAgent` and `AnyTenant` (see Changed).
- `MongoDBRAGProviderOptions.DiagnoseEmptySearch` (default off) does the same for RAG: a search that returns nothing
  inspects the index or indexes its mode queries (vector, search, or both for hybrid) and logs a warning for one that is
  missing, not yet queryable or failed; it adds one `listSearchIndexes` call per inspected index to such searches.
- `MongoDBChatHistoryProvider` (`ChatHistoryProvider`) for lossless, ordered
  exact chat-history replay. Saving and clearing use transactions, so it needs a
  replica set or sharded cluster: **a plain standalone `mongod` fails every save and
  clear with `MongoDBCapabilityException`** (loading still works). A very large session
  is cleared in batches, so a clear that fails part way is finished by running it again.
  A driver `TimeoutException` (no server could be selected) from History surfaces as
  `MongoDBPersistenceException` or `MongoDBRetrievalException`.
- `MongoDBRAGProvider` (VectorAnn/ENN, FullText, HybridRrf), typed
  `MongoDBRAGFilter`, and
  `MongoDBRAGIndexManager` for read-only authoritative knowledge retrieval.
- `MongoDBAgentSessionStore` lists a user's most recently saved sessions first.
- `MongoDBAgentSessionStore`, an Agent Framework `AgentSessionStore` that the framework's web hosts can use, with methods of its
  own for versions, expiration and listing. A host's isolation key becomes the session's user, so Chat History and Memory
  know it; `MongoDBAgentSessionStoreOptions.MapSessionKey` reads a key differently. When two requests continue the same
  session, the second save fails with `MongoDBConcurrencyException`. See
  [Session Store](../dotnet/README.md#session-store). On the store's main read
  and write paths a driver `TimeoutException` surfaces as
  `MongoDBPersistenceException` or `MongoDBRetrievalException`. An exception thrown by the
  agent's own `DeserializeSessionAsync` is not wrapped: `GetAsync` lets it reach the caller as thrown.
  The reads that check for an existing session after a conflicting write go to the primary.
- `MongoDBCheckpointStore` -- a real `JsonCheckpointStore` implementation for
  resumable Agent Framework workflow checkpoint state and lineage. Its save uses a
  transaction (replica set or sharded cluster; the driver's client-side standalone
  error is reported as `MongoDBCapabilityException`), pins read concern, read
  preference and write concern for it, and a driver `TimeoutException` surfaces as
  `MongoDBPersistenceException` or `MongoDBRetrievalException`. A save that is cancelled or times out ends its
  server transaction (it can return up to about 5 s late on a stalled link).
- Documented the expected `InvalidOperationException` ("Only ConversationId or ChatHistoryProvider may be used")
  raised by MAF's `ChatClientAgent` when a service-managed-history chat client (the OpenAI/Azure OpenAI Responses
  client with stored output, OpenAI Conversations, Foundry agents) is combined with `MongoDBChatHistoryProvider`,
  with the three resolutions (disable stored output, drop the provider, or set
  `ChatClientAgentOptions.ThrowOnChatHistoryProviderConflict = false`). See the
  [.NET Chat History developer guide](../docs/development/history/dotnet-history.md).
- Native reranking for `MongoDBRAGProvider`: `MongoDBRAGProviderOptions.EnableReranking`,
  `RerankModel` (default `rerank-2.5`), and `RerankCandidateCount` append MongoDB's native `$rerank` stage
  (Atlas Native Reranking, GA on MongoDB Atlas with MongoDB 9.0+; requires Native Reranking enabled in Project
  Settings) after VectorAnn, FullText, and HybridRrf retrieval. `MongoDBRAGResult.RerankScore` surfaces the
  rerank score, and `ScoreDetails` carries `{ retrievalScore, rerankScore, rerankModel }`.
  `ValidateRerankCapabilityAsync` fails fast with a clear capability error on unsupported deployments (server
  older than 9.0, self-managed/Atlas Local, or the feature disabled), as does a recognized server rejection of
  `$rerank` at retrieval time. VectorEnn is excluded (exact search cannot over-fetch a rerank candidate pool).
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

- The `Ensure*` methods of `MongoDBMemoryIndexManager` and `MongoDBRAGIndexManager` never change an existing index. One that
  does not match is a `MongoDBIndexMismatchException` that says what differs; call an `Update*` method to replace it. They
  used to replace its whole definition, with any analyzer or fields of its own.
- When `MaxMessages`, `MaxAge` or expiry cuts a conversation, `MongoDBChatHistoryProvider` no longer returns a start that
  a model service may refuse: a tool result without its call, or a confirmation without its request.
- An embedding model that times out no longer fails the agent run as a cancellation: it is a `MongoDBEmbeddingException`.
- Memory and RAG leave out a stored document they cannot read, with a warning, instead of failing the search. A search that
  finds nothing else still throws `MongoDBMappingException`. RAG accepts ids of any type but null, `Guid` included.
- Memory does not recall expired memories, and its warnings about a failed recall or save name the cause.
- Of a very long text, `MongoDBRAGProvider.CreateTextSearchProvider` searches for the last 4,000 characters.
- Hybrid searches keep working while one of their indexes is being rebuilt.

- Target frameworks are now `net11.0`, `net10.0`, `net8.0` and `net472`; the
  `net9.0` target is dropped (.NET 9 is out of support). Apps on .NET 9 use
  the `net8.0` build.
- The assembly is now strong-named with the MongoDB C# driver's checked-in key
  (`MongoDB.Driver.snk`), giving it public key token `94992a530f44e321` — the
  same identity as `MongoDB.Driver`. The key must never change once published:
  that changes the assembly identity and breaks compiled consumers.
- Dependencies are now minimums with no upper bound: Microsoft Agent Framework
  (`Microsoft.Agents.AI`, `Microsoft.Agents.AI.Abstractions`, `Microsoft.Agents.AI.Workflows`) 1.28.0,
  `Microsoft.Extensions.AI.Abstractions` 10.11.0,
  `Microsoft.Extensions.Logging.Abstractions` 10.0.13, `MongoDB.Driver`
  3.14.1 and `System.Text.Json` 10.0.16 (declared for `net8.0`, which is new,
  and `net472`; on `net10.0` and later it is part of the runtime, so the floor
  cannot protect those apps: they need the 10.0.16 or 11.0.1 runtime for
  GHSA-jhxf-6qff-p2jg). Previously Agent Framework was capped below 1.17.0.
- `MongoDBRAGProvider.CreateTextSearchProvider` replaces `MongoDBRAGContextProvider` and its options. It creates Agent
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
  as text, is stored as its JSON text in the same field. The schema versions are 5 (History), 2 (sessions) and 2
  (checkpoints); documents from earlier builds, which held the JSON as BSON Binary, are rejected when read. Stop old writers
  before upgrading.
- `MongoDBChatHistoryProvider`, `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` reject a document over MongoDB's 16 MiB
  limit with `MongoDBPersistenceException`, before anything is sent, instead of a raw driver `FormatException` (or, for
  `SetAsync`, a generic persistence error wrapping the server's refusal). Sizes are serialized document bytes, not characters; the message never contains the content.
- `MongoDBChatHistoryProvider` identifies a message by its id and its content (`stable_message_id` is `<MessageId>#<SHA-256 of
  the payload>`), so a message id re-emitted with different content is stored as a new message instead of
  failing the batch. This fixes tool approval (`ApprovalRequiredAIFunction`) with the default per-run persistence, which broke
  the session. A retry of an identical batch is still a no-op. Limitations: the same id and content emitted again after
  other content is skipped as a retry only when the whole batch is already stored, and otherwise fails as partly stored; a
  retry whose serialized bytes differ (for example across serializer or package versions) is stored again, or fails as
  partly stored when only some messages differ. Schema version 3 documents are rejected when read: clear the session with
  `ClearMessagesAsync`.
- `MongoDBChatHistoryProvider` identifies a message without a `MessageId` by a lineage and a position reserved in the session's
  retry state (`~pos:<lineage>:<position>`) instead of a random GUID, so a batch with an unknown commit outcome that is retried
  from the same or an older restored session state is stored once, while a genuine repeat is still stored; the restored state
  must already carry the lineage, so a state persisted before the session's first id-less save starts a new lineage (limitation
  below). A serialized session now carries the lineage and position after an id-less save. The retry state is version 3: a stored
  version 2 is rejected (clear `mongodb_history_pending_batches`). Limitations: a process with no persisted state starts a new
  lineage and stores a replayed batch again (the direct `SaveMessagesAsync` API keeps in-process retry safety only); two
  processes restoring the same state and saving the same content store one message. A restored older or forked state whose
  batch has different content from the rows at its positions starts a new lineage and appends the batch (a message it shares
  with them is stored again) instead of failing; identical content stays idempotent.
- `MongoDBAgentSessionStore.ListAsync` filters on the scope discriminator, so it uses an index instead of
  scanning the collection.
- `MongoDBChatHistoryProvider.ClearMessagesAsync` no longer deletes the `_kind: "reservation"` documents that pre-release builds wrote
  before saves used transactions: deleting them scanned the whole collection on every clear. Reads and indexes ignore them; delete
  them by hand if you want the space back.
- A `MongoDBMemoryScope` that leaves out the user, agent, tenant or application now matches only memories stored without
  one. It used to match everyone's, in deletes as well. Set `AnyUser`, `AnyAgent` or `AnyTenant` to reach them all.
- `MongoDBMemoryProvider` no longer stores or recalls system messages. Ones stored earlier are not shown but still take up
  places in a search, so delete them: `deleteMany({ role: "system" })`.
- An approximate vector search considers 20 candidates for each result by default, in Memory and RAG, and at least 100. It
  was 30 in all in Memory, and 10 for each result (at least 100) in RAG. With reranking, the results counted are those handed to the reranker.
  `MongoDBMemoryProviderOptions.NumCandidates` is now `int?`; `null` means this default.
- `MongoDBMemoryProvider` and `MongoDBChatHistoryProvider` keep the ids of the 1,000 most recent failed direct saves instead
  of all of them.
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

- The runtime Agent Framework assembly-version check in
  `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` constructors; they no
  longer throw `MongoDBConfigurationException` for Agent Framework 1.17 or later.

### Known limitations

- Five sample scenarios from `docs/spec/samples.md`
  (`OnDemandRetrievalTool`, `WorkflowRetrieval`, `MemoryAndRAG`,
  `StructuredMetadataRetrieval`, standalone `MongoDBDocumentLoader`) are not
  yet implemented; see the
  [.NET samples inventory](../docs/development/release/dotnet-samples-inventory.md).

[0.1.0-preview.1]: https://github.com/mongodb/mongo-maf-provider/releases/tag/dotnet-v0.1.0-preview.1
