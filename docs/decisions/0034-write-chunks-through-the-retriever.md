---
status: proposed
contact: ajcvickers
date: 2026-12-27
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Write chunks through the retriever

Applies to the .NET package. Changes the boundary that left ingestion to samples.

## Context and Problem Statement

The retriever only read. To try it, or to keep its collection up to date, an application had to know the document shape,
embed the text itself and write with the driver, with the same field names and the same embedding model as the options.
A mistake showed up as an empty search.

## Considered Options

- Methods on `MongoDBRetriever` that add whole chunks and delete a source's chunks.
- A separate ingestion component, with reading and splitting.
- Keep ingestion in samples.

## Decision Outcome

Chosen option: "methods on the retriever", because it already has the field names and the embedding model. Reading and
splitting depend on the documents, and stay the application's.

- `AddChunksAsync` embeds and stores chunks. A chunk with an id that exists replaces it. All are embedded before any is
  written.
- Every chunk has a source id, and `DeleteSourceAsync` deletes a source's chunks. A source's name is a title, which can
  change or be shared, so it does not identify it.
- `ReplaceSourceAsync` stores a source's new chunks and deletes its others, for a document that changed (added 2026-12-29,
  L-198). It embeds before it writes, and writes in one transaction: without one, two processes with different versions of a
  document could leave a mixture, or delete each other's chunks. Each marks the source's first stored chunk, so that the two
  conflict even where their chunks are the same. It refuses an empty list, which more likely means a
  document that could not be read.
- Only the text is embedded, not the source's name. An application puts titles into the text where it helps (added 2026-12-29,
  L-202). A separate text to embed was left out: MongoDB embeds one stored field when it makes the embeddings itself, and the
  full-text search and the model need the title as much.
- With `TenantFieldName`, the tenant is given to each call: an ingestion job has no session.
- Writes and deletes stay within the tenant and `MandatoryFilter`, so one retriever cannot add, replace or delete what it
  cannot read. A chunk that the filter would not find is refused before it is embedded. `FilterFactory` is not applied: it
  needs a session.

### Consequences

- Good, because a first working search is a few lines.
- Neutral: replacing a source needs a deployment with transactions, which every deployment with search indexes has.
- Bad, because the library now writes to the RAG collection, and its document shape is something applications rely on.

## Validation

`MongoDBRetrieverChunkTests` and `MongoDBRetrieverChunkArgumentTests`.
