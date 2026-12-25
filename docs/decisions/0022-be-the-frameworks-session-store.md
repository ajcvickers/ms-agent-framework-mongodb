---
status: proposed
contact: ajcvickers
date: 2026-12-24
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Be the framework's session store

Applies to the .NET package.

## Context and Problem Statement

Agent Framework has had an experimental `AgentSessionStore` in `Microsoft.Agents.AI.Abstractions` since 1.22. Its web hosts
(AG-UI, A2A and OpenAI Responses) load and save sessions through it. `MongoDBAgentSessionStore` was written before that and
did not implement it, so it could not be given to a host. The contract has no versions, no expiration and no listing, and
its key is a session id with named partitions instead of our `MongoDBSessionIdentity`.

## Considered Options

- Derive `MongoDBAgentSessionStore` from `AgentSessionStore`, and keep its own methods.
- Give hosts an adapter over the store, as a separate class.
- When two requests load the same session and both save it: fail the second save, or let the last one win.

## Decision Outcome

Chosen option: "Derive from `AgentSessionStore`, and keep its own methods", with the second save failing.

- **Whose session.** A host puts the caller's isolation key in the partition `isolation`, and it becomes the user. The
  agent's partition, `agentId`, must be equal to the store's `AgentId`. Any other partition is an error, so a store never
  ignores a part of the key. `MapSessionKey` replaces these rules, for an isolation key that also names a tenant for example.
- **Two saves.** Every save writes a new random id, and the store remembers it for each session it hands out, beside the
  session and not in it. A save under the same key fails if somebody else stored or deleted the session since. A save
  under another key is not checked. The version is not enough for this: it starts again when a session is deleted and
  created again, and neither is the content: two turns can leave equal sessions behind (L-111). An attempt's id is remembered before the write, so a save whose reply was lost does not block later ones.
- **Which conversation.** The OpenAI Responses host loads a session by the previous response's id and saves it by the new
  one's. A session loaded through the contract therefore keeps the conversation id it started with, as long as the user
  and tenant are the caller's. Otherwise its History would be empty on the next turn. The store's own `GetAsync` still
  sets exactly the identity it is given.

### Consequences

- Good, because a host needs only `WithSessionStore(store)`, and History and Memory then know the user.
- Good, because a lost update is reported, like everywhere else in this package.
- Bad, because the framework's own stores let the last save win, and its hosts save after they have streamed the answer.
  The AG-UI host then drops the connection of the request that lost, instead of sending an error event.
- Bad, because two responses that continue the same earlier one share its History, so each sees the other's messages. The
  framework wants such branches kept apart; only their session state is.
- Neutral: every agent needs its own store, and a session of another agent is refused. The hosts name the agent since 1.29,
  which is the oldest version we support (L-110).
- Bad, because the contract is experimental. If a framework version adds an abstract member, the class cannot be loaded
  until we ship an update. The weekly compatibility build shows it, once this code is on the default branch, where GitHub runs it.
- Neutral: `isolation` is the hosts' name for that partition and not a public constant. If it changes, requests fail with
  a message that names the new partition; they do not fall back to a shared session.
- Neutral: the framework's methods take the agent on every call, as ours do (R-042).

## Validation

`MongoDBAgentSessionStoreFrameworkTests` makes the hosts' calls in their order. The store was also run behind the real AG-UI
and OpenAI Responses hosts of 1.28 and 1.29; those packages are previews, so the test project does not reference them.
