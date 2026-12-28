---
status: proposed
contact: ajcvickers
date: 2026-12-28
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Let an application show and delete a user's data

Applies to the .NET package.

## Context and Problem Statement

A user of an application that remembers them should be able to see what is remembered and delete it. Memory listed no
text, so there was nothing to show. History cleared one session at a time, and an application had to know every session
id. The Checkpoint Store deleted one session at a time. Memory stored every eligible message as it was (R-075, R-076).

## Decision Outcome

- Memory's `ListAsync` returns the text and the message id. A scope reaches only what it names, so this shows no one
  else's words. The listed type is `MongoDBMemoryEntry`.
- Memory deletes by message id and by creation time, within the same limits on how wide a scope may be as `ClearAsync`.
- History clears every session of one user, within the provider's application and agent, one session at a time.
- A user's view of the Checkpoint Store deletes all its checkpoints and sequence counters.
- The Session Store gets nothing new: it already lists a user's sessions and deletes each.
- Memory gets an optional maximum message length, and skips a longer message.
- No hook to reshape what Memory stores. The framework's storage filters already return the messages to store, and Memory
  checks what they return. Context providers' messages are kept from the filter, so a filter that builds new messages
  cannot make them memories. A hook of our own would be a second way to do the same, and the 2026-12-17 assessment found
  that one as proposed upstream broke eligibility and repeat detection.

### Consequences

- Good, because "what we remember" and "delete my data" are a few calls.
- Neutral: there is no single call for all stores. They have separate scopes, and an application can have several agents
  and workflows.
- Neutral: none of the deletes is atomic with runs in progress, which can store again.
- Bad, because the Checkpoint Store needs one more index.

## Validation

`MongoDBMemoryUserDataTests`, `MongoDBChatHistoryClearUserTests`, `MongoDBCheckpointStoreDeletionTests` and
`DeleteUserDataTests`.
