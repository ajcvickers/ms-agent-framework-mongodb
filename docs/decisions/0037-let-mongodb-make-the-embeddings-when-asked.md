---
status: proposed
contact: ajcvickers
date: 2026-12-28
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Let MongoDB make the embeddings when asked

Applies to the .NET package.

## Context and Problem Statement

A `vectorSearch` index can embed text itself (`autoEmbed`), and a query against it is text. An application then needs no
embedding generator, which is the hardest part of setting up Memory or RAG (ABX-107, R-079). MongoDB does it by sending the
text to Voyage AI's models, and bills for the tokens.

## Decision Outcome

- `AutoEmbedModel`, a string, on the Memory and the retriever options. With it the embedding generator can be null, no vector
  is stored, index setup makes an `autoEmbed` index on the text field, and a search sends its text.
- Off unless set, and never inferred from a missing generator: it sends users' text to another service and costs money.
- No list of models. The server knows its own, and refuses another when the index is created, which is reported as a
  `MongoDBCapabilityException` that names the model.
- `VectorDimensions` and `Similarity` go into the index when they are set, and are then compared. Otherwise the model decides.
- An option, not another provider or constructor, because everything else about Memory and RAG stays the same.
- An index with the application's own vectors is not changed over: setup refuses it, as it does any index that differs.
  Another index name embeds the same collection.
- Setup and validation wait for the server to say READY, as for every other index. On Atlas Local 9.0.9 an index over
  existing documents can stay BUILDING for about a minute after it is complete, because the server looks only once a minute.
  Taking a search that answers for ready, as first planned, was wrong: during the build a search finds what is embedded so
  far, 101 and then 1,640 of 3,000 documents when it was tried.

### Consequences

- Good, because Memory and RAG work with a database and a chat model alone.
- Good, because a memory or chunk that is edited or deleted in the collection is embedded again or forgotten by MongoDB, and
  its embedding with it.
- Neutral: storing no longer waits for a model. A failure to embed shows in the index, not in the call that stored.
- Bad, because creating the index embeds, and bills for, everything in the collection.
- Bad, because Atlas Local 8.0 and 8.3 accept such an index and never build it, so there setup ends in a timeout.

## Validation

`MongoDBMemoryAutomatedEmbeddingTests`, `MongoDBRetrieverAutomatedEmbeddingTests` and `AutomatedEmbeddingIndexTests`. The first
two run on Atlas Local with `VoyageStandIn` in place of the paid service: the server, the index and the search are real.
Real Atlas and the real service have not been tried.
