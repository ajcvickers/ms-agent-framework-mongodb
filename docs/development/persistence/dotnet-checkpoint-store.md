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

`MongoDBCheckpointStore` in `dotnet/src/MongoDB.AgentFramework/Persistence/MongoDBCheckpointStore.cs` is a
`sealed class : JsonCheckpointStore`. Its public API is the framework's three methods (`CreateCheckpointAsync`,
`RetrieveCheckpointAsync`, `RetrieveIndexAsync`), `DeleteCheckpointsAsync(sessionId)`, `DeleteAllCheckpointsAsync`, `ForUser`, `EnsureIndexesAsync` and
`ValidateIndexesAsync` ([ADR 0028](../../decisions/0028-the-checkpoint-store-is-the-frameworks-contract.md)).
`MongoDBCheckpointStoreOptions` fixes the tenant (optional) and workflow (required) authorization scope at construction,
plus optional default TTL (`Retention`) and retrieval/persistence deadlines (one minute by default). A hosted workflow resumes
from the checkpoint its session names, the latest, so `Retention` must outlast the session (R-139).

The constructor takes an `IMongoDatabase`, the options and an optional `ILoggerFactory`; `CollectionName` is an option
([ADR 0024](../../decisions/0024-create-everything-from-a-database-and-own-nothing.md)). Construction neither contacts
MongoDB nor creates indexes, and nothing is disposable. The framework's methods take no `CancellationToken`, so the
configured timeouts are what bounds them. A passed deadline or unreachable server is `MongoDBUnavailableException`; other
driver failures are wrapped with the driver exception as `InnerException` (ADR 0027).

Workflow checkpoints are stored in a **separate collection and document
`_kind` from Session Store's session documents** -- distinct persistence
concerns per the product-boundary requirement in
[ADR 0012](../../decisions/0012-include-session-and-checkpoint-stores.md);
this store never reads or writes a session document, and
`MongoDBAgentSessionStore` never reads or writes a checkpoint document, even
if a caller points both at the same underlying MongoDB collection (not
recommended, but not actively prevented -- the `_kind` discriminator
namespaces documents so this is at least self-consistent if it happens).

## Lifecycle and data flow

A checkpoint is written once and never changed. `CreateCheckpointAsync` allocates its ID and, in one transaction
(majority write concern), increments the session's counter document and inserts the checkpoint. Concurrent writers to a
session conflict on the counter and the driver's `WithTransactionAsync` retries the loser, so sequences reflect committed
order. A standalone server can't do this: the store throws `MongoDBCapabilityException` and writes nothing (R-051).

**Cancellation (R-053).** A save that times out while its transaction is open would otherwise leave the transaction open
on the server for 60 to 90 s. The store aborts it with its own short deadline and, as a backstop, marks the session dirty
and sends `killSessions` for it, as the Chat History provider does, with the same limits
([Chat History](../history/dotnet-history.md)).

- `RetrieveCheckpointAsync` throws `KeyNotFoundException` when the checkpoint is absent, as `ICheckpointManager`
  documents.
- `RetrieveIndexAsync` returns a session's checkpoints in `sequence` order, never by timestamp. It reads in batches of
  1,000 up to the sequence that was highest when it started, and leaves the payloads on the server.
- `DeleteCheckpointsAsync` deletes the session's checkpoints of any schema version and returns how many. It keeps the
  counter document, so later checkpoints are still numbered after the deleted ones. It is not atomic with a running save.
- `DeleteAllCheckpointsAsync`, on a view that `ForUser` made, deletes the user's checkpoints in every session of the
  store's workflow, and their counter documents, which name the user. It is not atomic with a running save.

Authorization scope (`tenant_id` + `workflow_id`, and `session_id` within
that scope) is applied to every query **before** any sort, limit, or delete
is executed -- there is no code path that sorts, limits, or deletes across
scopes and filters authorization afterward.

A store belongs to no user. `store.ForUser(userId, tenantId)` returns the same store as one user sees it, to make the
`CheckpointManager` of that user's runs with ([ADR 0030](../../decisions/0030-give-a-checkpoint-store-a-view-per-user.md)).
A view's documents carry a `user_id`, and its ids come from a scope discriminator that includes the user. Its queries ask
for that `user_id`, and the store's own for none, so neither reaches the other, and deleting a session's checkpoints
deletes only the ones of the store or view it is called on. `tenantId` left out means the options' tenant; a store that has a
tenant takes no other. A view shares the store's connection and first-use index check, and is cheap to make for each run.

A checkpoint of another `schema_version` is not read: loading or listing it throws `MongoDBMappingException`, which names
both versions. `DeleteCheckpointsAsync` removes it. See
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

Set `ApplicationId` when applications share a database. It is stored as `application_id` and enters the scope hash only
when set, so a store without one reads and writes as it did (L-154).

Representative checkpoint document:

```json
{
  "_id": "SHA-256 hash of the length-prefixed binary framing of (\"checkpoint\", scope discriminator, session id, checkpoint id)",
  "_kind": "checkpoint",
  "schema_version": 3,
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
excluded from every checkpoint query via the `_kind` discriminator:

```json
{
  "_id": "SHA-256 hash of the length-prefixed binary framing of (\"sequence_counter\", scope discriminator, session id)",
  "_kind": "sequence",
  "tenant_id": null,
  "workflow_id": "workflow-42",
  "session_id": "run-7",
  "sequence": 4
}
```

Every document identifier (`_id` above) and the internal scope discriminator
are built by framing each component as a
big-endian 4-byte UTF-8 length followed by its exact UTF-8 bytes -- never by
joining components with a text delimiter -- before hashing or encoding.
Session, checkpoint, and parent-checkpoint identifiers are arbitrary
caller-controlled opaque strings that may contain any character, including
one this store might otherwise have chosen as a delimiter (for example a
literal `|`); length-prefixed binary framing is unambiguous and injective
regardless of component content, so two logically distinct identity tuples
can never collide onto the same document ID or scope discriminator the way delimiter-joined text could.

`EnsureIndexesAsync` explicitly creates four regular/TTL indexes:

- `checkpoint_identity_lookup`: unique index on
  `tenant_id, workflow_id, session_id, checkpoint_id`, partial-filtered to
  `_kind: "checkpoint"` so the sequence-counter pseudo-documents are never
  indexed by it.
- `checkpoint_sequence_lookup`: non-unique index on
  `tenant_id, workflow_id, session_id, sequence`, backing
  `RetrieveIndexAsync`, partial-filtered
  the same way (`_kind: "checkpoint"`).
- `checkpoint_user_lookup`: non-unique index on `tenant_id, workflow_id, user_id`,
  partial-filtered to `user_id: {$type: "string"}`, so it holds only the
  checkpoints and counters of users' views. It backs `DeleteAllCheckpointsAsync`.
- `checkpoint_expiration_ttl`: TTL index on `expires_at`
  (`expireAfter = TimeSpan.Zero`), partial-filtered to documents that satisfy
  **both** `_kind: "checkpoint"` **and** `expires_at: {$type: "date"}`
  together -- the `_kind` condition ensures this TTL index can never reap a
  sequence-counter pseudo-document (which has no `expires_at` field at all,
  even if it shared this collection with unrelated document types in the
  future), and the `$type: "date"` condition ensures a checkpoint written
  with no expiration (`expires_at` is `BsonNull`, a valid "never expires"
  sentinel) is never mistaken for an expiration date.

`ValidateIndexesAsync` checks exact key order, unique flags, **and** an exact
`partialFilterExpression` match (both conditions on the TTL index, not just
one), and TTL expiry, without mutating MongoDB -- an index that lacks the
required `_kind` isolation (for example a hand-created or legacy index)
fails validation with `MongoDBIndexMismatchException` rather than being
silently accepted. Neither index is ever created implicitly by construction,
saves, or retrieval; provisioning is always an explicit, separate call.
Runtime privileges are find, insert, scoped delete, and update/`findAndModify`
(the latter required by `AllocateSequenceAsync`'s `FindOneAndUpdateAsync` with
`$inc` against the per-session sequence-counter document, upserted inside the
same transaction as the checkpoint insert), plus transaction usage (a replica
set, sharded cluster, or `mongos` deployment); provisioning additionally needs
index-management privileges.

The .NET payload is not claimed physically interoperable with Python;
Workflow Checkpoint Store parity there is tracked separately in the
[implementation map](../../spec/implementation-map.md). Observable behavior
(authorization scoping, idempotency/conflict semantics, lineage, TTL) is the
shared contract, not the on-disk `checkpoint` payload shape, which is
inherently .NET-framework-serializer-defined.

### Document size

A save measures the checkpoint document before its transaction and rejects one over MongoDB's 16 MiB limit without any
server call (R-049, L-081). The message names the size and the limit, never the content.

### Attachments

With `MongoDBCheckpointStoreOptions.Attachments`, large base64 data URIs leave the checkpoint as they leave a
[History message](../history/dotnet-history.md#attachments), and the document gets `schema_version` 4 and `attachments`
([ADR 0036](../../decisions/0036-keep-large-attachments-apart-from-their-messages.md)). The version stays 3 without files.

- Files are stored before the transaction, and deleted again if it fails without a commit having been sent.
- A delete takes checkpoints with files in batches of 100, each file before the checkpoint that lists it, so one that fails
  can be run again. A checkpoint with files that is saved while the last ones are deleted remains, with its files.
- Several equal files in one checkpoint share a key.
- A checkpoint whose file is gone, or breaks off while it is read, is looked for once more on the primary. If it is still there it is refused: a workflow must
  not go on from a state it was never in.

## Verification and operations

The tests under `dotnet/tests/MongoDB.AgentFramework.Tests/Persistence` run against a real server, with faults injected
where the server can't be made to fail: round-trips, scope isolation, sequence order under concurrency, lineage, deletion,
TTL, index setup, deadlines and the transaction left by an interrupted save.

Run:

```powershell
dotnet test dotnet\MongoDB.AgentFramework.slnx
dotnet run --project dotnet\samples\WorkflowCheckpointResumeQuickstart\WorkflowCheckpointResumeQuickstart.csproj
```

The sample requires `MONGODB_URI` and `MONGODB_DATABASE`; optional Workflow Checkpoint Store variables are documented in
`dotnet/README.md`. Logs and exceptions do not expose checkpoint payload
content, connection strings, or scope values. MongoDB TLS, network controls, encryption at rest, and least privilege
remain deployment responsibilities.
