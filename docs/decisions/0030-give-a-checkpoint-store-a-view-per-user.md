---
status: proposed
contact: ajcvickers
date: 2026-12-27
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Give a checkpoint store a view per user

Applies to the .NET package. Adds to [ADR 0019](0019-take-identity-from-the-session.md), which left checkpoints out.

## Context and Problem Statement

A checkpoint holds a workflow's state, users' messages included. It was scoped by the store's tenant and workflow and by
the session id, so anyone who knew a session id could read its checkpoints, a multi-tenant service needed a store per
tenant, and nothing said whose a checkpoint was. The framework gives the store only a session id, but the application makes
the `CheckpointManager` for each run, where it knows the caller. The user is part of every stored id, so adding it later
would change the stored format.

## Considered Options

- An optional per-caller view of the store.
- Require a user for every store.
- Leave the scope as it was.

## Decision Outcome

Chosen option: "an optional view", because workflows without a user keep working.

- `ForUser(userId, tenantId)` returns a `MongoDBCheckpointStore` over the same collection. It takes a user rather than a
  `MongoDBSessionIdentity`, whose session id the store would ignore: the framework passes one to every call.
- A view's documents have a `user_id`. Queries of a view ask for it, and queries of the store itself ask for none.
- The store's own documents and ids are unchanged. A view's ids use their own marker in the scope hash.
- `tenantId` left out means the options' tenant. A store with a tenant refuses another.
- A view has no views of its own.

### Consequences

- Good, because a user's checkpoints can be kept apart, and found by `user_id`.
- Neutral: `DeleteCheckpointsAsync` deletes what the store or view it is called on can see. No call deletes a session's
  checkpoints across users, or all of one user's.
- Bad, because the indexes don't include `user_id`, so it is filtered after the index. Sessions are rarely shared between users.

## Validation

`MongoDBCheckpointStoreForUserTests` checks that no store or view reaches another's checkpoints.
