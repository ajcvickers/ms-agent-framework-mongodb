# Working in the .NET package

Inner-loop notes for coding agents (and humans) on `dotnet/`. Commands run from `dotnet/`. Times are wall time on
a warm machine (Apple silicon), measured 2026-12-10.

## Test loops

Fast loop: unit tests and double-based tests only, no Docker, about 5 to 7 s.

```bash
dotnet test MongoDB.AgentFramework.slnx --framework net11.0 --filter "Category!=Integration"
```

To prove the fast loop needs no Docker, run it with the Docker sockets blocked (macOS; the process can't connect to
`/var/run/docker.sock` or anything under `~/.docker`). `DOCKER_HOST=unix:///nonexistent` does NOT work: Testcontainers
falls back to `/var/run/docker.sock` when that endpoint is missing, so a container still starts. Put this in a file
outside the repo (for example `/private/tmp/nodocker.sb`) and run the loop under it; an integration test then fails fast
with "MongoDB is not available" and `docker events` shows no container:

```
(version 1)
(allow default)
(deny network-outbound (remote unix-socket (subpath "/var/run")))
(deny network-outbound (remote unix-socket (subpath "/private/var/run")))
(deny network-outbound (remote unix-socket (subpath "<your home>/.docker")))
(deny file-read* (subpath "<your home>/.docker/run"))
```

```bash
sandbox-exec -f /private/tmp/nodocker.sb dotnet test MongoDB.AgentFramework.slnx --framework net11.0 --filter "Category!=Integration"
```

The fixture prints to stderr when it starts a container: one line with the build (`Atlas Local: <image>, MongoDB <version>`)
and one for the mongot warm-up (below). `dotnet test` hides them unless it runs with `--logger "console;verbosity=normal"`;
or run the test assembly directly (`dotnet tests/MongoDB.AgentFramework.Tests/bin/Debug/net11.0/MongoDB.AgentFramework.Tests.dll -class ...`) to see them.

The fast loop runs the pure unit tests, the rerank-double tests (`RAG/RerankDoubles.cs`) and the tests that need no
server. For Persistence, History, Memory and RAG that means option and input validation, constructors over lazy clients
(`ConstructorTests`), and a few offline tests over `LazyCollection` (a real, never-used client), some behind a
`FaultInjector`. Their behavior tests are `Integration` (`integration-persistence`, `integration-history`,
`integration-memory`, `integration-rag`, `integration-rag-search`, `integration-rag-hybrid`,
`integration-index-management`) and need Docker; `integration-rag` is the trait the CI job `integration-rag-vector` runs.

Order checks: `AF_TEST_ORDER` reorders the tests of each class (`reverse`, or `shuffle:<integer seed>`, same seed same order;
unset or `default` is xUnit's order; anything else fails the run). Classes that share a database (see the integration-test
contract) must pass in any order, so after touching one run, for example,
`AF_TEST_ORDER=reverse dotnet test MongoDB.AgentFramework.slnx --framework net11.0 --filter "Category=Integration"` and the same
with `shuffle:1`.

Full loop: every test on every test target framework, needs Docker, about 3 minutes on `latest` (2 m 42 s measured 2026-12-15, with the three test targets running in parallel; about 4 minutes on a quiet 64-CPU Windows machine and 5 on a busy one, 2026-12-23, with `net472` too).

```bash
dotnet test MongoDB.AgentFramework.slnx
```

Integration tests (`Category=Integration`, including the end-to-end agent tests) run against an
Atlas-local container (`latest` unless `ATLAS_LOCAL_IMAGE` says otherwise), started before the first test when the run includes an integration test, one per test process — so the full loop is safe to run in parallel with other
clones. With Docker unavailable they fail fast with a clear message;
setting `MONGODB_URI` points them at an existing deployment instead (CI's weekly real-Atlas job does this).
Per-feature `--filter` category values: `integration-memory`, `integration-history`, `integration-rag` (the
`integration-rag-vector` job in `.github/workflows/dotnet-integration.yml`), `integration-rag-search`,
`integration-rag-hybrid`, `integration-index-management`, `integration-persistence`, `integration-auto-embed`.

Parallelism: a test process runs at most 16 tests at once (`Infrastructure/TestRunSetup.cs`), or one per logical CPU when
there are fewer. xUnit's own default is one per CPU, which on a 64-CPU machine made so many tests wait for a search index at
once that they ran into their timeouts, and was not faster (R-084). `-- xUnit.MaxParallelThreads=<n>` overrides it for a run.
If index waits time out again, look for `Queued initial syncs` and `numConcurrentInitialSyncs` in the container's log first.

Automated embedding: the container of every run gets its embeddings from `VoyageStandIn`, a local HTTP endpoint that the
fixture starts and the container calls as `host.docker.internal`. The tests (category `integration-auto-embed`) skip
themselves below MongoDB 9, where Atlas Local accepts an `autoEmbed` index and never builds it. The weekly real-Atlas job does
not run them, because there they would call the paid service. `AF_TEST_VOYAGE_API_KEY=<key>` makes the container use the real
service, for all of these tests (never tried: we have no key). An index over documents that are already there can be reported
READY a minute after it is complete, so one of these tests takes over a minute.

TTL tests set the server-wide `ttlMonitorSleepSecs` through `FastTtlMonitor` (serialised; the previous value is restored
whether or not the wait succeeds, and a failed restore never hides a failed wait). While
it is set, a test that expects an expired document to survive next to a TTL index could flake. When `MONGODB_URI` is set
the helper leaves the parameter alone and waits up to a bounded, longer time (that path has never run).

The integration-test contract (`AtlasLocalFixture`, `MongoTestEnvironment` and `RealDatabase` live in `tests/MongoDB.AgentFramework.Tests/Infrastructure/`):

- Tag the test `[Trait("Category", "Integration")]` (plus its per-feature category above).
- `await AtlasLocalFixture.EnsureStartedAsync()` before reading `MongoTestEnvironment.Uri`. When the run includes a test of
  category `Integration`, the fixture starts the container before any test runs, outside the per-test timeouts (bounded at
  5 minutes; a failed start fails the whole run with the fixture's exception), because a cold start (image pull plus
  container start, about a minute on CI) would otherwise count against the first tests' 30 s and 60 s timeouts. A unit-only
  run starts nothing. `AF_TEST_PREWARM_ATLAS` forces it: `1` always starts it there (CI sets this for its integration
  runs), `0` leaves it to the first test that needs it. The fixture also raises the number of indexes the search service
  builds at once from 2 to 16, through a start script that it puts before the image's own (9.x images only; on 8.x it has no
  effect). `AtlasLocalWarmUpTests` fails if a new image ignores that setting. Once its own container is up (not with `MONGODB_URI`), the
  fixture warms the search service with a throwaway vector index and prints
  `Atlas Local warm-up: first vector index queryable after N ms` (the first index on a cold mongot is slow). Its bound is
  2 minutes for a prewarmed start and 15 s for a lazy one, which runs inside the first test and so must leave most of
  that test's budget. A failed or timed-out warm-up prints one line and the run carries on, but
  `AtlasLocalWarmUpTests` then fails, so a broken warm-up shows. `AF_TEST_WARMUP_ATLAS=0` skips the warm-up.
- Get the test database from `RealDatabase` (it starts the container, builds the client and name, and cleans up), not by
  hand with `MongoTestEnvironment.CreateDatabaseName(...)`; `History/HistoryRealServerTestBase`,
  `Memory/MemoryRealServerTestBase` and `RAG/RAGRealServerTestBase` wrap it. Dispose it in `DisposeAsync`. Two kinds:
  - **Shared (the default).** `RealDatabase.ForSharedTestAsync(GetType(), "records", ...)` or `ForTestAsync(GetType())` gives a view over one database and client per test class,
    created by the class's first test and kept for the process. Before each test every collection is emptied with
    `deleteMany({})` (as a command with `maxTimeMS`) and its indexes, views and search indexes are kept, so a test sees empty collections that already
    have what the class's base setup and its first test created (a later test can't add structure: the drift check below
    stops it). Pass `GetType()`, not `typeof(Base)`: a base class passing its own type would make parallel derived classes
    share one database and reset each other's. `ForSharedTestAsync` also creates the named collections if missing; call it
    as the last step of `InitializeAsync` that can leave state behind, because xUnit does not call `DisposeAsync` when
    `InitializeAsync` throws (the helper releases the view when its own work fails, but anything created after it is the
    test's to clean up). Each class is its own xUnit collection, so its tests run serially (classes still run in
    parallel). One view per test at a time. Disposing the view never drops the database.
  - **Fresh.** `RealDatabase.CreateAsync(name)`, or `[FreshDatabase("reason")]` on a test method or class (inherited),
    which makes `ForTestAsync`/`ForSharedTestAsync` return a database of the test's own, dropped in `DisposeAsync`; in that mode the named collections are NOT created (a test that
    needs the collection creates it, as before). Mark
    a test when it changes structure (creates or drops a collection, index, view or search index), exercises the
    search-index lifecycle, can leave a transaction or lock behind (stranded or cancelled transactions), needs a collection
    that does not exist, or asserts a listing or index set. The reason is one short sentence. When unsure, mark it.
- Drift check: closing a shared view compares the database's structure (collections and views with options, full index
  specifications, search-index names and types; not search-index state) with what the class's previous shared test left,
  and fails the test that changed it, naming it (when a view was never disposed, because `InitializeAsync` threw, the check
  runs when the next test opens its view and blames the earlier test by name) and telling it to take `[FreshDatabase]`; the changed structure then
  becomes the baseline. Blind spot: the first shared test of a class defines the baseline and nothing enforces what that is,
  so an unmarked test that creates an index defines it when it runs first and goes unnoticed. After converting or adding to a
  class, run it with `AF_TEST_ORDER=reverse` and with a few `AF_TEST_ORDER=shuffle:<n>` (see Test loops) to expose that.
- `AF_TEST_RESET_TIMEOUT_SECONDS` (a positive number, default 30) bounds the per-test reset and the structure check. A reset
  that times out means an earlier test left a transaction or lock behind, or a collection is too big to empty in time; give
  that test `[FreshDatabase]` rather than raising the limit, except on a slow machine.
- Cleanup: with our own container nothing is dropped (the container goes with the process). Against an external deployment
  (`MONGODB_URI`) the class databases are dropped when the assembly fixture is disposed; the fresh ones are dropped by their
  test. A run against an external deployment that is killed leaves every class database (`aftest_*`) behind, not only the
  ones in flight, because that cleanup runs only when the assembly fixture is disposed.

Atlas Local image: the tests default to `mongodb/mongodb-atlas-local:latest`, and the fixture checks for a newer image and
pulls it when there is one (Testcontainers `PullPolicy.Always`, a `docker pull`: layers download only when the registry
digest differs). If that check fails (offline, rate limit) and the image exists locally, it prints one line saying the container was not created (the failure may be anywhere before creation, not only the pull) and
carries on (only an error returned as an HTTP status is caught: offline, connection refused, rate limit; a pull that fails
mid-stream is not noticed by Testcontainers); with no local image it fails with the "MongoDB is not available" message and the image name. To run another
version, set `ATLAS_LOCAL_IMAGE` to a full image reference, for example
`ATLAS_LOCAL_IMAGE=mongodb/mongodb-atlas-local:8.3.2-20260608T114107Z` (empty means `latest`); a dated tag is never
re-pulled once present. Undated tags (`latest`, `preview`, `8.3.2`) are rebuilt in place, so the tag doesn't say which build
ran: `docker run --rm --entrypoint mongod <image> --version` does. The suite passes on `latest` (9.0.9, mongot 1.80.0 when
this was written), on 8.3.2 (mongot 1.69.0) and on 8.0.40 (Hybrid tests skipped); the override lets any run, local or CI, pin another version.

CI is deterministic: `atlas-local-image.txt` pins a dated tag. PR/push builds (`dotnet-build.yml`), the weekly compatibility workflow and Evergreen (`run-tests.sh`, `run-smoke-tests.sh`, through `evergreen/atlas-local-image.sh`) run integration tests on it unless `ATLAS_LOCAL_IMAGE` is set; the helper fails on an undated tag. Local runs and the code default stay on `latest`. `.github/workflows/dotnet-atlas-local-matrix.yml` runs the integration tests weekly (and on dispatch) on `latest`, 8.3.2, 8.0.40 and `preview`.

To bump the pin:

1. Find the dated tag `latest` points to: `docker pull mongodb/mongodb-atlas-local:latest`, then compare its digest with the dated tags on Docker Hub, or try candidate tags with `docker manifest inspect`.
2. Run the full loop on it: `ATLAS_LOCAL_IMAGE=<that tag> dotnet test MongoDB.AgentFramework.slnx` (a plain run uses `latest`).
3. Edit `dotnet/atlas-local-image.txt`.
4. Refresh "The suite passes on `latest` (...)" above if the versions moved, and log the bump in `docs/worklog.md`.

Open in R-065: a real-Atlas native-rerank smoke test, the R-063 success branch on real Atlas, and the first real runs of the matrix workflow and the Evergreen change.

Atlas Local notes (behaviour that bit the Memory slice; not rules): an identical duplicate `createSearchIndex` is a
no-op (a real "already exists" needs a differing definition); the loser of two overlapping creates of the SAME index
gets "duplicate index names for the same collection" (`MongoDBSearchIndexes.IsAlreadyExists` recognises it); a created
vector index is Building for about a second and then queryable, and a search right after a store can return nothing for
about a second (use the `MemoryRealServerTestBase` helpers; RAG's equivalents are in `RAGRealServerTestBase` and
`RAGSearchHelpers`). Behaviour that differs between 8.3.2 and 9.0.9, and what the tests do about it
(`TestServerVersion` in `Infrastructure/` reads the version once per process):

- Atlas Local 8.0.40 rejects `$rankFusion` (code 224, a server feature flag that is off). A test that needs Hybrid search
  calls `TestServerVersion.SkipWithoutRankFusionAsync()` first; a new one that does not will fail on the 8.0 leg only.
- A search against a vector or search index that is still PENDING fails on 8.3.2 (code 8, "Index ... not initialized" or
  "cannot query search index ... while in state UNKNOWN") and returns nothing on 9.0.9; a search against a MISSING index
  returns nothing on both.
- A dropped vector index keeps answering searches for about a second after it leaves the listing on 9.0.9 (not on 8.3.2):
  `AHitForgetsTheProblemSoALaterDropWarnsAgain` waits until a search finds nothing.
- A search index with `dynamic: { typeSet: ... }` is FAILED on 9.0.9 unless the type set is defined in `typeSets` (8.3.2
  accepted it): `ValidateSkipsFieldEnumerationForADynamicMappingExpressedAsAnObject` defines it.
- After an update to a search index the index is BUILDING with `queryable: true` for about 3 s on 9.0.9, and
  `ValidateHybridSearchCapabilityAsync` requires READY (a search does not): `ValidateClearsAPriorCachedSuccessWhenRefreshFindsAnUnverifiableDynamicMapping` waits for READY.
- `$rerank` is rejected (code 40324) on both. 8.3.2 reports a version below 9, so the provider's gate throws before sending
  it; `latest` reports 9.x, so the gate passes on the real version and the aggregate reaches the server.
  `ValidateRerankCapabilityFailsClearlyBelowMongoDB9` replaces `buildInfo` with an 8.x version, so it does not depend on the
  server version.

Three RAG rerank tests depend only on Atlas Local rejecting `$rerank` (they pass on 8.3.2 and on 9.x local images; on 8.3.2
the version gate throws first and they assert that) and would fail on a real Atlas with Native Reranking enabled, so the
weekly real-Atlas job (which runs `integration-rag` and `integration-rag-hybrid`) is expected to fail on them:
`ARealRerankRejectionFromAtlasLocalIsACapabilityErrorNotAGenericRetrievalFailure`,
`HybridRerankingAppendsRerankAfterRetrievalAndNarrowsToTopK` and
`HybridRerankingPreservesTheFusedScoreAndRawScoreDetailsBeforeRerank`. The tests' 30 s waits for index states are not verified against real
Atlas, where they may need to be longer.

`net472` runtime tests, Windows only and manual: `scripts/run-net472-tests.ps1` runs the `net472` tests. CI's Windows job
runs only `Category!=Integration` and has no Docker. It needs Docker Desktop in Linux-container mode, or `-MongoUri`;
otherwise leave `MONGODB_URI` unset. On Windows a plain
`dotnet test MongoDB.AgentFramework.slnx` runs them as well.

Coverage (coverlet; writes one `coverage.cobertura.xml` per test project and target framework):

```bash
dotnet test MongoDB.AgentFramework.slnx --collect:"XPlat Code Coverage" --results-directory /tmp/af-coverage
```

## CI and packaging scripts

Evergreen runs the scripts in `evergreen/` (see `evergreen/README.md`); they also run locally, from the repository
root, with `MONGODB_URI` unset:

```bash
bash dotnet/evergreen/generate-version.sh                  # e.g. 0.1.0-preview.1-ci.<sha> until a dotnet-v* tag exists
TEST_SUITE=unit bash dotnet/evergreen/run-tests.sh         # unit tests, every test TFM, ~15 s
TEST_SUITE=integration bash dotnet/evergreen/run-tests.sh  # plus integration tests on net11.0 only (Docker), a few minutes
PACKAGE_VERSION=$(bash dotnet/evergreen/generate-version.sh) bash dotnet/evergreen/pack-packages.sh
PACKAGE_VERSION=<same version> bash dotnet/evergreen/run-smoke-tests.sh  # integration tests against the package
bash dotnet/evergreen/atlas-local-image.tests.sh             # shell test of the image-pin helper (no Docker; local only, no workflow runs it)
```

CI runs the integration tests on `net11.0` only (the GitHub build and Evergreen's `run-tests.sh`): several target frameworks at
once start as many Atlas Local containers and test processes, which starved the 4 vCPU hosts (whole groups of unrelated
tests timed out together, R-071, R-074). The unit tests still run on every framework, the weekly `dotnet-atlas-local-matrix.yml`
runs the integration tests on `net10.0`, and `run-smoke-tests.sh` still runs every framework of the
test project against the packed package. Locally `dotnet test MongoDB.AgentFramework.slnx` still runs every framework.

JUnit results go to `dotnet/artifacts/test-results/`, packages to `dotnet/artifacts/nuget/`. The smoke script
temporarily edits the test project and `Directory.Packages.props` and restores them on exit. Releases are
`dotnet-v<version>` tags; signing, NuGet push and SSDLC reports only run on Evergreen.

## Dependencies

The library's runtime dependencies (`Microsoft.Agents.AI`, `Microsoft.Agents.AI.Abstractions`, `Microsoft.Agents.AI.Workflows`,
`Microsoft.Extensions.AI.Abstractions`, `Microsoft.Extensions.Logging.Abstractions`,
`Microsoft.Extensions.DependencyInjection.Abstractions`, `Microsoft.Extensions.Hosting.Abstractions`,
`Microsoft.Extensions.Options`, `MongoDB.Driver`,
and for `net472` only `System.Text.Json`, `Microsoft.Bcl.AsyncInterfaces`, `System.Threading.Tasks.Extensions`,
`System.Diagnostics.DiagnosticSource` and `Microsoft.Bcl.TimeProvider`) are bare versions in `Directory.Packages.props`. A bare version is a minimum with no upper bound: the floor is the oldest version
we compile and test against, and what apps get by default, since NuGet picks the lowest version that satisfies every
constraint. Apps can always take a newer or patched version themselves. There is no runtime version check. Policy (D3,
`docs/worklog.md` L-021):

1. A floor is the lowest version we test that has no known vulnerability.
2. We test at the floors on every pull request. Every Monday,
   `.github/workflows/dotnet-agent-framework-compatibility.yml` tests the latest stable and preview MAF (all
   `Microsoft.Agents.AI` packages at one version), each with the latest stable `Microsoft.Extensions.AI.Abstractions`,
   `Microsoft.Extensions.Logging.Abstractions` and `MongoDB.Driver`, and the latest stable `System.Text.Json` and `net472`-only packages. It
   sets them through the `AgentFrameworkVersion`, `ExtensionsAIVersion`, `ExtensionsLoggingVersion`,
   `MongoDBDriverVersion`, `BclAsyncInterfacesVersion`, `SystemTextJsonVersion`, `TasksExtensionsVersion`,
   `DiagnosticSourceVersion` and `BclTimeProviderVersion` properties, which default to the floors, so the floors don't move.
3. A security fix in a dependency means raising its floor in a patch release.
4. Otherwise a floor moves only when we need a newer API, not on every upstream release. Dependabot version updates are
   ignored for these packages (`.github/dependabot.yml`); test and build packages still get them.

A floor can't be lower than what another floor requires transitively: restore fails with NU1605 (a package downgrade,
an error here). Today Agent Framework 1.29.0 requires `Microsoft.Extensions.AI.Abstractions` 11.0.1 and
`Microsoft.Extensions.Logging.Abstractions` 11.0.0, which set those two floors; the `System.Text.Json` and `net472`-only floors are the
versions Agent Framework 1.29.0 requires on `net472` (11.0.0, and 4.6.3 for `System.Threading.Tasks.Extensions`), except
where a security fix has raised them (`Microsoft.Bcl.AsyncInterfaces` and `System.Text.Json` are at 11.0.1, L-110), and except
`Microsoft.Bcl.TimeProvider` (8.0.1): our own reference, and the lowest version `Microsoft.Extensions.TimeProvider.Testing`
8.10.0 accepts on `net472`, so a lower floor would never be tested. `System.Text.Json` is referenced on `net472` only. On
`net10.0` and later it is part of the runtime, whose patch level decides; a reference to 11.x would make every `net10.0` app
carry the package.

A vulnerable floor fails restore (NuGetAudit, NU1901-NU1904, as errors) and the audit in
`.github/workflows/dotnet-security.yml`. To ship a security fix:

1. Raise the floor in `Directory.Packages.props` to the first patched version (and any floor that version needs).
2. Run the full suite (`dotnet test MongoDB.AgentFramework.slnx`) and the pack and smoke scripts above.
3. Tag a patch release (`dotnet-v<major>.<minor>.<patch+1>`).
4. Log it in `docs/worklog.md`, citing the advisory.

## Rules

- Leave `MONGODB_URI` unset when running tests; each test process starts its own container.
- No test doubles unless testing against the real dependency is extremely hard: use Atlas Local. The only allowed
  doubles beyond those under "Where things live" are `FaultInjector`, its siblings `LostCommitReply` and
  `AttachmentFaultInjector`, and `VoyageStandIn`, all in `Infrastructure/`. `FaultInjector` is a
  forwarding proxy over a real collection that can fail, hang or hook the nth call (before it with `FailBefore`/`OnCall`,
  or after it has completed with `FailAfter`/`OnCallCompleted`), with hooks that can see the call's arguments, and can
  replace a call's result (`ReplaceResult`, `ReplaceResultFromCall`). It also covers search-index calls
  (`SearchIndexes.<Method>`). `ReplaceResult`/`ReplaceResultFromCall` may substitute only a result the server can't be
  made to produce on demand: an unacknowledged `DeleteResult`, a FAILED or long-BUILDING index listing, an empty
  "not yet listed"/"vanished" listing for races,
  a READY-but-not-queryable or STALE listing (`MongoDBRetrieverDiagnoseEmptySearchTests`, `MongoDBRetrieverHybridSearchTests`), an old or unparsable server version
  (`Database.RunCommandAsync`, `buildInfo`), or an index definition the server refuses to hold (a malformed shape it
  rejects at create). It never fakes a success, and each use carries a comment naming what
  it simulates. A hook may also alter a call's argument to force a failure that the real driver or server then reports,
  when that failure can't otherwise be produced (for example an oversized document, to exercise the size backstop in
  `MongoDBChatHistoryDocumentSizeTests` and the Session and Checkpoint size tests); that fakes no success either, and
  carries the same comment. Never run `clock.RunAsync` (it advances the fake clock continuously) over real server
  calls; use the injector's `Reached`/`WaitUntilReachedAsync` plus an `ObservedClock`
  (`Memory/ObservedClock.cs`) handshake.
  `LostCommitReply` wraps a collection, and the client and sessions reached through it, so a transaction commits on the
  server but the caller sees a connection failure; it composes with `FaultInjector`. `AttachmentFaultInjector` (approved
  2026-12-28) is the same for a `MongoDBAttachmentStore`: it forwards to a real GridFS store and can fail, hang, hook or
  break off the nth call, as an application's own blob store would. `VoyageStandIn` (approved 2026-12-28) answers for
  Voyage AI, the paid service that MongoDB's search service calls for an `autoEmbed` index: the server, the index and the
  search stay real. `ModelStandIn` (`tests/IngestionSamples.Tests`, scripted models approved with the plan of 2026-12-27) answers
  for the chat and embedding models that the sample programs call over HTTP. A new double needs the user's
  approval.
- Don't commit with failing tests, or with newly `Skip`ped tests. Every `Skip` cites an `R-NNN` from
  `docs/review-feedback.md`.
- Log every decision and change in `docs/worklog.md`, newest last (format in its header; never reuse or renumber an
  ID).
- A change that overturns an ADR revises or supersedes it in `docs/decisions/` in the same change.
- Don't edit `docs/spec/` for .NET-only changes — the specs are reference only for .NET
  (`docs/spec/README-dotnet.md`).
- Follow `mongo-mevd-provider` (https://github.com/mongodb/mongo-mevd-provider) for build, test and release
  conventions.

## Where things live

- SDK pinned to `11.0.100` by `global.json`. Package versions go in `Directory.Packages.props` (central package
  management; `PackageReference`s are versionless). Shared build settings in `Directory.Build.props`, which also
  strong-names the assembly with the checked-in `MongoDB.Driver.snk` (the MongoDB C# driver's key, public key token
  `94992a530f44e321`). Never change or remove that key: it is part of the assembly identity.
- Library features: `src/MongoDB.AgentFramework/<Feature>/`. The library targets `net11.0;net10.0;net472`.
- `net472` compiles against internal shims in `src/LegacySupport/` (compiler attributes and BCL
  members such as `ArgumentNullException.ThrowIfNull` as C# 14 extension members), wired by
  `eng/LegacySupport.props` and compiled only for `net472`. Use a modern BCL API freely; if the `net472` build
  breaks, add a shim there rather than `#if` in feature code. Test-only shims: `tests/MongoDB.AgentFramework.Tests/LegacySupport/`.
  `TimeProvider` on `net472` comes from `Microsoft.Bcl.TimeProvider`; in library code use `TimeProviderExtensions`
  (`CreateDeadlineSource`, `DelayAsync`), not `new CancellationTokenSource(timeout, provider)` or `Task.Delay(delay, provider, token)`.
- Tests are xUnit v3 on VSTest. `tests/MongoDB.AgentFramework.Tests` targets `net11.0;net10.0`, plus
  `net472` on Windows only (`$(NetFrameworkTfm)`, `tests/Directory.Build.props`); `tests/IngestionSamples.Tests`
  targets `net11.0;net10.0`. To compile the `net472` tests on macOS/Linux (they can't run there), pass
  `-p:NetFrameworkTfm=net472`.
- The Persistence, History, Memory and RAG server doubles are gone (R-050), except one: `RAG/RerankDoubles.cs`, a
  canned-aggregate `DispatchProxy` double for `$rerank`, which Atlas Local rejects (code 40324). It serves the rerank
  tests and the score-mapping tests (approved, L-071) in `RAG/MongoDBRetrieverScoreMappingTests.cs` that need a pipeline-produced score the server cannot be
  made to return (a missing, non-numeric or non-finite score, a numeric BSON type other than double, `scoreDetails`
  without a rerank score), whose mapping code is private; mapping tests for stored document shapes run on the real
  server in `RAG/MongoDBRetrieverMappingRealServerTests.cs`.
  `Memory/MemoryTestDoubles.cs` and `RAG/RAGTestSupport.cs` keep only the embedding-model stand-in
  (`RecordingEmbeddingGenerator`) and a cursor helper (`ListCursor<T>`), RAG's also a list that throws when enumerated
  too often. `FaultInjector` and `LostCommitReply` are in `Infrastructure/`; `FaultInjector` also wraps
  `collection.SearchIndexes` and `collection.Database` (rule names `SearchIndexes.<Method>`, `Database.<Method>`).
  A `DispatchProxy` subclass (this includes the `FaultInjector` and `LostCommitReply` proxies), and every type in its
  signatures, must be `public`, because .NET Framework's proxy generator can't derive from a non-public type
  (`TypeLoadException: Access is denied`, `net472` only, so a Mac run won't show it);
  `tests/IngestionSamples.Tests` uses `Fake*.cs`.
- End-to-end tests: `tests/MongoDB.AgentFramework.Tests/EndToEnd/`.
- Public API baseline: `src/MongoDB.AgentFramework/PublicAPI.{Shipped,Unshipped}.txt`. An RS0016/RS0017 build
  failure means the public API changed; update `PublicAPI.Unshipped.txt` deliberately.
- `CA2007` (every `await` uses `ConfigureAwait(false)`) is an error in library code only (`src/.editorconfig`);
  `TreatWarningsAsErrors` is on everywhere.
