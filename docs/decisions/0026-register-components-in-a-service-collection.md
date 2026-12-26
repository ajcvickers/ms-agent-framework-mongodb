---
status: proposed
contact: ajcvickers
date: 2026-12-26
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Register the components in a service collection

Applies to the .NET package.

## Context and Problem Statement

A .NET application, above all a web host, builds its services from a service collection. The package offered constructors
only, so each application wrote the factories, the options binding and the startup setup itself (R-039).

## Considered Options

- A registration layer in the main package.
- The same layer in a separate package.
- A root object that creates every component and is registered once.

## Decision Outcome

Chosen option: a registration layer in the main package. The constructors stay.

- **`AddMongoDBAgentFramework(...).Add*(...)`** registers each component as a singleton of its own type, keyed when it is
  given a name, and as an `IMongoDBIndexSetup`. The Agent Framework base types are not registered: several components share
  them.
- **Options are standard .NET options,** so configuration binds through `Configure<T>`.
- **Nothing runs at startup unless asked.** `EnsureIndexesOnStartup` or `ValidateIndexesOnStartup` opts in. A store that was
  never set up already says so at its first use ([ADR 0025](0025-set-up-indexes-through-the-components.md)).

### Consequences

- Good, because a host registers everything in a few lines, and nothing about the types changes.
- Good, because one call sets up or checks all of them.
- Bad, because the package depends on the Options and Hosting abstractions, which Agent Framework does not bring.
- Bad, because a separate package would need its own versioning and checks, which is why it was not chosen. Applications that
  never use a service collection carry the two dependencies too.

## Validation

`RegistrationRealServerTests` and the support app, whose tests build its store from the registration.
