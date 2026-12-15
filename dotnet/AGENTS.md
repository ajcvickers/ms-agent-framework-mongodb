# Working in the .NET package

Inner-loop notes for coding agents (and humans) on `dotnet/`. Commands run from `dotnet/`. Times are wall time on
a warm machine (Apple silicon), measured 2026-12-10.

## Test loops

Fast loop: unit tests and double-based tests only, no Docker, ~7 s.

```bash
dotnet test MongoDB.AgentFramework.slnx --framework net11.0 --filter "Category!=Integration"
```

The fast loop still runs RAG's double-based behavior tests and the pure unit tests. For Persistence, History and
Memory it now covers only tests that need no server: option and input validation, constructors, lifecycle and
ownership over lazy clients, and a few offline tests over `LazyCollection` (a real, never-used client), some behind a
`FaultInjector`. Their behavior tests are `Integration` (`integration-persistence`, `integration-history`,
`integration-memory`, `integration-index-management`) and need Docker.

Full loop: every test on every test target framework, needs Docker, ~45 s.

```bash
dotnet test MongoDB.AgentFramework.slnx
```

Integration tests (`Category=Integration`, including the end-to-end agent tests) run against a pinned
Atlas-local container, started lazily, one per test process — so the full loop is safe to run in parallel with other
clones. With Docker unavailable they fail fast with a clear message;
setting `MONGODB_URI` points them at an existing deployment instead (CI's weekly real-Atlas job does this).
Per-feature `--filter` category values: `integration-memory`, `integration-history`, `integration-rag` (the
`integration-rag-vector` job in `.github/workflows/dotnet-integration.yml`), `integration-rag-search`,
`integration-rag-hybrid`, `integration-index-management`, `integration-persistence`.

TTL tests set the server-wide `ttlMonitorSleepSecs` through `FastTtlMonitor` (serialised; the previous value is restored
whether or not the wait succeeds, and a failed restore never hides a failed wait). While
it is set, a test that expects an expired document to survive next to a TTL index could flake. When `MONGODB_URI` is set
the helper leaves the parameter alone and waits up to a bounded, longer time (that path has never run).

The integration-test contract (`AtlasLocalFixture`, `MongoTestEnvironment` and `RealDatabase` live in `tests/MongoDB.AgentFramework.Tests/Infrastructure/`):

- Tag the test `[Trait("Category", "Integration")]` (plus its per-feature category above).
- `await AtlasLocalFixture.EnsureStartedAsync()` before reading `MongoTestEnvironment.Uri`; the container starts
  lazily, so the unit-only loop never needs Docker.
- Create the test database with `MongoTestEnvironment.CreateDatabaseName(...)` and drop it in `DisposeAsync`.
  `RealDatabase.CreateAsync(...)` does both (it also starts the container and disposes the client), and
  `History/HistoryRealServerTestBase` wraps it for the History tests.

Atlas Local notes (behaviour that bit the Memory slice; not rules): an identical duplicate `createSearchIndex` is a
no-op (a real "already exists" needs a differing definition); the loser of two overlapping creates of the SAME index
gets "duplicate index names for the same collection" (`MongoDBSearchIndexes.IsAlreadyExists` recognises it);
`updateSearchIndex` is rejected for vector indexes; a created vector index is Building for about a second and then
queryable, and a search right after a store can return nothing for about a second (use the `MemoryRealServerTestBase`
helpers). The two Memory update tests document Atlas Local's rejection and would fail on a real Atlas deployment
(`MONGODB_URI`), so the weekly real-Atlas job's `integration-index-management` run is expected to fail on them until
their follow-up (a real-Atlas update test) is done.

`net472` runtime tests, Windows only and manual: `scripts/run-net472-tests.ps1` runs the `net472` tests. CI's Windows job
runs only `Category!=Integration` and has no Docker. It needs Docker Desktop in Linux-container mode, or `-MongoUri`;
otherwise leave `MONGODB_URI` unset. It has not been run yet (PowerShell is not installed on the dev machine), so treat the
first Windows run as its test.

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
TEST_SUITE=integration bash dotnet/evergreen/run-tests.sh  # plus integration tests (Docker), ~35 s
PACKAGE_VERSION=$(bash dotnet/evergreen/generate-version.sh) bash dotnet/evergreen/pack-packages.sh
PACKAGE_VERSION=<same version> bash dotnet/evergreen/run-smoke-tests.sh  # integration tests against the package
```

JUnit results go to `dotnet/artifacts/test-results/`, packages to `dotnet/artifacts/nuget/`. The smoke script
temporarily edits the test project and `Directory.Packages.props` and restores them on exit. Releases are
`dotnet-v<version>` tags; signing, NuGet push and SSDLC reports only run on Evergreen.

## Dependencies

The library's runtime dependencies (`Microsoft.Agents.AI.Abstractions`, `Microsoft.Agents.AI.Workflows`,
`Microsoft.Extensions.AI.Abstractions`, `Microsoft.Extensions.Logging.Abstractions`, `MongoDB.Driver`, `System.Text.Json`,
and for `net472` only `Microsoft.Bcl.AsyncInterfaces`, `System.Threading.Tasks.Extensions`,
`System.Diagnostics.DiagnosticSource` and `Microsoft.Bcl.TimeProvider`) are bare versions in `Directory.Packages.props`. A bare version is a minimum with no upper bound: the floor is the oldest version
we compile and test against, and what apps get by default, since NuGet picks the lowest version that satisfies every
constraint. Apps can always take a newer or patched version themselves. There is no runtime version check. Policy (D3,
`docs/worklog.md` L-021):

1. A floor is the lowest version we test that has no known vulnerability.
2. We test at the floors on every pull request. Every Monday,
   `.github/workflows/dotnet-agent-framework-compatibility.yml` tests the latest stable and preview MAF (both
   `Microsoft.Agents.AI.*` packages at one version), each with the latest stable `Microsoft.Extensions.AI.Abstractions`,
   `Microsoft.Extensions.Logging.Abstractions` and `MongoDB.Driver`, and the latest stable `System.Text.Json` and `net472`-only packages. It
   sets them through the `AgentFrameworkVersion`, `ExtensionsAIVersion`, `ExtensionsLoggingVersion`,
   `MongoDBDriverVersion`, `BclAsyncInterfacesVersion`, `SystemTextJsonVersion`, `TasksExtensionsVersion`,
   `DiagnosticSourceVersion` and `BclTimeProviderVersion` properties, which default to the floors, so the floors don't move.
3. A security fix in a dependency means raising its floor in a patch release.
4. Otherwise a floor moves only when we need a newer API, not on every upstream release. Dependabot version updates are
   ignored for these packages (`.github/dependabot.yml`); test and build packages still get them.

A floor can't be lower than what another floor requires transitively: restore fails with NU1605 (a package downgrade,
an error here). Today Agent Framework 1.28.0 requires `Microsoft.Extensions.AI.Abstractions` 10.11.0 and
`Microsoft.Extensions.Logging.Abstractions` 10.0.13, which set those two floors; the `System.Text.Json` and `net472`-only floors are the
versions Agent Framework 1.28.0 requires on `net472` (10.0.13, and 4.6.3 for `System.Threading.Tasks.Extensions`), except
where a security fix has raised them (`Microsoft.Bcl.AsyncInterfaces` and `System.Text.Json` are at 10.0.16, L-048), and except
`Microsoft.Bcl.TimeProvider` (8.0.1): our own reference, and the lowest version `Microsoft.Extensions.TimeProvider.Testing`
8.10.0 accepts on `net472`, so a lower floor would never be tested. The `System.Text.Json` floor holds on `net8.0` and
`net472`; on `net10.0` and later NuGet prunes the reference because it is part of the runtime, so the runtime's patch
level decides there.

A vulnerable floor fails restore (NuGetAudit, NU1901-NU1904, as errors) and the audit in
`.github/workflows/dotnet-security.yml`. To ship a security fix:

1. Raise the floor in `Directory.Packages.props` to the first patched version (and any floor that version needs).
2. Run the full suite (`dotnet test MongoDB.AgentFramework.slnx`) and the pack and smoke scripts above.
3. Tag a patch release (`dotnet-v<major>.<minor>.<patch+1>`).
4. Log it in `docs/worklog.md`, citing the advisory.

## Rules

- Leave `MONGODB_URI` unset when running tests; each test process starts its own container.
- No test doubles unless testing against the real dependency is extremely hard: use Atlas Local. The only allowed
  wrappers are `FaultInjector` and its sibling `LostCommitReply`, both in `Infrastructure/`. `FaultInjector` is a
  forwarding proxy over a real collection that can fail, hang or hook the nth call (before it with `FailBefore`/`OnCall`,
  or after it has completed with `FailAfter`/`OnCallCompleted`), with hooks that can see the call's arguments, and can
  replace a call's result (`ReplaceResult`, `ReplaceResultFromCall`). It also covers search-index calls
  (`SearchIndexes.<Method>`). `ReplaceResult`/`ReplaceResultFromCall` may substitute only a result the server can't be
  made to produce on demand: an unacknowledged `DeleteResult`, a FAILED or long-BUILDING index listing, or an empty
  "not yet listed"/"vanished" listing for races. It never fakes a success, and each use carries a comment naming what
  it simulates. Never run `clock.RunAsync` (it advances the fake clock continuously) over real server calls; use the
  injector's `Reached`/`WaitUntilReachedAsync` plus an `ObservedClock` (`Memory/ObservedClock.cs`) handshake.
  `LostCommitReply` wraps a collection, and the client and sessions reached through it, so a transaction commits on the
  server but the caller sees a connection failure; it composes with `FaultInjector`. A new double needs the user's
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
- Library features: `src/MongoDB.AgentFramework/<Feature>/`. The library targets `net11.0;net10.0;net8.0;net472`.
- `net472` compiles against internal shims in `src/LegacySupport/` (compiler attributes and BCL
  members such as `ArgumentNullException.ThrowIfNull` as C# 14 extension members), wired by
  `eng/LegacySupport.props` and compiled only for `net472`. Use a modern BCL API freely; if the `net472` build
  breaks, add a shim there rather than `#if` in feature code. Test-only shims: `tests/MongoDB.AgentFramework.Tests/LegacySupport/`.
  `TimeProvider` on `net472` comes from `Microsoft.Bcl.TimeProvider`; in library code use `TimeProviderExtensions`
  (`CreateDeadlineSource`, `DelayAsync`), not `new CancellationTokenSource(timeout, provider)` or `Task.Delay(delay, provider, token)`.
- Tests are xUnit v3 on VSTest. `tests/MongoDB.AgentFramework.Tests` targets `net11.0;net10.0;net8.0`, plus
  `net472` on Windows only (`$(NetFrameworkTfm)`, `tests/Directory.Build.props`); `tests/IngestionSamples.Tests`
  targets `net11.0;net10.0`. To compile the `net472` tests on macOS/Linux (they can't run there), pass
  `-p:NetFrameworkTfm=net472`.
- The Persistence, History and Memory server doubles are gone (R-050); RAG still has its own `DispatchProxy` doubles in
  `RAG/RAGTestDoubles.cs` (with its own `FakeMongoClientProxy`, `ListCursor<T>` and `RecordingEmbeddingGenerator`)
  until its R-050 slice. `Memory/MemoryTestDoubles.cs` keeps only the embedding-model stand-in and a cursor helper.
  `FaultInjector` and `LostCommitReply` are in `Infrastructure/`.
  A `DispatchProxy` subclass (this includes the `FaultInjector` and `LostCommitReply` proxies), and every type in its
  signatures, must be `public`, because .NET Framework's proxy generator can't derive from a non-public type
  (`TypeLoadException: Access is denied`, `net472` only, so a Mac run won't show it);
  `tests/IngestionSamples.Tests` uses `Fake*.cs`.
- End-to-end tests: `tests/MongoDB.AgentFramework.Tests/EndToEnd/`.
- Public API baseline: `src/MongoDB.AgentFramework/PublicAPI.{Shipped,Unshipped}.txt`. An RS0016/RS0017 build
  failure means the public API changed; update `PublicAPI.Unshipped.txt` deliberately.
- `CA2007` (every `await` uses `ConfigureAwait(false)`) is an error in library code only (`src/.editorconfig`);
  `TreatWarningsAsErrors` is on everywhere.
