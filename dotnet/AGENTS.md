# Working in the .NET package

Inner-loop notes for coding agents (and humans) on `dotnet/`. Commands run from `dotnet/`. Times are wall time on
a warm machine (Apple silicon), measured 2026-12-02.

## Test loops

Fast loop: unit tests only, no Docker, ~5 s, 1,106 tests.

```bash
dotnet test MongoDB.AgentFramework.slnx --framework net11.0 --filter "Category!=Integration"
```

Full loop: every test on every test target framework, needs Docker, ~30 s.

```bash
dotnet test MongoDB.AgentFramework.slnx
```

Integration tests (`Category=Integration`, 16 today, including 3 end-to-end agent tests, 2 of which are `Skip`ped
citing R-026/R-027) run against a pinned Atlas-local container, started lazily, one per test process — so the full
loop is safe to run in parallel with other clones. With Docker unavailable they fail fast with a clear message;
setting `MONGODB_URI` points them at an existing deployment instead (CI's weekly real-Atlas job does this).
Per-feature CI filters: `integration-memory`, `integration-history`, `integration-rag`, `integration-rag-search`,
`integration-rag-hybrid`, `integration-index-management`, `integration-persistence`, `integration-ingestion`.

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

## Rules

- Leave `MONGODB_URI` unset when running tests; each test process starts its own container.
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
  management; `PackageReference`s are versionless). Shared build settings in `Directory.Build.props`.
- Library features: `src/MongoDB.AgentFramework/<Feature>/`.
- Tests are xUnit v3 on VSTest. `tests/MongoDB.AgentFramework.Tests` targets `net11.0;net10.0;net8.0`;
  `tests/IngestionSamples.Tests` targets `net11.0;net10.0`.
- Test doubles sit beside the tests that use them, `tests/MongoDB.AgentFramework.Tests/<Feature>/*TestDoubles.cs`
  (e.g. `History/HistoryTestDoubles.cs`); `tests/IngestionSamples.Tests` uses `Fake*.cs`.
- End-to-end tests: `tests/MongoDB.AgentFramework.Tests/EndToEnd/`.
- Public API baseline: `src/MongoDB.AgentFramework/PublicAPI.{Shipped,Unshipped}.txt`. An RS0016/RS0017 build
  failure means the public API changed; update `PublicAPI.Unshipped.txt` deliberately.
- `CA2007` (every `await` uses `ConfigureAwait(false)`) is an error in library code only (`src/.editorconfig`);
  `TreatWarningsAsErrors` is on everywhere.
