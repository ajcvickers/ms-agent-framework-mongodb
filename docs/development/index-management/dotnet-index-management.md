# .NET Index Management implementation

This document describes implementation-map
[slice 13](../../spec/implementation-map.md) (.NET only), governed by the
[index-management specification](../../spec/features/index-management.md)
and ADR rationale
[0006](../../decisions/0006-make-index-provisioning-explicit.md) and
[0025](../../decisions/0025-set-up-indexes-through-the-components.md). The
ADRs remain proposed and do not override the specification.

## Public boundary

`IMongoDBIndexSetup` (`dotnet/src/MongoDB.AgentFramework/IndexManagement/`) is implemented by
`MongoDBChatHistoryProvider`, `MongoDBMemoryProvider`, `MongoDBAgentSessionStore`, `MongoDBCheckpointStore` and
`MongoDBRetriever`. `MongoDBIndexSetup` calls several at once. What the indexes have to be follows from the options.

| Operation | Mutates? | Notes |
| --- | --- | --- |
| `EnsureIndexesAsync(options)` | Yes, explicit | Creates what is missing, ordinary and search, and the collection if needed. Waits for search indexes by default. **Never changes an existing index**: one that differs is an error that says how. Safe to call concurrently. |
| `ValidateIndexesAsync()` | No | Every required index exists, matches and answers queries; for RAG also the server version that `$rankFusion` and `$rerank` need. |

History, Memory, Sessions and Checkpoints also look once, at first use, for their ordinary indexes by name, and throw
`MongoDBIndexMissingException` naming `EnsureIndexesAsync`. A missing search index only warns (`DiagnoseEmptySearch`).

The index definition and status types are internal. The separate index managers were deleted on 2026-12-27 (L-131):
there is one setup path.

## Shared internal mechanics (no duplication)

Memory and RAG share one implementation under
`dotnet/src/MongoDB.AgentFramework/Internal/IndexManagement/`:

- `SearchIndexSetup` -- creates the missing search indexes of one component, checks them all and waits for them,
  under one deadline.
- `MongoDBSearchIndexes` -- the only code that creates a search index (`FindAsync`, `CreateAsync`, `Classify`,
  `GetDefinition`) plus the `IsAlreadyExists`/`IsCollectionMissing`/`IsUnauthorized` server-error classifiers. Every
  call that can fail takes a `mapException` delegate, so each caller keeps its own exception type for a failure
  (Memory maps an inspection failure to `MongoDBRetrievalException`; RAG maps the same failure to
  `MongoDBCapabilityException`, since an unsupported `$listSearchIndexes` is a deployment gap for RAG). A privilege
  failure is always `MongoDBIndexPrivilegeException`, and a connection failure `MongoDBUnavailableException`
  (L-097, ADR 0027).
- `VectorSearchIndexEquivalence` / `SearchIndexEquivalence` -- pure,
  non-throwing semantic `Compare` functions plus a throwing `Validate`
  wrapper and a `BuildDefinition` function that derives the create
  BSON shape from the definition record exactly once.
- `BoundedExponentialPolling` -- the one bounded exponential-backoff retry
  loop every readiness-polling path uses.
- `MongoDBIndexPrivilegeException` -- a dedicated integration-exception
  category (`MongoDB.AgentFramework/Exceptions/MongoDBIndexPrivilegeException.cs`)
  distinguishing "the connected identity lacks index-management privileges"
  from a generic deployment/capability error, across every operation.

## Equivalence: semantic, order-insensitive, mismatch vs. compatible difference

`VectorSearchIndexEquivalence.Compare`/`SearchIndexEquivalence.Compare` never
compare raw BSON documents structurally. Instead they:

- resolve the vector field by `path`/`type: "vector"` (not array position),
  and every declared `type: "filter"` field by `path` as an unordered set;
- resolve Search text/filter field mappings by dotted path, building and
  reading a nested static `document.fields` tree for a dotted path (never a
  literal dotted BSON key, which Atlas Search field mappings do not support)
  and merging every requirement for the same path -- a mandatory-filter field
  that is independently also a required text field emits both a `string` and
  a `token` mapping entry on that one path, and a multi-category filter
  value (for example an `In` filter mixing string and numeric values) emits
  one mapping array entry per required Atlas Search type -- tolerating either
  a single mapping object or a multi-type mapping array when reading back;
- report an **actionable mismatch** (`MongoDBIndexComparison.Mismatches`,
  which makes `IsCompatible` `false`) only for a difference that changes
  retrieval correctness: a missing/mistyped vector or filter field, a wrong
  dimension/similarity, a field mapped to a type that cannot satisfy a
  `$search.text` query (only Atlas Search's full-text-analyzed `string` type
  is text-compatible; `token`/`autocomplete`/every other type is rejected,
  since none of them changes how `$search.text` itself queries the field),
  or a mandatory-filter field mapped to a type incompatible with its
  operator/value category (exact-match string filters require `token`, not
  `string`; range filters require an orderable `number`/`date`/facet type
  matching the value's category);
- report a **compatible difference** (`CompatibleDifferences`, which never
  affects `IsCompatible`) for something that does not change retrieval
  behavior, for example an extra declared Vector Search filter field beyond
  what this definition requires, or a server-added default key.


A Vector Search comparison with `expected.Similarity == null` (used by
Hybrid's vector branch) intentionally skips the similarity check entirely --
a mismatched similarity metric there does not break `$rankFusion`
correctness the way it would for a raw-score-based caller.

### Dynamic Search mappings are a documented limitation, not an inferred change

A Search index with `mappings.dynamic == true` (or an object form of
`dynamic`) indexes every field automatically and `listSearchIndexes` provides
no per-field enumeration to validate against. `SearchIndexEquivalence`
**never** invents an automatic mapping change or silently assumes
compatibility to work around this: it treats a dynamic mapping's *declared*
field coverage as satisfied (there is nothing to statically disprove), but
surfaces `SearchIndexComparisonResult.DynamicMappingFieldsUnverified = true`
whenever `MandatoryFilter` references at least one field, so callers know
per-field operator/value-type compatibility could not be confirmed. Explicit,
non-dynamic application mapping configuration (`BuildDefinition`, used by
`EnsureIndexesAsync`) is required wherever exact
per-field mapping validation matters.

## Index state machine, polling, and errors

`MongoDBIndexStatus` is `Missing` / `Building` / `ReadyNotQueryable` / `Ready`
/ `Failed` -- a strict superset of the specification's state machine, adding
`ReadyNotQueryable` for the transient window between server status `READY`
and `queryable == true` actually becoming true. `MongoDBSearchIndexes.Classify`
is the single place that derives this from an inspected index document (or
`Missing` for a `null` document).

`BoundedExponentialPolling.RunAsync` is the one polling loop
`EnsureIndexesAsync` uses when it waits: a monotonic
`Stopwatch`-based deadline, a delay that doubles from an initial interval up
to a capped maximum (and is never allowed to overshoot the remaining
deadline), and a caller-supplied `isTransient` predicate that decides which
failures should keep polling ("not ready yet") versus fail immediately (a
mismatch, or a terminal `Failed` build via `MongoDBIndexFailedException` --
see above -- which polling can never resolve; a Failed index is therefore
always surfaced after exactly one inspection, never retried toward the
timeout). Each attempt receives a token linking the caller's own
`cancellationToken` with a fresh per-attempt deadline set to the *remaining*
overall budget, so a single hung MongoDB call can never keep the loop (or
that request) alive past the overall `timeout`, even if the call itself
never observes cancellation promptly. The two cancellation causes are kept
distinct: the caller's own token being cancelled always propagates
immediately as `OperationCanceledException`, while the per-attempt deadline
alone elapsing (whether between attempts or because an individual attempt
outlived its share of the remaining budget) is instead treated as the
bounded-timeout condition, preserving the last real transient exception (for
example the last `MongoDBIndexNotReadyException`) as `MongoDBTimeoutException`'s
inner exception rather than replacing it with a generic, less useful
`TimeoutException`.

`EnsureIndexesAsync` is idempotent under concurrent callers: `MongoDBSearchIndexes.CreateAsync` treats another
caller having created the identically named index first (server error 68) as success, and whatever is there is then
checked.

The server accepts a search index only on a collection that exists. When it rejects the index because the collection
is missing (server error 26), setup creates the collection with default options and tries once more. It never
attempts that when the collection exists, so a provisioner without the `createCollection` privilege only needs it for
a missing collection. Create the collection first if it needs its own options.

Without waiting, a new index that the listing does not show yet is not an error.

## Errors, privileges, and observability

Setup and validation raise the package's integration exceptions (`MongoDBIndexMissingException`,
`MongoDBIndexMismatchException`, `MongoDBIndexNotReadyException`, `MongoDBIndexFailedException`,
`MongoDBIndexPrivilegeException`, `MongoDBTimeoutException`), keeping the driver exception as `InnerException`.
`OperationCanceledException` is never caught as an operational failure. No log statement or exception message includes
secrets, connection strings, embeddings, raw index command responses or user-bearing filter values.

## Least-privilege guidance

| Role | Required operation categories |
| --- | --- |
| Application | Read/write/aggregate on its collections, Search query permissions, `listIndexes` (the first-use check), `listSearchIndexes` (`ValidateIndexesAsync`, hybrid searches and `DiagnoseEmptySearch`), and `buildInfo` for hybrid search and reranking |
| Setup (deployment tooling) | List and create indexes and search indexes on approved collections, plus `createCollection` when the collection does not exist yet |
| Integration tests | Create/drop test-prefixed collections and indexes in an isolated database |

Only the setup identity should have the privileges that create indexes. Exact built-in or custom MongoDB roles must be
verified against the target deployment before package publication; this has not been done.

## Verification

Tests are under `dotnet/tests/MongoDB.AgentFramework.Tests/` and run on Atlas Local:
`IndexManagement/IndexSetupRealServerTests.cs` (every component), `RAG/MongoDBRetrieverIndexSetupRealServerTests.cs`
(each search mode), `IndexManagement/SearchIndexSetupFaultTests.cs` (rival creators, BUILDING and FAILED listings,
deadlines, cancellation, server errors and a missing collection, through `FaultInjector`; only an index listing is
ever replaced), `IndexManagement/UnreachableServerTests.cs` and `Observability/SearchIndexSetupTelemetryTests.cs`.

`dotnet/tests/MongoDB.AgentFramework.Tests/Internal/IndexManagement/SearchIndexEquivalenceTests.cs`
adds build-then-validate roundtrip coverage for nested dotted-path mappings,
merged text+filter requirements on the same path, multi-category filter
mapping arrays, and the restriction of text-compatibility to the `string`
type only. `.../BoundedExponentialPollingTests.cs` covers the shared polling
loop directly: transient retry/backoff, non-transient fail-fast, the stable
last-transient-exception preserved as timeout context, caller-cancellation-
vs-timeout distinction, and a per-attempt deadline bounding a hung attempt
that never itself observes cancellation. `ConstructorTests.cs` covers the
constructors. Setup has not been validated against a real MongoDB Atlas deployment.

The runnable sample is `dotnet/samples/IndexManagementQuickstart`: setup, then validation, for a Memory provider and a
hybrid RAG provider.

Validated commands are recorded in the implementing change. Real MongoDB Atlas
Search/Vector Search index behavior is not claimed: the tests run on Atlas
Local, and the sample needs `MONGODB_URI`.
