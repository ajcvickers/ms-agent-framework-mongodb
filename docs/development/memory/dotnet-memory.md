# .NET Memory implementation

> **Dated (2026-12-02):** this page describes the Agent Framework 1.13.0 floor, the `[1.13.0, 1.17.0)` range
> and the runtime version gate. Floors are now minimum-only on 1.28.0 and the gate was removed (L-021 to L-023 in
> the [decision log](../../worklog.md); [`dotnet/AGENTS.md`](../../../dotnet/AGENTS.md)). Kept as background.

This document describes implementation-map
[slice 3](../../spec/implementation-map.md), governed by the
[Memory specification](../../spec/features/memory.md), the
[interface contract](../../spec/interfaces.md), and ADR rationale
[0002](../../decisions/0002-separate-memory-history-rag-and-persistence.md),
[0010](../../decisions/0010-fail-open-only-at-agent-adapter-boundaries.md), and
[0015](../../decisions/0015-default-memory-persistence-to-fail-open.md).
The ADRs remain proposed and do not override the specification.

## Public boundary and ownership

`MongoDBMemoryProvider` in
`dotnet/src/MongoDB.AgentFramework/Memory/MongoDBMemoryProvider.cs` derives
from the restored `Microsoft.Agents.AI.AIContextProvider` 1.13.0 contract. Its
database, client, collection, and connection-string constructors perform no
server or embedding operation. `MongoDBMemoryScope` requires at least one
application, agent, or user identity and is immutable. The per-invocation
`MongoDBMemoryProvider.State` may use distinct search and storage scopes.

Injected resources and `IEmbeddingGenerator<string, Embedding<float>>` remain
caller-owned. The connection-string constructor alone creates an owned
`MongoClient`; `DisposeAsync()` closes it idempotently. Options are validated
and copied during construction so later caller mutation cannot change field
paths, limits, or index names.

Optional positive `RetrievalTimeout` and `PersistenceTimeout` values bound the
complete embedding/database operation. Deadline expiry raises
`MongoDBTimeoutException`; caller cancellation remains `OperationCanceledException`.

A search against a missing Vector Search index returns nothing, with no error (on Atlas Local 8.3.2 a search against an index that is still PENDING fails instead; on 9.0.9 it returns nothing). Set
`DiagnoseEmptySearch` (default `false`, added 2026-12-15) to have a search that returns no results list the configured
index once and log a warning if it is missing, not yet queryable, or failed. The empty result is still returned, the
index name is not logged, and a warning repeats only when the problem changes or returns after the index was seen
healthy or a search finds results. An index that reports `queryable: true` is healthy whatever its status, except one whose status is FAILED, which still warns "failed" (the status is checked first). It needs the privilege to list
search indexes and adds one `listSearchIndexes` call to each empty search; an inspection that fails is logged at debug
level (with the exception type and server code, never the index name) and never changes the result. The inspection runs
inside the retrieval deadline, so a hung inspection makes the search time out. It does not check an index's type or
definition: a READY index of the wrong type or definition is not reported; use `ValidateVectorSearchIndexAsync` for that.

## Data and control flow

`StoreAsync` accepts Agent Framework `ChatMessage` values, selects non-empty
user, assistant, and system text, and excludes provider-attributed messages.
It calls `GenerateAsync` once for the complete batch, validates count,
dimension, and finite values, then calls one unordered `InsertManyAsync`.
Cancellation reaches both boundaries.

The .NET physical BSON schema is lowercase:

```json
{
  "_id": "string",
  "role": "user",
  "message_id": "optional",
  "author_name": "optional",
  "application_id": "optional",
  "agent_id": "optional",
  "user_id": "optional",
  "session_id": "optional",
  "content": "text",
  "created_at": "UTC BSON date",
  "content_embedding": [0.0],
  "expires_at": "optional UTC BSON date"
}
```

Messages with framework IDs use SHA-256 of immutable scope and message ID.
Messages without IDs receive UUIDs retained only for failed attempts. Direct
calls keep retry state in the provider instance. Framework-hook calls advertise
`mongodb_memory_pending_batches` through `AIContextProvider.StateKeys` and use
the restored Agent Framework 1.13.0 `AgentSession.StateBag` public
`TryGetValue`, `SetValue`, and `TryRemoveValue` APIs. The JSON-native,
versioned state is:

```json
{
  "Version": 1,
  "Batches": {
    "<batch fingerprint>": {
      "Failed": [{"<message fingerprint>": "<memory UUID>"}],
      "InFlight": {
        "<attempt UUID>": {"<message fingerprint>": "<memory UUID>"}
      }
    }
  }
}
```

An invocation persists its in-flight IDs before insertion. Failure moves them
to `Failed`; retry claims one failed slot; confirmed success removes its slot.
A later identical successful batch therefore receives distinct IDs, while
concurrent attempts have separate attempt IDs. After session deserialization,
in-flight attempts unknown to the recreated provider are recovered as failed
attempts. Other `AgentSessionStateBag` keys remain untouched. Unknown versions
and malformed provider state fail with `MongoDBConfigurationException` and
explicit migration guidance rather than being discarded.

`SearchAsync` makes one embedding request and builds structured BSON for
MongoDB Vector Search. ANN uses `numCandidates`; ENN uses `exact: true`.
Application, agent, user, and session authorization fields are in
`$vectorSearch.filter`, before candidate and result limiting. Results preserve
the role, message identity, author, score, and origin session. The implementation
does not claim Python/.NET physical collection interoperability.

The restored `AIContextProvider.InvokingAsync` lifecycle combines current input
through the framework filter, calls `ProvideAIContextAsync`, and attributes the
returned messages. The provider supplies the configured untrusted-memory
instruction only when results exist. `InvokedAsync` calls
`StoreAIContextAsync`; the framework's input/output filters prevent recursively
storing provider context.

## Errors, lifecycle, and indexes

Direct store, search, deletion, listing, validation, and provisioning preserve
driver failures as inner exceptions in stable integration categories.
Cancellation and configuration/mapping/index failures are never suppressed.
At the framework boundary, operational retrieval and embedding failures return
empty additional context with content-free logging. Operational persistence
fails open by default; `PersistenceFailFast` propagates it.

`DeleteByIdAsync` combines `_id` with scope. `ClearSessionAsync` combines a
non-empty session with scope. `ClearUserAsync` requires user plus application
or agent. `ListAsync` returns content-free metadata with a maximum page size of
100 and `_id` keyset cursors. MongoDB deletion does not remove independent
backup, replica, application audit, or legal-retention copies.

No constructor, direct runtime API, or framework hook provisions an index.
`EnsureVectorSearchIndexAsync` explicitly creates the configured vector index
with all four filter paths and can poll for readiness. After creation, polling
tolerates both temporarily missing and building index observations. Deadline
expiry raises `MongoDBTimeoutException` with the last index state as its inner
exception; caller cancellation always propagates.
`ValidateVectorSearchIndexAsync` is read-only and checks path, dimensions,
similarity, filters, READY status, and queryability. Runtime roles need normal
collection read/write/delete privileges; index provisioning should use a
separately authorized principal.

## Verification

Public-seam tests are under
`dotnet/tests/MongoDB.AgentFramework.Tests/Memory/` (updated 2026-12-14). The
behavior tests run against Atlas Local (a container of `mongodb/mongodb-atlas-local:latest`, or the image `ATLAS_LOCAL_IMAGE` names, started once per test
process, or the deployment `MONGODB_URI` names), with no server double and no
skip; the Docker-free tests cover option and input validation, constructors and
lifecycle. The index-manager tests run on Atlas Local too. Faults a real server
can't be made to produce on demand (a lost reply, a hung call, a privilege
error, an index stuck BUILDING or FAILED) are injected with `FaultInjector`,
which forwards every call to a real collection. Embeddings use a small
recording generator. The contract test loads
`tests/fixtures/memory/scope-filters.json`. The runnable sample is
`dotnet/samples/MemoryQuickstart`.

Validated commands are recorded in the implementing change. Vector Search
behavior is validated on Atlas Local; a real Atlas deployment has not been
validated for Memory.
