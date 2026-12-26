---
status: proposed
contact: ajcvickers
date: 2026-12-26
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Set up indexes through the components that use them

Applies to the .NET package. Supersedes [ADR 0016](0016-keep-index-facades-in-runtime-packages.md) there.
[ADR 0006](0006-make-index-provisioning-explicit.md) still holds: nothing creates an index on its own.

## Context and Problem Statement

Each type needed its own setup calls, two of them for Memory. RAG's indexes were created through a separate manager whose
definition had to repeat what the provider's options already said, and most search modes had no validation on the provider.
A store that was never set up worked, without unique or expiry indexes, and a search against a missing index found nothing
without saying why.

## Considered Options

- Keep the index managers and definitions public, and add one setup call to each type.
- One setup interface on the types themselves, with the managers internal.

## Decision Outcome

Chosen option: one setup interface, with the managers internal.

- **Every type implements `IMongoDBIndexSetup`:** `EnsureIndexesAsync` and `ValidateIndexesAsync`, with what the indexes
  have to be taken from its options. `MongoDBIndexSetup` runs several at once.
- **An existing index is never changed.** One that differs is an error that says how, and the person who runs setup changes
  it, or drops it and runs setup again. There is no public update.
- **A store that was never set up says so at its first use.** It looks once for its ordinary indexes by name. A missing
  search index only warns (`DiagnoseEmptySearch`, on by default), because a search can be empty for good reasons.

### Consequences

- Good, because setup and use cannot disagree about an index, and there is one thing to call.
- Good, because forgetting setup is found at once.
- Bad, because an application cannot manage an index that no component of this package would create, or drop one. It uses the
  driver for that.
- Bad, because setup needs the component, and so an embedding generator or the number of dimensions, although it embeds
  nothing.
- Bad, because the runtime identity needs `listIndexes` for the first-use check. Without it the check is skipped.

## Validation

`FirstUseIndexCheckRealServerTests`, the setup and validation tests of each type, and the `IndexManagementQuickstart` sample.
