---
status: proposed
contact: ajcvickers
date: 2026-12-25
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Create everything from a database, and own nothing

Applies to the .NET package. Supersedes [ADR 0005](0005-fix-resource-ownership-at-construction.md) there.

## Context and Problem Statement

Each provider and store could be created from a connection string, a client, a database or a collection, most of them with
and without a logger: 52 public constructors. The ones that took a connection string created a `MongoClient` and disposed it,
which made every type `IAsyncDisposable`.

That ownership had no effect. In the MongoDB driver, clients with the same settings share one set of connections for the life
of the process, and `MongoClient.Dispose` does not close them.

It did have costs. A dependency injection container that is disposed synchronously throws for a type that is only
`IAsyncDisposable`, and none of the options could come from configuration, because the records had `required` and `init`
members and the collection name was a constructor argument.

## Considered Options

- Keep every way to create a provider, and add `IDisposable`.
- One constructor that takes an `IMongoDatabase`.
- A root object that creates the providers.

## Decision Outcome

Chosen option: one constructor that takes an `IMongoDatabase`.

- **One public constructor per type:** the database, the embedding generator where one is needed, the options, and an optional
  `ILoggerFactory`. An application that has a connection string writes `new MongoClient(uri).GetDatabase(name)`.
- **Nothing is disposable.** The caller keeps the client and the embedding generator.
- **Options are classes with setters,** like Agent Framework's own, and are copied and checked when the provider is created.
  The collection name is an option with a default, except for RAG.
- **The same thing has the same name:** `Retention`, `MaxResults`, `VectorIndexName`, `VectorDimensions`, `StorageInput...Filter`.
- **The embedding generator says how many dimensions there are,** unless the options do.
- **Constants are not public,** because a caller would keep the old value after an upgrade.
- **A checkpoint page token is not signed.** It only says where a page ended. The query is limited to the store's scope and
  the caller's session, so a changed token can only start the same list elsewhere.

### Consequences

- Good, because there is one way to do it, and dependency injection and configuration can use it.
- Good, because nobody has to make, store and share a signing key for a method they may never call.
- Bad, because a wrong or missing required option is found when the provider is created, not by the compiler.
- Bad, because an application cannot hand over a collection with its own read or write concern. It can set them on the database.
- Neutral: Agent Framework's Cosmos DB provider does own its client, but closing that one does close connections.

## Validation

`ConstructorTests`: the constructors of every public type, null and invalid arguments, the collection that is written to, the
number of dimensions, and that no type is disposable.
