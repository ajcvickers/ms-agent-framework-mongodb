---
status: proposed
contact: ajcvickers
date: 2026-12-24
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Give agents RAG through the framework's TextSearchProvider

Applies to the .NET package.

## Context and Problem Statement

`MongoDBRAGContextProvider` was our own `AIContextProvider`, written when the framework had no search provider we could
use. It put each source's name and URL in citation annotations, but chat clients send a message's text and drop its
annotations (checked for both OpenAI clients), so the model never saw a source. It searched only for the current message,
so a follow-up such as "and the blue one?" found little. It had no tool that the model could call.
`Microsoft.Agents.AI`, which the package already depends on through Workflows, ships `TextSearchProvider`, which has the
tool and can search with recent messages.

## Considered Options

- Create the framework's `TextSearchProvider` over `MongoDBRAGProvider`, and delete our class.
- Keep our class, and add the tool, recent messages and a text format to it.

## Decision Outcome

Chosen option: "Create the framework's `TextSearchProvider`", with `MongoDBRAGProvider.CreateTextSearchProvider`. We set
three things and the application can change any of the framework's options:

- **Format.** Each passage is one line of JSON with its source, URL and text. The framework's default marks passages with
  `----` and `SourceDocName:`, which the text of a passage can imitate. A JSON string cannot end itself.
- **Recent messages.** A search before a model call also uses the last three things the user said.
- **URLs.** Only `http` and `https` URLs are passed on. The URL is stored data that a model may repeat and an application
  may turn into a link; for the same reason, characters that could end a Markdown link are percent-encoded. `SearchAsync`
  still returns what is stored.

### Consequences

- Good, because the model can cite its sources, and can search when it needs to.
- Good, because the framework maintains the tool, the search text and the message handling.
- Bad, because the framework logs every failed search before a model call and goes on without passages. ADR 0010 wants a
  wrong index or option to stop the run; now it is only in the log. `SearchAsync` and the `Validate*` methods still throw,
  so an application should call a `Validate*` method when it starts.
- Bad, because the framework logs the whole exception, which can name servers. Our own logging never does.
- Bad, because there is one text per search instead of a content part and an annotation per passage. The complete
  `MongoDBRAGResult` is on each search result for an application's own `ContextFormatter`.
- Neutral: the last questions are in the session, and so in a saved session.

## Validation

`MongoDBRAGTextSearchProviderTests` runs a real agent over a real search index: what the model sees, a passage that
imitates another source, URL schemes, follow-ups, the tool, failures and cancellation.
