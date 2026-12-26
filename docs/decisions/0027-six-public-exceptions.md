---
status: proposed
contact: ajcvickers
date: 2026-12-26
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Six public exception types

Applies to the .NET package.

## Context and Problem Statement

The package had one exception type for each thing it could be doing when something failed: retrieval, persistence,
embedding, mapping, connection, timeout and six index conditions. The same unreachable server was reported as a different
type by each operation, so a caller could not write one handler for it. Bad arguments were configuration exceptions.

## Considered Options

- Keep the types and add a common marker for transient failures.
- Few public types, chosen by what the caller can do about the failure.

## Decision Outcome

Chosen option: few public types.

- `MongoDBAgentFrameworkException` is the base and has `IsTransient`.
- `MongoDBConfigurationException`, `MongoDBConcurrencyException`, `MongoDBCapabilityException`, `MongoDBIndexException`
  (with `Reason`) and `MongoDBUnavailableException` (connection and timeout) are the others.
- Bad arguments are `ArgumentException`. A run without an identity is `InvalidOperationException`.
- The former types remain as internal subclasses, because telemetry and the fail-open policy tell them apart.

### Consequences

- Good, because one `catch` covers an unreachable server, whatever was being done.
- Good, because bad arguments look as they do elsewhere in .NET.
- Bad, because a caller can no longer tell an embedding failure from a failed read by its type.
- Bad, because telemetry records an unreachable server as `unavailable`, not as `retrieval` or `persistence`.

## Validation

`ExceptionContractTests` pins the public types and what is raised for an unreachable server and bad arguments.
