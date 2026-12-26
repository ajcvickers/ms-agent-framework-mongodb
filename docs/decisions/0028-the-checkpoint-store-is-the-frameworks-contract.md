---
status: proposed
contact: ajcvickers
date: 2026-12-26
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# The checkpoint store is the framework's contract

Applies to the .NET package.

## Context and Problem Statement

`MongoDBCheckpointStore` had two APIs: the three methods of the framework's `JsonCheckpointStore`, which workflows call,
and its own save, load, get latest, list and delete with three result types and paging tokens. Nothing used the second
one, and every part of it would be a compatibility promise after the first release.

## Considered Options

- Keep both.
- Mark the second experimental.
- Remove it, and keep one method for what the framework's contract can't do.

## Decision Outcome

Chosen option: remove it. The store adds `DeleteCheckpointsAsync(sessionId)`, which deletes a session's checkpoints in
the store's tenant and workflow and keeps the session's sequence counter.

### Consequences

- Good, because there is one way to use the store.
- Bad, because a caller can't choose a checkpoint ID, give one checkpoint its own expiry, delete one checkpoint, or read
  lineage metadata without the collection.
- Bad, because the framework's methods take no cancellation token, so only the store's timeouts bound a save or a read.
- Bad, because the sequence counter document of a deleted session stays.

## Validation

`MongoDBCheckpointStoreDeletionTests` and the public API baseline.
