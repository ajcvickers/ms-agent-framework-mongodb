---
status: proposed
contact: ajcvickers
date: 2026-12-27
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Report what a run recalled through an ambient scope

Applies to the .NET package.

## Context and Problem Statement

An application that shows what an answer came from needs the memories and passages a run used, with their scores and the
text searched for. Memory scores were only on the content of a message sent to the model, the query was nowhere, and a search
the model asked for as a tool returned only text to the model. One provider serves every user, so whatever reports a search
must say whose run it belongs to, and the RAG search delegate is given no session.

## Considered Options

- A report the application opens around a run, found by the search through the asynchronous flow.
- A callback on each provider's options.
- No new API: document where the scores already are.

## Decision Outcome

Chosen option: "a report around a run", because the application needs no setup on its providers and cannot mix up users.

- `MongoDBRunReport.Start()` opens a report; `MemoryRecalls` and `Retrievals` list the searches made while it is open.
- A search is listed with what its caller got. The automatic Memory recall lists what the model was given.
- Reports nest, and a search is listed in each one open around it, so an outer log and an inner panel both see it.
- A failed search is not listed. Adding failures later breaks nothing.

### Consequences

- Good, because tool searches and agents inside hosted workflows are included.
- Neutral: History, sessions and checkpoints are not listed; they are not searches.
- Bad, because what is ambient is not visible in a signature. A report started by an `async` helper collects nothing for its
  caller, and one started in an iterator loses the searches made after the first `yield`, unless it
  reads the run through `Follow`.

## Validation

`MongoDBMemoryRunReportTests` and `MongoDBRetrieverRunReportTests` run agents against a real server, at the same time, as a
tool and inside a hosted workflow.
