---
status: proposed
contact: ajcvickers
date: 2026-12-27
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Filter each search by its request

Applies to the .NET package.

## Context and Problem Statement

A retriever had one filter, fixed when it was made, so an application with many tenants or users needed a retriever and an
agent for each (R-036). The framework's search delegate is given the query and nothing else.

## Considered Options

- Options that are applied to every search: the tenant of the session's identity, and a factory that is given the session.
- A retriever per request, made by the application.
- A callback that replaces the whole filter.

## Decision Outcome

Chosen option: "options applied to every search", because one retriever and one agent serve everyone, and nothing a
request adds can widen a search.

- `TenantFieldName` limits every search to the tenant of the session's identity. A search without one fails. A restored
  identity is not used unless `TrustStoredIdentity` is set (ADR 0029).
- `FilterFactory` and the `filter` of a `SearchAsync` call add to `MandatoryFilter`, never replace it.
- The session is the run's (`AIAgent.CurrentRunContext`), or the one passed to `SearchAsync`.
- A per-request filter can use only fields that are declared (`FilterFieldNames`, the tenant and the mandatory filter).
  Index setup maps a declared field for a filter value of any kind.
- A filter is applied to what `$search` found as well, by a `$match`: `$search` compares as its index says (R-119), and
  excludes nothing for a field that the index does not map for filtering (R-118).

### Consequences

- Good, because a missing tenant or an undeclared field stops the search and says so.
- Neutral: a search before a model call that fails leaves the model without passages; the framework logs it (ADR 0021).
- Bad, because the application names the fields it filters on, also for an index it made itself.
- Bad, because an agent inside a hosted workflow has sessions of its own, so the identity has to be set on them.

## Validation

`MongoDBRetrieverPerRequestTests` and `MongoDBRetrieverExclusionFilterTests` run every search mode against a real server.
