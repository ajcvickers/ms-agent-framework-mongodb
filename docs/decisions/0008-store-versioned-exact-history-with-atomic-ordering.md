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
> documents). Still stands for Python, which stays on schema version 2 with a structured payload and its own sequence
> protocol.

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
