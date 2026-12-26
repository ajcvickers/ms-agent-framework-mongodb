# .NET Workflow Checkpoint Store implementation

> **Dated (2026-12-02):** this page describes the Agent Framework 1.13.0 floor, the `[1.13.0, 1.17.0)` range
> and the runtime version gate. Floors are now minimum-only on 1.29.0 and the gate was removed (L-021 to L-023 in
> the [decision log](../../worklog.md); [`dotnet/AGENTS.md`](../../../dotnet/AGENTS.md)). Kept as background.

This guide describes implementation-map slice 18. The normative requirements
are [Workflow Checkpoint Store](../../spec/features/persistence.md) and
[interfaces](../../spec/interfaces.md). ADRs
[0009](../../decisions/0009-enforce-behavioral-not-physical-parity.md),
[0012](../../decisions/0012-include-session-and-checkpoint-stores.md), and
[0018](../../decisions/0018-version-gate-persistence-contracts.md) record
rationale without overriding those specifications.
[dotnet-checkpoint-contract-research.md](dotnet-checkpoint-contract-research.md)
records the primary-source verification behind the design decisions
summarized here.

## Public surface

`MongoDBCheckpointStore` in
`dotnet/src/MongoDB.AgentFramework/Persistence/MongoDBCheckpointStore.cs` is a
`sealed class : JsonCheckpointStore` -- a real, direct
derivation from the public
`Microsoft.Agents.AI.Workflows.Checkpointing.JsonCheckpointStore` extension
point, not a facade over an unrelated type. It implements all three required
abstract hooks (`CreateCheckpointAsync`, `RetrieveCheckpointAsync`,
`RetrieveIndexAsync`) and additionally exposes a richer, cancellable,
explicitly-identified public facade: `SaveCheckpointAsync`,
`LoadCheckpointAsync`, `GetLatestCheckpointAsync`, `ListCheckpointsAsync`,
`DeleteCheckpointAsync`, `EnsureIndexesAsync`, `ValidateIndexesAsync`. Both
surfaces delegate to the same internal storage core, so a checkpoint created
through the raw framework hook and one created through the explicit facade
observe identical idempotency, lineage, and version-gate behavior.
`MongoDBCheckpointStoreOptions` fixes the tenant (optional) and workflow
(required) authorization scope at construction, plus optional default TTL (`Retention`) and
retrieval/persistence deadlines.

The constructor takes an `IMongoDatabase`, the options and an optional
`ILoggerFactory`; `CollectionName` is an option
([ADR 0024](../../decisions/0024-create-everything-from-a-database-and-own-nothing.md)).
Construction neither contacts MongoDB nor creates indexes, and nothing is
disposable. The facade passes `CancellationToken` to the driver; the three raw
framework hooks cannot (see
[dotnet-checkpoint-contract-research.md](dotnet-checkpoint-contract-research.md)),
so they run with `CancellationToken.None` -- `CreateCheckpointAsync` still
applies the configured `PersistenceTimeout` internally (a linked deadline
token constructed from `CancellationToken.None`), so a hung write still fails
with `MongoDBTimeoutException` rather than blocking indefinitely, even though
the base contract gives it no external token to observe. Optional operation
deadlines raise `MongoDBTimeoutException`; caller cancellation on the facade
remains cancellation. Every non-cancellation driver failure from a public
save/load/list/delete/index call is wrapped in a stable
`MongoDBUnavailableException` (server unreachable or deadline passed),
`MongoDBCapabilityException`, `MongoDBConcurrencyException` or otherwise the base
`MongoDBAgentFrameworkException` (ADR 0027; never a raw
`MongoException`), always preserving the driver exception as
`InnerException`.

Workflow checkpoints are stored in a **separate collection and document
`doc_type` from Session Store's session documents** -- distinct persistence
concerns per the product-boundary requirement in
[ADR 0012](../../decisions/0012-include-session-and-checkpoint-stores.md);
this store never reads or writes a session document, and
`MongoDBAgentSessionStore` never reads or writes a checkpoint document, even
if a caller points both at the same underlying MongoDB collection (not
recommended, but not actively prevented -- the `doc_type` discriminator
namespaces documents so this is at least self-consistent if it happens).

## Lifecycle and data flow

Checkpoints are **immutable historical records**: once committed, a
checkpoint's payload and parent lineage never change on a retry.
`SaveCheckpointAsync` (and `CreateCheckpointAsync`, which delegates to the
same internal core) first performs a read-check against the identity scope
before opening a transaction, so a purely idempotent retry -- the common case
-- never opens a transaction or burns a sequence value:

- If no checkpoint with that identifier exists in scope, the store starts a
  MongoDB session (`collection.Database.Client.StartSessionAsync`) and runs
  `IClientSessionHandle.WithTransactionAsync` (majority write concern) so
  sequence allocation and the checkpoint insert commit atomically together: a
  new sequence is allocated (`FindOneAndUpdateAsync` with `$inc` on a
  per-session counter pseudo-document, upserted, inside the transaction) and
  the checkpoint document is inserted inside the same transaction. Two
  concurrent first-writers for the same session genuinely serialize on the
  shared sequence-counter document's write conflict; the driver's own
  `WithTransactionAsync` retry loop (per official MongoDB driver guidance for
  `TransientTransactionError`/`UnknownTransactionCommitResult`, bounded by the
  configured deadline and cancelable) handles the losing side, so no two
  checkpoints ever observe the same sequence and a retried transaction never
  double-allocates.
- If a checkpoint with that identifier already exists in scope with
  byte-identical payload and identical parent lineage, the call converges
  and returns the already-stored record unchanged -- it does not extend,
  touch, or re-derive `expires_at`, since checkpoints are immutable and a
  converging retry must never be expected to change a previously committed
  expiry.
- If a checkpoint with that identifier already exists in scope with a
  *different* payload or a *different* parent, the call throws
  `MongoDBConcurrencyException` -- a real conflict against an immutable
  record is never silently overwritten.
- A genuine race between two concurrent first-writers for the same
  identifier that the pre-check did not observe is resolved the same way via
  the transaction's insert-time duplicate-key exception: the losing writer
  re-fetches the winner's document and applies the same converge-or-conflict
  comparison, without having burned a sequence value (the whole allocation
  and insert aborted together in one transaction).
- If the colliding/raced document has another `schema_version`, the call
  throws, as described below, and never compares content.
- This design requires a deployment that supports multi-document
  transactions (a replica set, sharded cluster, or `mongos`). A standalone
  `mongod` rejects transaction usage either client-side, with the driver's
  `NotSupportedException` ("Standalone servers do not support transactions")
  once the topology is known, or with a server error (code 20, "Transaction
  numbers..."); the shared `MongoDBTransactionSupport` helper recognizes both
  (R-051) and the store throws `MongoDBCapabilityException` rather than
  silently claiming an ordering guarantee the deployment cannot provide, and
  no checkpoint is written.
- **Cancellation (R-053).** A save cancelled or timed out while its transaction is open would otherwise leave the
  transaction (and its counter write) open on the server for 60 to 90 s, because the driver ends it client-side without
  telling the server; a later save to that session from a client with its own session pool, and `dropDatabase`, wait for it. The store aborts the transaction
  with its own short deadline and, as a backstop for a command still in flight, marks the session dirty and sends
  `killSessions` for it. It is the same mechanism as the Chat History provider's (`MongoDBTransactionSupport`), with the
  same limits: `killSessions` is not available on Atlas M0 and Flex or to Stable API strict clients (the awaited abort
  covers those), and the cancellation reaches the caller up to about 5 s later than the cancel when the network is stalled.
  See [Chat History](../history/dotnet-history.md) for details.

Monotonic `sequence` allocation is independent of wall-clock timestamps:
`GetLatestCheckpointAsync` and `RetrieveIndexAsync`'s ordering are always
driven by `sequence`, never by `created_at`, so concurrent saves that commit
in a different order than they were allocated (or whose clocks are skewed)
still produce a stable, correct commit order. Because sequence allocation and
the checkpoint write commit atomically in one transaction, `sequence`
represents genuine committed order under cross-process concurrency, not
merely allocation order.

- **`LoadCheckpointAsync`** returns `null` when absent (a non-throwing,
  facade-level not-found convention).
- **`RetrieveCheckpointAsync`** (the raw framework hook) throws
  `KeyNotFoundException` when absent -- a deliberately different convention
  from `LoadCheckpointAsync`, chosen because `ICheckpointManager`'s XML
  documentation for the equivalent lookup explicitly documents
  `KeyNotFoundException`, even though every other MongoDB.AgentFramework
  not-found convention in this repository is a custom typed exception or a
  nullable return. Callers must not conflate the two surfaces' not-found
  behavior.
- **`RetrieveIndexAsync`** internally pages through `ListCheckpointsAsync` in
  bounded batches of 1,000 to build the full, unbounded index the base
  contract requires, applying `withParent` filtering client-side (branch
  lineage) after retrieval, since a full scan across all pages is already
  required for framework contract correctness.
- **`DeleteCheckpointAsync`** without a matching document is an idempotent
  no-op (`false`). Deleting a checkpoint that is another checkpoint's lineage
  parent leaves a lineage gap; this is documented, not prevented -- the store
  does not attempt cascading delete or lineage repair.
- **`ListCheckpointsAsync`** returns metadata-only summaries (no payload) in
  ascending `sequence` order, bounded per call, with an opaque
  scoped and versioned continuation token for the next page.
  The listing queries (this method, `RetrieveIndexAsync` and its max-sequence
  lookup) project the payload out on the server, so a listing no longer
  transfers or decodes payloads (the server still reads each document). Of the
  read APIs, only `GetLatestCheckpointAsync`, `LoadCheckpointAsync` and
  `RetrieveCheckpointAsync` return it; a save that converges on an existing
  checkpoint also reads it.

Authorization scope (`tenant_id` + `workflow_id`, and `session_id` within
that scope) is applied to every query **before** any sort, limit, or delete
is executed -- there is no code path that sorts, limits, or deletes across
scopes and filters authorization afterward.

A checkpoint of another `schema_version` is not read: loading, listing or
saving over it throws `MongoDBMappingException`, which names both versions,
and changes nothing. `DeleteCheckpointAsync` works on any version. See
[the rule](../../decisions/0023-give-stored-ids-and-versions-one-rule.md) and
[what to do](dotnet-checkpoint-store-migration.md).

The complete framework-produced checkpoint JSON is stored as a document that
can be read and queried, or as its JSON text when a document could not give
the same JSON back or would not fit. A payload that is not a JSON object is
always text. The rules are Chat History's: see
[Chat History](../history/dotnet-history.md) (R-052, L-104). Unusual numeric
literals (values beyond `double` precision, decimals with trailing zeros)
survive a round trip exactly. Whitespace and the choice of escapes in the
JSON are not kept. A payload nested more than 1,000 levels deep is rejected
when it is saved.

## Schema and indexes

Representative checkpoint document:

```json
{
  "_id": "SHA-256 hash of the length-prefixed binary framing of (\"checkpoint\", scope discriminator, session id, checkpoint id)",
  "doc_type": "checkpoint",
  "schema_version": 2,
  "tenant_id": null,
  "workflow_id": "workflow-42",
  "session_id": "run-7",
  "checkpoint_id": "3e9d...af1",
  "parent_checkpoint_id": "root-checkpoint-id",
  "sequence": 4,
  "created_at": "UTC BSON date",
  "expires_at": "optional UTC BSON date",
  "checkpoint": { "the framework's checkpoint JSON": "as a document, or a string of JSON text" }
}
```

A second, internal document shape backs atomic sequence allocation and is
excluded from every checkpoint query via the `doc_type` discriminator:

```json
{
  "_id": "SHA-256 hash of the length-prefixed binary framing of (\"sequence_counter\", scope discriminator, session id)",
  "doc_type": "sequence_counter",
  "tenant_id": null,
  "workflow_id": "workflow-42",
  "session_id": "run-7",
  "sequence_value": 4
}
```

Every document identifier (`_id` above), the internal scope discriminator,
and the continuation token are built by framing each component as a
big-endian 4-byte UTF-8 length followed by its exact UTF-8 bytes -- never by
joining components with a text delimiter -- before hashing or encoding.
Session, checkpoint, and parent-checkpoint identifiers are arbitrary
caller-controlled opaque strings that may contain any character, including
one this store might otherwise have chosen as a delimiter (for example a
literal `|`); length-prefixed binary framing is unambiguous and injective
regardless of component content, so two logically distinct identity tuples
can never collide onto the same document ID, scope discriminator, or token the way delimiter-joined text could.

`EnsureIndexesAsync` explicitly creates three regular/TTL indexes:

- `checkpoint_identity_lookup`: unique index on
  `tenant_id, workflow_id, session_id, checkpoint_id`, partial-filtered to
  `doc_type: "checkpoint"` so the sequence-counter pseudo-documents are never
  indexed by it.
- `checkpoint_sequence_lookup`: non-unique index on
  `tenant_id, workflow_id, session_id, sequence`, backing
  `GetLatestCheckpointAsync` and paginated `ListCheckpointsAsync`, partial-filtered
  the same way (`doc_type: "checkpoint"`).
- `checkpoint_expiration_ttl`: TTL index on `expires_at`
  (`expireAfter = TimeSpan.Zero`), partial-filtered to documents that satisfy
  **both** `doc_type: "checkpoint"` **and** `expires_at: {$type: "date"}`
  together -- the `doc_type` condition ensures this TTL index can never reap a
  sequence-counter pseudo-document (which has no `expires_at` field at all,
  even if it shared this collection with unrelated document types in the
  future), and the `$type: "date"` condition ensures a checkpoint written
  with no expiration (`expires_at` is `BsonNull`, a valid "never expires"
  sentinel) is never mistaken for an expiration date.

`ValidateIndexesAsync` checks exact key order, unique flags, **and** an exact
`partialFilterExpression` match (both conditions on the TTL index, not just
one), and TTL expiry, without mutating MongoDB -- an index that lacks the
required `doc_type` isolation (for example a hand-created or legacy index)
fails validation with `MongoDBIndexMismatchException` rather than being
silently accepted. Neither index is ever created implicitly by construction,
saves, or retrieval; provisioning is always an explicit, separate call.
Runtime privileges are find, insert, scoped delete, and update/`findAndModify`
(the latter required by `AllocateSequenceAsync`'s `FindOneAndUpdateAsync` with
`$inc` against the per-session sequence-counter document, upserted inside the
same transaction as the checkpoint insert), plus transaction usage (a replica
set, sharded cluster, or `mongos` deployment); provisioning additionally needs
index-management privileges.

Continuation tokens are Base64Url of length-prefixed binary (`[1-byte format
version][length-prefixed scope discriminator][length-prefixed session id]
[8-byte big-endian last sequence]`). A token of another version, scope
(tenant/workflow) or session, or one that does not have exactly this form,
throws `ArgumentException`.

Tokens are not signed (since 2026-12-25, L-113). A token only says where a page
ended. The query is limited to the store's scope and to the session that the
caller passes, so someone who changes the sequence in a token can only start the
same list elsewhere, which they could also do by listing from the beginning. A
token holds the session id in readable form, and a hash of the scope.

The .NET payload is not claimed physically interoperable with Python;
Workflow Checkpoint Store parity there is tracked separately in the
[implementation map](../../spec/implementation-map.md). Observable behavior
(authorization scoping, idempotency/conflict semantics, lineage, TTL) is the
shared contract, not the on-disk `checkpoint` payload shape, which is
inherently .NET-framework-serializer-defined.

### Document size

`SaveCheckpointAsync` measures the checkpoint document before the converge read and before the transaction, and rejects one over
MongoDB's 16 MiB limit with `MongoDBPersistenceException`: no read, no transaction and no sequence counter document is touched
(R-049, L-081). The message names the size and the limit, never the content.

## Verification and operations

Offline public-seam tests under
`dotnet/tests/MongoDB.AgentFramework.Tests/Persistence` cover
lossless payload round-trips (including unusual numeric literals), idempotent
same-checkpoint-ID-and-payload convergence without a new sequence, conflict on
a different payload or a different parent, tenant/workflow scope isolation,
sequence monotonicity independent of timestamp ordering, `GetLatestCheckpointAsync`
correctness, bounded pagination with stable ordering across pages, rejection of
malformed tokens and of tokens of another scope or session, idempotent delete, load-absent
returning `null`, `RetrieveCheckpointAsync` throwing `KeyNotFoundException` on
absent, incompatible-schema-version rejection (read-only, before any
mutation), branched lineage (multiple children of the same parent, retrieved
via `RetrieveIndexAsync(sessionId, withParent:)`), default/explicit/absent
TTL, index provisioning/validation, and cancellation propagation. A dedicated test builds a **real**
`Microsoft.Agents.AI.Workflows.CheckpointManager` over
`MongoDBCheckpointStore` via the public `CheckpointManager.CreateJson` factory
and exercises `CreateCheckpointAsync`/`RetrieveIndexAsync`/
`RetrieveCheckpointAsync` through the actual framework surface, including a
simulated pending-approval branch point and a resume-at-latest-checkpoint
scenario. The credential-gated `integration-persistence` test uses an
`af_persistence_dotnet_test_` collection and targeted `finally` cleanup,
proving exact round-trip, tenant isolation, retry convergence after a real
elapsed delay, pagination, and lineage against a live MongoDB deployment.

Additional fake-driver tests specifically prove each hardened behavior:

- **Deterministic concurrent-writer ordering**: two concurrent
  `SaveCheckpointAsync` calls are interleaved via a fake transaction gate that
  signals the exact moment each writer is about to contend for the lock
  (no `Thread.Sleep`/timing-based flakiness); the writer that commits second
  observes the next sequence and is listed after the first, proving
  `sequence` reflects committed order, not call order. A companion test
  asserts `MongoDBCapabilityException` (with the driver's transaction-code-20
  error preserved as `InnerException`, and no document written) when the
  simulated deployment does not support transactions. The credential-gated
  `ConcurrentSaveCheckpointAsyncCallsAgainstARealDeploymentAllocateGaplessDistinctSequences`
  integration test proves 10 real concurrent writers against a live
  deployment allocate a gapless, duplicate-free `{1..10}` sequence set.
- **Delimiter-collision safety**: identifiers constructed so a naive
  delimiter-joined hash would collide (for example a session id containing a
  literal `|` combined with different splits of the same total string) are
  proven to produce distinct document identities and distinct, correctly
  isolated lineage results.
- **TTL/index isolation**: `EnsureIndexesAsync` is asserted to render the
  exact `partialFilterExpression` BSON for all three indexes (including the
  combined `doc_type` + `expires_at` date-type TTL condition), and
  `ValidateIndexesAsync` is proven to reject a simulated legacy index that is
  missing the `doc_type` isolation condition, for both the TTL index and a
  regular index, with `MongoDBIndexMismatchException`.
- **Continuation tokens**: tokens are proven to work in every store with the
  same scope, to be refused by one of another scope and for another session, and
  a changed sequence is proven to stay inside the caller's own list.
- **Exception wrapping**: a generic (non-duplicate-key, non-transaction,
  non-cancellation) simulated driver failure injected into save, load, list,
  get-latest, and delete is proven to surface as the stable
  package's own exception with the
  original `MongoException` preserved as `InnerException`, never an
  unwrapped driver exception.
- **`CreateCheckpointAsync` timeout without a caller token**: a simulated
  hung driver call is proven to still be bounded by the configured
  `PersistenceTimeout`/`RetrievalTimeout` and to fail with
  `MongoDBTimeoutException`, even though the raw framework hook receives no
  external `CancellationToken` to observe.

Run:

```powershell
dotnet test dotnet\MongoDB.AgentFramework.slnx
dotnet run --project dotnet\samples\WorkflowCheckpointResumeQuickstart\WorkflowCheckpointResumeQuickstart.csproj
```

The sample requires `MONGODB_URI` and `MONGODB_DATABASE`; optional Workflow Checkpoint Store variables are documented in
`dotnet/README.md`. Logs and exceptions do not expose checkpoint payload
content, connection strings, or scope values. MongoDB TLS, network controls, encryption at rest, and least privilege
remain deployment responsibilities.
