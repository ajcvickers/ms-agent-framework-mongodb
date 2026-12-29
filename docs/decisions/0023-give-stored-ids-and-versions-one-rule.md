---
status: proposed
contact: ajcvickers
date: 2026-12-25
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Give stored ids and versions one rule

Applies to the .NET package.

## Context and Problem Statement

What a document is called and which version it has are the two things that cannot be changed after a release. Until now each
feature had its own way:

- Chat History and Memory made their ids from text that the driver's `ToJson` or a `|` between values produced. A global
  driver setting could change the first, and a value that contains `|` could imitate another scope in the second.
- A message without an id was identified by a position (History) or a random id (Memory) that the provider kept in the session
  to recognise a retry. That cost a lot of code, covered few cases, and made a turn that a client sent again fail as "partly
  stored".
- A stored session could not even be deleted when its version was unknown, and it had a second version, `framework_version`,
  that nothing ever raised.

## Considered Options

- For a message without an id: keep recognising retries through the session, treat it as new each time, or identify it by its
  content.
- For a document of another version: refuse everything, refuse only to read it, or read it as well as possible.

## Decision Outcome

- **Ids** are the SHA-256 of the values that identify the document, each with its length in front (`StoredId`). The checkpoint
  store already did this. The session store keeps its older form, because its input cannot be ambiguous and it depends on no
  setting.
- **History:** a message with an id is stored once, whatever it is sent with. One without an id is always new.
- **Memory:** a message without an id is identified by its scope, role, author and text. Storing it again only moves its
  expiry on.
- **Nothing is kept in the session** or in the provider between saves. (History now keeps the calls that wait for an
  approval in the session: [ADR 0031](0031-leave-out-tool-calls-that-can-no-longer-be-answered.md). Ids still need nothing
  kept.)
- **Versions:** a document whose `schema_version` is not the package's own is not read, and the error names both versions and
  what to do. It can be listed, deleted, cleared and replaced as a whole. Fields the package does not know are ignored, so
  the version is raised only when older packages could no longer read a document correctly. There is no
  `framework_version`.
- **Memory** has a `schema_version` too, starting at 1. A search leaves out a memory of another version with a warning instead
  of failing, because an agent can go on without it, and a list still shows it, so that it can be deleted. A memory without
  a version is from an earlier build and is read as version 1.
- **One stored document of each kind** is in the tests, in `Fixtures/stored`. The tests compare what is written with it, and
  read and continue it.

### Consequences

- Good, because a turn can be sent again after a failure, with or without the same answer.
- Good, because repeated statements no longer fill the results of a memory search.
- Good, because an application can always get rid of a document it cannot read.
- Bad, because a save repeated after a lost reply stores messages without an id again. Agent Framework 1.29 hands each batch
  over once, so only an application that repeats a save itself meets this.
- Bad, because a turn sent again keeps both answers in the history.
- Bad, because memories of another version still take up places in a search: the vector index does not filter on the version.
- Neutral: History's ids and version change (6), and so do Memory's ids. Nothing has been released.

## Validation

`StoredFormat` in the tests, with ids that a separate program computed as well. Tests also cover turns sent again, two writers
at once, values that try to imitate another scope, and each operation on a document of another version.
