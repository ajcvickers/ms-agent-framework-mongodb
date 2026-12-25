# .NET Chat History implementation

This guide describes implementation-map slice 5. The normative requirements are
[Chat History](../../spec/features/chat-history.md), [interfaces](../../spec/interfaces.md),
and [system architecture](../../spec/architecture/system.md). ADRs
[0002](../../decisions/0002-separate-memory-history-rag-and-persistence.md),
[0008](../../decisions/0008-store-versioned-exact-history-with-atomic-ordering.md), and
[0009](../../decisions/0009-enforce-behavioral-not-physical-parity.md) record rationale
without overriding those specifications.

## Public surface and ownership

`MongoDBChatHistoryProvider` in
`dotnet/src/MongoDB.AgentFramework/History/MongoDBChatHistoryProvider.cs` derives
from `Microsoft.Agents.AI.ChatHistoryProvider`. Its direct APIs are
`GetMessagesAsync`, `SaveMessagesAsync`, `ClearMessagesAsync`,
`EnsureIndexesAsync`, and `ValidateIndexesAsync`. The options fix the application and
agent. The session, user (optional) and tenant (optional) are a `MongoDBSessionIdentity`:
the framework hooks read it from the run's session (`session.SetMongoDBIdentity`), and the
direct APIs take it as an argument, so one provider serves every conversation
([ADR 0019](../../decisions/0019-take-identity-from-the-session.md)). A run whose session
has no identity fails with `MongoDBConfigurationException` before any server call. The
session ID is used exactly as given; the user and tenant are trimmed.

Injected clients, databases, and collections remain caller-owned. The
connection-string constructor creates one owned `MongoClient`, disposed exactly
once by `DisposeAsync`. Construction neither contacts MongoDB nor creates indexes.
All APIs pass `CancellationToken` to the driver. Optional operation deadlines
raise `MongoDBTimeoutException`; caller cancellation remains cancellation.
Driver failures preserve their cause in stable retrieval or persistence errors.

## Framework lifecycle and data flow

The provider overrides only `ProvideChatHistoryAsync` and
`StoreChatHistoryAsync`. The public base provider continues to filter stored
request/response messages, merge loaded history with current input, and stamp loaded
messages as `AgentRequestMessageSourceType.ChatHistory`. Unless
`StoreInputRequestMessageFilter` is set, the provider stores only request messages
whose source type is `External`, so context-provider output (RAG chunks, recalled
memories), replayed history and custom-stamped messages are not stored (R-027, R-047,
L-032). This is an intentional deviation from `docs/spec/features/chat-history.md`,
which says context messages are appended; the specs are reference-only for .NET.
Direct storage (`SaveMessagesAsync`) is not filtered. Direct storage and lifecycle
storage use the same exact serialization and authorization path, and a message
that cannot be serialized fails with `MongoDBMappingException`.

Every message document contains `_kind: "message"`, `schema_version: 5`,
`framework_version: 1`, the complete canonical scope, an atomic sequence,
stable storage identity, optional framework message identity, role, UTC timestamps,
and a `message` payload that holds the serializer's JSON as a document, or as text (below). The canonical scope stores a versioned
`scope_discriminator`, every scope dimension, explicit BSON nulls for absent
`tenant_id` and `user_id`, and `session_id`. Therefore an identity without a tenant or user cannot
match a document that has one or a legacy document that omitted dimensions.
`System.Text.Json` uses
`AgentAbstractionsJsonUtilities.DefaultOptions`, the public Agent Framework JSON
configuration for `ChatMessage` polymorphism and additional properties. No text flattening or Memory document is used.

The payload is stored as a BSON document, so it can be read in `mongosh` or Compass and queried (R-052, L-104,
[ADR 0020](../../decisions/0020-store-payloads-as-readable-documents.md)). Whole numbers are Int32 or Int64. Fractions,
and whole numbers too large for an Int64, are `Decimal128`, which keeps their digits and trailing zeros. To match a
fraction by equality in `mongosh`, compare with `NumberDecimal("0.1")`, because the double `0.1` is a slightly different
number. Every save converts the document back and compares it with the serializer's JSON. If anything
other than whitespace or the choice of escapes differs, the field holds the JSON text as a string instead. That happens for
a number that would be spelled differently when read back (`1e300`, or `0.00001`, which comes back as `1E-05`), a
repeated or null-containing name, half of a surrogate pair, more than 64 levels of nesting, and a message that fits the size limit only as text (long arrays of numbers
take more room as BSON). Queries on the content do not find those messages. `{ message: { $type: "string" } }` does.

A message's identity is a hash of the serializer's bytes, which can differ
between `System.Text.Json` versions and targets for the same value (`net472` spells `0.1` as `0.10000000000000001`, and
older versions escape some newer Unicode characters): a fleet that mixes them and retries a save across the two derives
different identities for the retry (see the limitation under Message identity).
A batch holding a message whose document would exceed the limit is rejected before anything is sent, with
`MongoDBPersistenceException` (R-049, L-081): the size is the serialized document (the payload plus a few
hundred bytes of envelope), the message names the size and the limit
and never the content, nothing is stored and the sequence counter is untouched.
Unknown envelope or framework versions raise `MongoDBMappingException` with
migration guidance. Schema version 2 was a breaking authorization-boundary change and
version 3 changed the payload to exact bytes; version 4 changed the stored message identity (id plus payload hash, L-086);
version 5 changed the payload to a document (L-104);
documents of versions 2 to 4 are rejected when read, not replayed in place, and
version 1 documents have no scope discriminator, so a scoped provider never matches them. Stop every older writer before
upgrading: both versions can write to the same session, after which neither can read it, and the old build reports a
misleading version message. Rolling back means clearing the sessions the new build wrote. A clear no longer removes reservation documents left by builds before
transactional saves, so a rolled-back build that still holds retry state for one could reuse its first sequence.
Writes are not blocked: a session whose latest window holds a version 2 document fails to load until it is cleared
(`ClearMessagesAsync` removes the old messages and the counter; reservation documents left by builds before transactional saves are
ignored by every read and left in place), and older version 2 documents outside the
window are silently skipped.

### Client-side versus service-managed history

`MongoDBChatHistoryProvider` is a *client-side* history store. A chat client that
keeps history on the service (the OpenAI/Azure OpenAI **Responses** client with
stored output enabled, OpenAI Conversations, Microsoft Foundry agents) returns a
`ConversationId` on the session, and MAF's `ChatClientAgent` refuses to combine
that with any configured `ChatHistoryProvider` -- two stores for one conversation --
throwing `InvalidOperationException` ("Only ConversationId or ChatHistoryProvider
may be used, but not both") after the first model call. This is expected framework
behavior, not a defect in this provider, and no code here can override it. The
resolution lives in the consumer's agent setup:

- Keep MongoDB as the history owner by disabling the client's stored output (the
  Responses stored-output-disabled chat client), so it stops returning a
  conversation id.
- Or let the service own history by removing the `ChatHistoryProvider`.
- Or, to share one agent definition across both client-managed and service-managed
  frontends (for example AG-UI, which delegates history to the server), set
  `ChatClientAgentOptions.ThrowOnChatHistoryProviderConflict = false` so the
  conflict disengages the provider for that invocation instead of throwing.

**Save and clear are transactions** (R-032, L-037). The deployment must support multi-document transactions (a replica set,
sharded cluster or `mongos`; a single-node replica set such as Atlas Local is enough). A plain standalone `mongod` fails with
`MongoDBCapabilityException`.

- **Save.** The per-session sequence counter has a deterministic ID derived from the complete canonical scope. A save reads the
  batch's `_id`s (in chunks of 5,000, so a very large batch cannot exceed the server's message size limit; a batch already stored
  is validated and returned without a transaction), then runs one transaction: the counter `FindOneAndUpdate` allocates a
  contiguous range and one ordered `InsertMany` writes the whole batch. A batch is all or nothing and an aborted transaction burns
  no sequence value. Order is commit order: a batch that failed and is retried after a later batch committed is ordered after it.
  A batch that contains the same message ID with identical content twice is rejected before any write; the same ID with
  different content is legal and saves both messages in order.
- **Message identity.** A message with a framework `MessageId` is identified by that ID and its content:
  `stable_message_id` is `"<MessageId>#<lowercase hex SHA-256 of the serializer's bytes>"`, and `message_id` still holds
  the original ID. The framework's history is an append-only list in which one ID can recur with different content (a
  tool-approval request, then the function call it becomes), so a re-emitted ID with new content is stored as a new
  message, and tool approval works with the default per-run persistence. The same ID and the same content derive the same
  identity, so a retry stays a no-op. Limitations: (1) the same ID and content emitted again after other content (A, B, A)
  cannot be told from a retry. A batch made only of such already-stored messages is skipped as a retry; a batch that also
  holds new messages (the normal per-run save, which includes the run's new request) is rejected as partly stored and the
  run fails (in-memory history would append both copies). A client that replays an identical response, such as a caching
  or scripted chat client, can hit this. (2) A retry whose serialized bytes differ (a different `System.Text.Json` version
  across a mixed fleet, or an Agent Framework or Microsoft.Extensions.AI upgrade that adds serialized members) derives
  different identities: if every message differs the batch is appended again with no error, and if only some differ it is
  rejected as partly stored.
  A message without an ID is identified by a position reserved in the session's retry state: `stable_message_id` is
  `"~pos:<lineage>:<position>"` (it ends in `:` and digits and a framework-ID identity ends in `#` and 64 hex digits, so
  the two cannot collide), where the position is the attempt's reserved base plus the message's ordinal in the batch
  (ordinals count every message of the batch, with or without an ID). A blank or whitespace-only `MessageId` counts as no
  ID: the message gets a position identity, and `message_id` keeps the value as given (null, or the blank string). See
  "Retry state" below. Schema 3
  documents (identity without the hash) are rejected as incompatible when read: clear the session with `ClearMessagesAsync`.
- **Concurrent writers.** Two writers saving the same ID with different content both commit, in commit order (before,
  one of them conflicted). If another writer commits the same batch first, the duplicate-key failure is resolved by re-reading the
  batch after the transaction returns: all stored and compatible is success, only some stored is a conflict, except that a
  message without an ID whose position holds other content (or a batch only partly stored at its positions) starts a new
  lineage and saves again (see "Retry state"). A duplicate key on
  the sequence index with none of the batch stored means stored messages sit at or above the counter (the counter document was
  deleted or restored from an older state): the provider raises the counter to the highest stored sequence, once, and tries
  again; if that does not cure it, or the duplicate is on another index, the conflict is reported. The repair runs only when a
  sequence collides; a counter that falls into a gap below stored messages is not noticed, so new messages can sort before
  older ones.
- **Clear.** While at least one full batch (10,000) of messages remains, they are deleted, oldest first, in batches outside a
  transaction, with majority write concern (a read-only transaction first proves the deployment supports transactions, so a
  standalone `mongod` fails before anything is deleted); one transaction deletes the counter first, then whatever messages are left. Reservation documents written by builds before
  transactional saves (L-038) are not deleted: no History index covers them, so deleting them scanned the whole collection on every
  clear (L-083). Every read and index ignores them, and an operator can remove them with `deleteMany({ _kind: "reservation" })`. A single transaction over a very large session fails once it outlives the server's limits (the oldest-pinned
  transaction ID error, or `transactionLifetimeLimitSeconds`; found with 3 million messages, and with 800,000 against a short
  limit), and a failure like that left the session impossible to clear. Inside the final transaction the counter goes first, so
  saves wait for it instead of conflicting. Consequences: a clear is not all or nothing. One that fails or is cancelled between
  batches leaves the session usable with the earlier batches gone and the counter intact, and running it again finishes the job;
  a batch saved while a clear runs can be partly deleted by the batches (a save is not removed as a unit) until the final
  transaction removes the rest. Because the batches go oldest first, a load during or after an interrupted clear sees the
  newest messages (a suffix of the history), apart from a briefly partial window inside the batch being deleted. The returned
  count is the sum.
- **Write and read concern.** The transactions use majority write concern, local read concern and primary reads, overriding the
  collection's settings. When a majority is not reachable (for example a primary-secondary-arbiter set with its secondary
  down) a save or clear waits until `PersistenceTimeout`; the write may already be applied on the primary when the call
  fails, and retrying converges.
- **Limits.** A transaction is bounded by the server's 60 s lifetime (the driver retries a transient failure for up to 120 s),
  and `PersistenceTimeout` defaults to none, so set one where that matters. Every valid shard key keeps one session on one
  shard, and the counter filter carries the scope fields so a collection sharded on them can target the upsert.
- **Cancellation.** If a save or clear is cancelled or times out while its transaction is open, the driver ends it client-side
  without telling the server, which would keep the counter write open until the server reaps the transaction 60 to 90 s later.
  The provider aborts the transaction with its own short deadline and, as a backstop for a command still in flight, marks the
  session dirty and sends `killSessions` for it at once and again after 1 s and 5 s. `killSessions` is best effort: it is not
  available on Atlas M0 and Flex clusters or to Stable API strict clients, and a long network stall can still hold a session
  for up to about 60 s. The abort is awaited, with a 5 s deadline of its own, before the cancellation reaches the caller (the
  kill is not awaited): on a healthy connection that takes milliseconds, but when the network or server is stalled a cancel
  takes up to about 5 s longer than expected, and a `PersistenceTimeout` of 1 s fails after about 6 s. Cancelling or timing out
  also costs one server session and up to three `killSessions` commands, even when the abort succeeded. The Checkpoint store
  uses the same mechanism for its save (`MongoDBTransactionSupport`).
- **Driver timeouts.** A driver `TimeoutException` (no server could be selected in time) surfaces as
  `MongoDBPersistenceException` from save and clear and as `MongoDBRetrievalException` from load, as any other driver failure
  does.
- **Callers that wrap `IMongoCollection`** in a decorator must forward `Database.Client`, the session overloads,
  `InsertManyAsync`, `DeleteManyAsync` and `WithReadPreference` and `WithWriteConcern`.

Latest-N reads apply every scope field before a descending sequence sort and limit, then reverse the bounded
result to chronological order. Applications must not clear and write the same
session concurrently.

### Retry state

Stable scoped message IDs make writes idempotent. A message without an ID is identified by a lineage and a position
reserved in the retry state (`~pos:<lineage>:<position>`), advertised through `StateKeys` as
`mongodb_history_pending_batches`. The lineage is a random GUID created the first time an ID-less message is saved, and
`Next` is a counter of the next unreserved position, starting at 0; neither exists until then, so a session that only
saves messages with IDs carries no extra state. When an attempt for a batch begins, it reserves `count` positions (the
number of messages in the batch) and advances `Next` at once, before any server call, so two identical batches in flight
together reserve different ranges and a genuine repeat ("ok" twice) is stored twice. A failed attempt that may have
committed (a lost reply, a cancellation) keeps its reserved base with the batch's fingerprint, and the retry of the same
batch takes it back. A retry of a failed or unknown-outcome batch is therefore idempotent, in process and from an older
restored session state (the same lineage and `Next` reserve the same base), and finds its own rows already stored; the restored state must already carry the lineage, so a state persisted before the session's first id-less save starts a new lineage (limitation b). A
reservation that is never used (a size rejection, a non-retryable failure) is skipped; only distinctness and stability
matter, not gaps. A fresh `StateBag` gets a new lineage, so it never collides with rows an earlier bag stored.

A state can be stale: restored from before a save that committed (a run whose reply was lost, re-run from the state the
application persisted before it) or one of two copies of one state that both save (concurrent requests for one session).
Its batch then reserves positions that stored rows already hold. When those rows hold the same content the batch is
treated as stored, as above. When a stored row at one of the batch's positions holds other content, or only some of the
batch is stored there, the save starts a new lineage (`Next` becomes the batch's size, the attempt takes positions from 0),
saves the state and tries once more, so the batch is appended, as the earlier random IDs did; the turns after it continue
the new lineage. A message the batch shares with the stored rows (the same user message re-run with a different reply) is
then stored again. Each attempt keeps the lineage it reserved under, so the retry of an attempt reserved before the switch
still derives its own identities. Only position identities start a new lineage: a conflict on a message with an ID fails
as before. A second collision under the new lineage fails with `MongoDBPersistenceException`.

Framework lifecycle storage keeps this state in `AgentSession.StateBag`, and a serialized session carries the lineage and
`Next` once an ID-less message has been saved (they stay in the state after the save, not only while a retry is
pending). Direct storage (`SaveMessagesAsync(identity, messages)`) has no session, so it keeps the state in the
provider instance: retry safety in process only, nothing across processes. Confirmed success or compatible duplicate
convergence retires the attempt, so a later identical turn reserves a new position. The retry state is version 3 (version 2
carried a map of random IDs; a `Token` written by an earlier pre-release build is ignored when state is loaded, and this
build no longer writes one, so rolling back to the reservation-based build is not supported: it rejects state without a
token, L-085). A stored version 2 state, like an ambiguous version 1, malformed, or otherwise unsupported one, fails with
migration guidance while unrelated session state remains intact: clear `mongodb_history_pending_batches` from the
session state (the package is unreleased). Existing rows keep their old random IDs and read normally.

Limitations of ID-less identity:

- (a) Two processes that restore the same session state and save the same content derive the same IDs, so one message is
  stored: the same logical batch.
- (b) A process that restarts with no persisted session state starts a new lineage, so a replayed batch gets new IDs and
  is stored again. This is the remainder for applications that do not persist session state, and for the direct API
  across processes.
- (c) `Next` is a counter per lineage, not the database `sequence`.
- (d) A batch retried from an older state that already reserved a later range for a different batch (after the state it
  was reserved in was lost) derives that other batch's range, so batches with the same content can collapse. This needs a
  restored state older than the failed attempt and a different batch reserved in between.
- (e) A stale state (above) whose batch differs from the stored rows starts a new lineage and appends the whole batch, so
  messages it shares with them (a re-run's user message) are stored twice.

## Schema and indexes

Representative message:

```json
{
  "_kind": "message",
  "schema_version": 5,
  "framework_version": 1,
  "scope_discriminator": "canonical SHA-256 discriminator",
  "tenant_id": null,
  "application_id": "app",
  "agent_id": "agent",
  "user_id": "optional, null when absent",
  "session_id": "session",
  "sequence": 42,
  "stable_message_id": "message-42#<sha256 of the serializer's bytes>",
  "message_id": "message-42",
  "created_at": "UTC BSON date",
  "expires_at": "optional UTC BSON date",
  "message": {
    "role": "assistant",
    "contents": [{ "$type": "text", "text": "Your refund is on its way." }],
    "messageId": "message-42"
  }
}
```

`EnsureIndexesAsync` explicitly creates regular indexes only: unique
`scope_discriminator`/session/stable-message identity, unique
`scope_discriminator`/session/sequence, and (when retention is configured) an
`expires_at` TTL index. Every index has the canonical message partial filter.
`ValidateIndexesAsync` checks exact key order, unique flags, partial filters, and
TTL expiry. It is read-only. Runtime privileges
are find, insert, allocator update (`findAndModify`), and scoped delete, used inside transactions, so the deployment must
be a replica set, sharded cluster or `mongos` (a single-node replica set, including Atlas Local, is enough); provisioning
additionally needs index-management privileges. Retention is physical expiry while
`MaxMessages` only bounds model-visible history.

A conversation whose start is cut, by `MaxMessages`, `MaxAge` or expiry, never starts with a tool result whose call was cut, or
with a confirmation whose request was: a model service that refuses those would refuse every later turn too (R-091). Those messages are
left out as well, so a load can return fewer than `MaxMessages`, and none when the limit is smaller than one tool exchange.

The .NET payload is not claimed physically interoperable with Python. Observable
scope, latest-N, ordering, and retry behavior share
`python/tests/contracts/fixtures/history_contract.json`. The canonical scope
discriminator is deliberately identical for the fixture dimensions; that narrow
identity contract does not imply complete payload or collection interoperability.

## Verification and operations

Public-seam tests under
`dotnet/tests/MongoDB.AgentFramework.Tests/History` cover exact content and
additional-property replay, tool call/result order, base lifecycle behavior,
authorization including tenantless isolation, atomic concurrency, atomic batches
and commit-order retry, retry idempotency, latest-N, schema migration rejection,
pending-state recovery and validation, duplicate-key convergence, complete index
contracts, cancellation, errors, and ownership. Until 2026-12-11 these ran offline
on a hand-written collection double; since then the behavior tests run on a real
server, through `FaultInjector` where they need a fault, and only option and input
validation, lifecycle and configuration tests stay offline. The integration tests run on Atlas Local (the
`integration-history` category): each uses its own `aftest_*` database, dropped when the test class is disposed. They cover
transactions and concurrent writers, cancellation and stranded transactions, the batched clear, index use, and sharding
filters.

Run:

```powershell
dotnet test dotnet\MongoDB.AgentFramework.slnx
dotnet run --project dotnet\samples\HistoryQuickstart\HistoryQuickstart.csproj
```

The sample requires `MONGODB_URI` and `MONGODB_DATABASE`; optional History
variables are documented in `dotnet/README.md`. Logs and exceptions do not expose
payloads, embeddings, queries, scope values, collection names, or connection
strings. MongoDB TLS, network controls, encryption at rest, and least privilege
remain deployment responsibilities.
