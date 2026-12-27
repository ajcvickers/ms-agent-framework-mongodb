---
status: proposed
contact: ajcvickers
date: 2026-12-24
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Take identity from the session

Applies to the .NET package.

## Context and Problem Statement

Agent Framework expects one agent, with one set of providers, to serve every conversation. Chat History took its session from the options, so an application needed a provider per conversation. The Session Store took the user from the options, so it needed a store per user. Memory called a function for each run. Each had its own idea of a tenant and a user: History had no user, and Memory no tenant.

Where does a provider learn whose conversation a run belongs to?

## Considered Options

- An identity that the application sets on the session, which every provider reads.
- A function in each provider's options that maps a session to an identity, as Agent Framework's own Cosmos DB and vector store providers have.
- Identity in the options, as before.

## Decision Outcome

Chosen option: "an identity that the application sets on the session", because it is said once, in the one place where the caller is known, and the providers cannot disagree about it.

- `MongoDBSessionIdentity` holds the session, the optional user and the optional tenant. `session.SetMongoDBIdentity(...)` sets it. The application and the agent stay in the options.
- The identity is always the caller's. The Session Store replaces whatever was stored with the identity it was called with.
- No provider guesses. A run without an identity fails, and so does Memory without a user. Memory without a tenant or an agent reads only memories stored without one. Since 2026-12-24 (L-107) that holds for every `MongoDBMemoryScope`, for the user as well, and in the methods that are called directly; reaching everyone's is explicit (`AnyUser`, `AnyAgent`, `AnyTenant`).
- Methods that are called directly take the identity, or for Memory a scope, as an argument.
- Memory can still take a function (`StateFactory`), for memories that do not belong to one user.
- The Session Store lists the most recently saved sessions first, for the user and tenant given in the call.
- The old options are removed, not kept beside the new way: nothing has been released.

Checkpoints are not included. The framework gives a checkpoint store only a session id, so its tenant and workflow stay in the options. ([ADR 0030](0030-give-a-checkpoint-store-a-view-per-user.md) adds a per-user view of the store.)

### Consequences

- Good, because one agent, one provider of each kind and one session store serve every user.
- Good, because History now keeps users apart, and Memory keeps tenants apart.
- Bad, because an application that restores a session without the Session Store must set the identity again, or it trusts the stored one. ([ADR 0029](0029-act-only-on-an-identity-the-application-set.md) changes this: such a run now fails.)
- Bad, because Agent Framework creates the sessions of agents that it hosts in a workflow, and the application cannot set an identity on those. An agent used as a tool has the same problem unless the application passes it a session.
- Neutral: messages saved with a user get a different scope hash from those saved without one. Without a user the hash is unchanged, and still the one Python writes.
- Neutral: Python trims session ids in History; .NET uses them exactly as given.
- Neutral: the Memory index has a new filter field, `tenant_id`, and the Session Store a new index, `session_recent`. On an existing database, `EnsureIndexesAsync` adds the second, and the Memory index must be updated or created again.

## Validation

Tests run one provider for several users and tenants that share session ids, load a session that was stored with someone else's identity, and check that a run without an identity makes no server or model call.
