---
status: proposed
contact: sgsshankar
date: 2026-07-31
deciders: [sgsshankar]
consulted: [Microsoft Agent Framework maintainers, MongoDB integration maintainers]
informed: [Contributors]
---

# Store versioned exact history with atomic ordering

> **.NET status (2026-12-04):** Revised for .NET by R-029 / L-035 (schema version 3 stores each message as the
> serializer's exact JSON bytes, BSON Binary) and by R-032 / L-037 (save and clear use a transaction, no reservation
> documents), and by L-086 (schema version 4: message identity is id plus content) and L-088 (id-less messages are identified by a reserved position).
> [ADR 0020](0020-store-payloads-as-readable-documents.md) replaces the BSON Binary payload (schema version 5, L-104), and
> [ADR 0023](0023-give-stored-ids-and-versions-one-rule.md) the identity of messages without an id, the retry state and the
> "partly stored" conflict (schema version 6, L-111). Still stands for
> Python, which stays on schema version 2 with a structured payload and its own sequence protocol.

## Context and Problem Statement

Exact Chat History must preserve every supported message content item and return deterministic order under retries and concurrent writers. Timestamps alone cannot guarantee conversation order.

## Decision Drivers

- Preserve lossless framework message replay.
- Make writes idempotent under retries.
- Support deterministic ordering without a single-process assumption.

## Considered Options

- MongoDB atomic per-session sequence allocation.
- Application-assigned sequence in provider session state.
- Timestamp ordering with an ID tiebreaker.

## Decision Outcome

Chosen option: "MongoDB atomic per-session sequence allocation." Store one versioned message envelope per document, use a unique scoped message identity, and allocate monotonic sequence values atomically per authorized session.

### Consequences

- Good, because concurrent writers receive deterministic order.
- Good, because retry deduplication can use stable scoped message IDs.
- Bad, because sequence allocation adds a write and an additional internal record or transaction pattern.

## Validation

Contract and integration tests must cover every supported content type, colliding timestamps, concurrent writers, retries, latest-`N` loading, unknown schema versions, and authorized session clearing.

## Revision for .NET (2026-12-03, L-035)

Superseded by [ADR 0020](0020-store-payloads-as-readable-documents.md) (2026-12-24, L-104).

For the .NET package only, schema version 3: each message document stores the framework serializer's exact UTF-8 JSON bytes as BSON Binary in
`message`, instead of a BSON document produced by `BsonDocument.Parse`, which retyped numbers and was not exact.
`role` and `message_id` remain top-level fields. The payload is not queryable; no query needs it. Version 2
documents are rejected when read, with guidance to clear or convert them, rather than read: the package is unreleased.
(Version 1 documents lack the scope discriminator, so a scoped provider never matches them.)

## Revision for .NET: transactions (2026-12-04, L-037)

For the .NET package only, History requires a deployment that supports multi-document transactions (a replica set,
sharded cluster or `mongos`; a single-node replica set such as Atlas Local is enough). A standalone `mongod` fails with
`MongoDBCapabilityException`. Save runs the sequence-counter `$inc` and one ordered `InsertMany` of the batch in one
transaction, so a batch is atomic and an aborted save burns no sequence value; the per-batch reservation documents are
gone (they cost about 2N+4 round trips and had no TTL, R-032). Consequences: order is commit order, so a batch retried
after a later batch committed is ordered after it (it used to keep its original positions); a partly stored batch is a
non-retryable conflict; `ClearMessagesAsync` deletes a very large session in batches outside a transaction and removes the counter
and the rest in one (a single transaction over millions of messages fails; a clear that stops part way leaves the session usable and
is finished by running it again). Python keeps the reservation protocol.
The transaction uses majority write concern and primary reads (a caller's collection write concern is overridden), is bounded by the
server's 60 s transaction lifetime (every valid shard key keeps one session on one shard). Cancellation, the `killSessions`
backstop and the counter repair are described in `docs/development/history/dotnet-history.md`.
When a majority is not reachable the transaction waits for `PersistenceTimeout`, which defaults to none, so deployments that can lose
majority should set one.

## Revision for .NET: message identity (2026-12-18, L-086)

Partly superseded by [ADR 0023](0023-give-stored-ids-and-versions-one-rule.md) (2026-12-25, L-111): the identity of a message
with an id still stands. The positions, the lineage, the retry state and the "partly stored" conflict are gone.

For the .NET package only, a message's stored identity is its message id and its content: `stable_message_id` is
`"<MessageId>#<hex SHA-256 of the exact payload bytes>"` for a message with a framework id, and `schema_version` is 4. The
framework's history is an append-only list in which one id can recur with different content (a tool-approval request, then
the function call it becomes); keying on the id alone rejected the second as partly stored and broke the session (R-054).
A retry (same id, same content) derives the same identity and stays idempotent; same id with new content is a new message.
Messages without an id are identified by a position reserved in the session's retry state (2026-12-18, L-088, R-028):
`stable_message_id` is `"~pos:<lineage>:<position>"`, where the lineage is a random id created the first time an id-less
message is saved and the position is reserved, with the attempt's batch, when the attempt begins; a retry of a failed or
unknown-outcome batch, in process or from an older restored session state, derives the same identity and stays idempotent
(the restored state must already carry the lineage, so a state persisted before the session's first id-less save starts a new lineage (limitation b)),
and a genuine repeat reserves a later position. Content alone would drop a repeated "ok" as a retry, and the database
`sequence` exists only after commit. The retry state is version 3 and a stored version 2 is rejected with migration
guidance. The direct API (no session state) keeps in-process retry safety only. A stale state (restored from before a save
that committed, or one of two forks of one state) whose batch finds other content at its positions, or finds the batch only
partly stored there, starts a new lineage and saves once more, so the batch is appended (a message it shares with the stored
rows, such as a re-run's user message, is stored again) instead of the session failing; identical content stays a no-op,
each attempt keeps the lineage it reserved under, and conflicts on messages with an ID fail as before. Limitations: a process with no persisted
session state starts a new lineage and stores a replayed batch again; two processes restoring the same state and saving the
same content store one message; a batch retried from an older state that already reserved a later range for a different
batch can collapse with it. Schema 3 documents are rejected as incompatible. Python is unchanged
(the .NET payload is not claimed interoperable). Limitations: the same id and content emitted again after other content is
skipped as a retry only when the whole batch is already stored, and otherwise fails as partly stored; a retry whose bytes
differ (serializer or package versions) derives a different identity and is stored again, or fails as partly stored when
only some messages differ.
