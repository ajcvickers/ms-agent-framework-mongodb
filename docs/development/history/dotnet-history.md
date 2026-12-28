# .NET Chat History implementation

This guide describes implementation-map slice 5. The normative requirements are
[Chat History](../../spec/features/chat-history.md), [interfaces](../../spec/interfaces.md),
and [system architecture](../../spec/architecture/system.md). ADRs
[0002](../../decisions/0002-separate-memory-history-rag-and-persistence.md),
[0008](../../decisions/0008-store-versioned-exact-history-with-atomic-ordering.md), and
[0009](../../decisions/0009-enforce-behavioral-not-physical-parity.md) record rationale
without overriding those specifications.

## Public surface

`MongoDBChatHistoryProvider` in
`dotnet/src/MongoDB.AgentFramework/History/MongoDBChatHistoryProvider.cs` derives
from `Microsoft.Agents.AI.ChatHistoryProvider`. Its direct APIs are
`GetMessagesAsync`, `SaveMessagesAsync`, `ClearMessagesAsync`,
`EnsureIndexesAsync`, and `ValidateIndexesAsync`. The options fix the application and
agent. The session, user (optional) and tenant (optional) are a `MongoDBSessionIdentity`:
the framework hooks read it from the run's session (`session.SetMongoDBIdentity`), and the
direct APIs take it as an argument, so one provider serves every conversation
([ADR 0019](../../decisions/0019-take-identity-from-the-session.md)). A run whose session
has no identity fails with `InvalidOperationException` before any server call. So does one
whose identity was only restored with the session, unless `TrustStoredIdentity` is set
([ADR 0029](../../decisions/0029-act-only-on-an-identity-the-application-set.md)). The
session ID is used exactly as given; the user and tenant are trimmed.

The constructor takes an `IMongoDatabase`, the options and an optional `ILoggerFactory`; `CollectionName` is an option
([ADR 0024](../../decisions/0024-create-everything-from-a-database-and-own-nothing.md)).
Construction neither contacts MongoDB nor creates indexes, and nothing is disposable.
All APIs pass `CancellationToken` to the driver. Operation deadlines, one minute by default,
raise `MongoDBTimeoutException`; caller cancellation remains cancellation.
Driver failures preserve their cause in stable retrieval or persistence errors.

## Framework lifecycle and data flow

The provider overrides only `ProvideChatHistoryAsync` and
`StoreChatHistoryAsync`. The public base provider continues to filter stored
request/response messages, merge loaded history with current input, and stamp loaded
messages as `AgentRequestMessageSourceType.ChatHistory`. Unless
`StorageInputRequestMessageFilter` is set, the provider stores only request messages
whose source type is `External`, so context-provider output (RAG chunks, recalled
memories), replayed history and custom-stamped messages are not stored (R-027, R-047,
L-032). This is an intentional deviation from `docs/spec/features/chat-history.md`,
which says context messages are appended; the specs are reference-only for .NET.
Direct storage (`SaveMessagesAsync`) is not filtered. Direct storage and lifecycle
storage use the same exact serialization and authorization path, and a message
that cannot be serialized fails with `MongoDBMappingException`, which names the part that cannot be written, such as
`contents[1].additionalProperties["trace"]`, and never its value. What the framework's serializer leaves out is not stored
and raises nothing: `RawRepresentation`, the `Exception` of a function call or result, and the fields and non-public
members of an app's own object.

Every message document contains `_kind: "message"`, `schema_version: 6`,
the complete canonical scope, an atomic sequence,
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

A batch holding a message whose document would exceed the limit is rejected before anything is sent, with
`MongoDBPersistenceException` (R-049, L-081): the size is the serialized document (the payload plus a few
hundred bytes of envelope), the message names the size and the limit
and never the content, nothing is stored and the sequence counter is untouched.
A stored message of another `schema_version` is not read: `MongoDBMappingException` names both versions
([ADR 0023](../../decisions/0023-give-stored-ids-and-versions-one-rule.md)). `ClearMessagesAsync` works on any version and
is the remedy, because there is no migration. Saving is not blocked, but a session whose latest window holds such a message
does not load until it is cleared; one outside the window goes unnoticed. Fields the provider does not know are ignored.
Version 6 changed the ids (L-111), so stop every older writer before upgrading.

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
  `_id`s of the batch's messages that have an ID (in chunks of 5,000, so a very large batch cannot exceed the server's message size limit; messages already
  stored are left out, and when all are there is no transaction), then runs one transaction: the counter `FindOneAndUpdate` allocates a
  contiguous range and one ordered `InsertMany` writes the messages. A batch is all or nothing and an aborted transaction burns
  no sequence value. Order is commit order: a batch that failed and is retried after a later batch committed is ordered after it.
  Afterwards the batch is in the history; the messages that were already there keep their place.
- **Message identity.** Each message is saved on its own terms, whatever it is sent with.
  - *With a `MessageId`* it is identified by that ID and its content: `stable_message_id` is `"<MessageId>#<lowercase hex
    SHA-256 of the serializer's bytes>"`. It is stored once, so a client can send a turn again after a failure: the user's
    message stays where it is and the new answer is added. The framework reuses an ID for different content (a tool-approval
    request, then the function call it becomes), and those are two messages.
  - *Without one* (or with a blank one) it is always new: `stable_message_id` is `"~id:<random GUID>"`. A user can say "ok"
    twice, and nothing in the message tells that from a retry. So a save that is repeated after a lost reply stores
    such messages again. Give messages an ID where that matters.
  - Limitations: the same ID and content emitted again after other content (A, B, A) is stored once. A message whose
    serialized bytes differ is another message: another `System.Text.Json` version or target can spell a value differently
    (`net472` writes `0.1` as `0.10000000000000001`), and a new framework version can add members.
  - `_id` is a SHA-256 of `"message"`, the scope discriminator, the session ID and `stable_message_id`, each with its length
    in front. Identity needs nothing kept in the session or in memory between saves.
- **Lost approvals** ([ADR 0031](../../decisions/0031-leave-out-tool-calls-that-can-no-longer-be-answered.md)). The session
  holds, as `mongodb_history_unanswered`, each stored call that still waits, as its call id and message id. A load for a
  run leaves out an approval request (and, saved per service call, a function call) that no later message answers and the
  session does not hold, then a message with nothing but reasoning left. The latest call with an ID takes the answer,
  because some services use an ID again. Only function calls: a service that runs a tool itself takes its answer without
  the session. `GetMessagesAsync` leaves nothing out. A save that brings the result of a waiting call which already has one
  in the History, stored by another window, leaves its own copy of the call out (L-154).
- **Concurrent writers.** Two writers saving the same ID with different content both commit, in commit order (before,
  one of them conflicted). If another writer stores some of the messages first, the insert fails with a duplicate key and
  writes nothing; the provider looks the batch up again and inserts the rest. A duplicate key on
  the sequence index with none of the batch stored means stored messages sit at or above the counter (the counter document was
  deleted or restored from an older state): the provider raises the counter to the highest stored sequence, once, and tries
  again; if that does not cure it, or the duplicate is on another index, the conflict is reported. The repair runs only when a
  sequence collides; a counter that falls into a gap below stored messages is not noticed, so new messages can sort before
  older ones.
- **Clear.** While more than a batch (10,000) of messages remains, they are deleted, oldest first, in batches outside a
  transaction, with majority write concern (a read-only transaction first proves the deployment supports transactions, so a
  standalone `mongod` fails before anything is deleted); one transaction deletes the counter first, then whatever messages are left. That transaction always has a message to
  delete while the session has one, so a failed clear never leaves a counter without messages: `ClearUserMessagesAsync`
  finds a user's sessions by their messages. Reservation documents written by builds before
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
  fails, and saving again then adds only the messages without an ID.
- **Limits.** A transaction is bounded by the server's 60 s lifetime (the driver retries a transient failure for up to 120 s),
  and `PersistenceTimeout` defaults to one minute, which a clear of a very large session can pass; running it again finishes it. Every valid shard key keeps one session on one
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
  `MongoDBUnavailableException` from save, load and clear, as a lost connection does (ADR 0027).
- **Callers that wrap `IMongoDatabase`** in a decorator must return collections that forward `Database.Client`, the session
  overloads, `InsertManyAsync`, `DeleteManyAsync` and `WithReadPreference` and `WithWriteConcern`.

Latest-N reads apply every scope field before a descending sequence sort and limit, then reverse the bounded
result to chronological order. Applications must not clear and write the same
session concurrently.

## Attachments

With `MongoDBChatHistoryProviderOptions.Attachments`, `AttachmentPayload` empties each large base64 data URI in the
serialized message and the document gets `schema_version` 7 and:

```json
"attachments": [{ "path": "/contents/1/uri", "key": "<collection's prefix>/<random>", "media_type": "image/png", "size": 2097152 }]
```

The stable message id is made from the message as it was given, before the files are taken out, so a resend is recognised
whether or not the setting changed in between; two stored messages of which either has files are compared by that id alone.
Files are stored before the transaction, under keys of this save only. Keys of messages that end up not stored are deleted
unless a commit was sent. The prefix is in one document of the collection, `{ "_id": "attachment-prefix",
"_kind": "attachment_prefix", "prefix": "<random>" }`, made by the first save that stores a file. The index `history_attachment_key` (partial on the field) serves the search for references
(ADR 0036).

## Schema and indexes

Representative message:

```json
{
  "_kind": "message",
  "schema_version": 6,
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
`expires_at` TTL index. The two unique indexes have the canonical message partial filter; the TTL index covers every
document of a scope, so that a session's sequence counter expires with its last message (L-154). A counter that numbered
messages which never expire is left without an expiry, because new messages would otherwise get their numbers again.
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
and commit-order retry, turns sent again, latest-N, other schema versions, the stored format
(`StoredFormat`, against the documents in `Fixtures/stored`), duplicate keys, complete index
contracts, cancellation, and errors. Until 2026-12-11 these ran offline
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
