---
status: proposed
contact: ajcvickers
date: 2026-12-27
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Act only on an identity the application set

Applies to the .NET package. Changes part of [ADR 0019](0019-take-identity-from-the-session.md).

## Context and Problem Statement

The identity is part of a session's state. A session restored by anything but the Session Store (another framework store,
`DeserializeSessionAsync`, a workflow checkpoint) came back with the user and tenant in the stored bytes, and the providers
acted on them. Whoever could write those bytes chose whose data was read, and forgetting to set the identity again was silent.

## Considered Options

- Refuse an identity that was only restored, unless the application says it trusts stored state.
- Keep the user and tenant out of the serialized session. The Session Store needs them, to keep a conversation id only for
  the same user and tenant.
- Keep trusting it and warn in the documentation.

## Decision Outcome

Chosen option: "refuse it", because the failure is visible and safe.

- `SetMongoDBIdentity` marks the identity object as set in this process. Nothing about the mark is serialized.
- The Chat History and Memory hooks require the mark. `GetMongoDBIdentity` still returns a restored identity.
- `TrustStoredIdentity` on each provider's options turns the check off.
- The Session Store sets the identity on every load, so its users see no difference.

### Consequences

- Good, because tampered or stale session state cannot choose a user without the application's say.
- Neutral: a workflow host sets the identity from a `DelegatingAIAgent`, on create and on restore, or trusts its
  checkpoint storage.
- Bad, because an application that restored sessions itself and relied on the stored identity fails until it does one of
  the two.

## Validation

`RestoredIdentityTests` covers both providers, the Session Store, and a hosted workflow resumed from a checkpoint.
