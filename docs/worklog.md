# Decision and change log

A running record of the decisions made and changes landed while improving the .NET package. Newest entries go at
the bottom. Entries are terse: what was decided or changed, why, and what it relates to.

- **IDs:** `L-001`, `L-002`, ... Never reuse or renumber them.
- **Kinds:** `decision` (a choice, including choices not to do something) or `change` (code, build, CI or docs that
  landed). A change that carries out a decision cites the decision's ID.
- **Refs:** review items (`R-NNN` in [review-feedback.md](review-feedback.md)), plan tasks, commits, ADRs.
- A decision that overturns an ADR must also revise or supersede that ADR, and say so here. Larger architectural
  decisions still get an ADR in `docs/decisions/`; this log links to it. The specs in `docs/spec/` are reference
  only for .NET (L-006) and are not edited for .NET-only changes.

## Entries

### L-001 · 2026-11-30 · decision · Review covers .NET only

The code review and the work that follows cover `dotnet/` only. Python is out of scope.

### L-002 · 2026-11-30 · decision · Markdown is the source of truth for review docs

`review-feedback.md` and `overview-agent-framework-and-integration.md` are authoritative. Their Google Doc copies are
for sharing only and are refreshed from the markdown, never edited and copied back.

### L-003 · 2026-12-02 · decision · Fix fundamentals before design issues

Before addressing the review's design and correctness items, get the package building like an idiomatic .NET
library and give working agents a fast, reliable inner loop, including real-MongoDB tests that run locally.
Plan: [2026-12-02-dotnet-fundamentals.md](superpowers/plans/2026-12-02-dotnet-fundamentals.md).

### L-004 · 2026-12-02 · decision · R-003 drops .NET Standard 2.0

`MongoDB.Driver` 3.x ships `net472`, `netstandard2.1` and `net6.0` only, so a `netstandard2.0` target is impossible.
.NET Framework support means a `net472` target (R-003, R-004).

### L-005 · 2026-12-02 · decision · Specs are archived, not binding (amended by L-006)

`docs/spec/` was the up-front build spec (written 2026-08-01, touched in 3 of 250 commits since). It describes MAF
1.13 (now 1.28), several of its MUSTs are already unmet (R-035, R-036), and its governance ("every MUST is a release
blocker", "a SHOULD needs an ADR to override") would turn every review fix into a spec-plus-ADR change. Instead:

- Archive `docs/spec/` (including `implementation-map.md`) as reference only, and remove the spec governance text
  from `.github/copilot-instructions.md`.
- Keep the ADRs that still hold as the decision record; revise or supersede the ones the review overturns.
- Move the behaviour rules that matter into tests and short design notes: RAG is read-only and never accepts
  model-generated BSON, filters, field names or pipelines; scope and tenant filters go inside `$vectorSearch.filter`;
  index creation is separate from runtime; credentials are redacted from logs and errors.
- Keep `docs/development/` as dated background research.

The specs also cover Python, which is out of scope (L-001), so the Python owner must agree before the archive
lands. Carried out by Task 0 of the fundamentals plan.

### L-006 · 2026-12-02 · decision · Specs stay in place; reference only for .NET

Amends L-005. The specs still serve the Python package, so they are not moved or archived. Instead,
[`spec/README-dotnet.md`](spec/README-dotnet.md) says how .NET uses them: reference, not requirements; .NET behaviour
is defined by the code and tests, the ADRs that still hold, and this log. The spec `README.md` gained a one-line
pointer to it. The rest of L-005 stands: spec governance text is scoped away from .NET, behaviour rules that matter
become tests, and the ADRs are triaged. Carried out by Task 0 of the fundamentals plan.

### L-007 · 2026-12-02 · decision · Build, test and release follow MongoDB's other .NET providers

Packaging, CI and release use Evergreen, modelled on `mongo-mevd-provider` (itself modelled on
`mongo-efcore-provider`): Windows and Ubuntu test variants, Garasign Authenticode signing, and tag-driven smoke tests,
NuGet push and SSDLC reports, plus a minimal GitHub Actions pull-request build. This replaces the bespoke GitHub
release workflows and their 43 PowerShell scripts (R-010). Where build, test or packaging conventions are in question,
the .NET package does what MEVD does unless the fundamentals plan says otherwise. Consequences in the plan: D5 and D6
follow MEVD, D1 adds `net11.0`, D2 (strong naming) is reopened because MEVD and EF don't strong-name, and tests use
xUnit v3 on VSTest as MEVD does.

### L-008 · 2026-12-02 · decision · Strong-name the assembly and sign the package

Follow Microsoft's library guidance (updated 2026-03-23): open-source libraries that target .NET Framework should be
strong-named across all target frameworks, and the key must never be added, removed or changed after release. So
the assembly is strong-named (R-004), with the key checked in, and the NuGet package is also Authenticode-signed
through Evergreen. `mongo-efcore-provider` targets only modern .NET, so it needn't strong-name; `mongo-mevd-provider`
targets `net472` and will add strong naming first (while it is still preview), and this package follows its
implementation (plan Task 11).

### L-009 · 2026-12-02 · decision · Repository name: `mongodb/mongo-maf-provider`

The repository's final home is `https://github.com/mongodb/mongo-maf-provider`, matching `mongo-efcore-provider` and
`mongo-mevd-provider`. Package metadata uses it (R-009, plan Task 12). The package ID stays `MongoDB.AgentFramework`.

### L-010 · 2026-12-02 · change · Work through the user's fork

The local clone now has `origin` = `https://github.com/ajcvickers/ms-agent-framework-mongodb` (the user's fork, which
we can push to) and `upstream` = `mongodb-developer/ms-agent-framework-mongodb` (read-only for us). All three `main`s
are at `7ca92cd`. Work branches push to `origin`, and only when the user asks.

### L-011 · 2026-12-02 · change · Specs reference-only for .NET; key behaviour rules pinned in tests

Carries out L-005 as amended by L-006. `docs/spec/README-dotnet.md` and the pointer at the top of
`docs/spec/README.md` are committed. `.github/copilot-instructions.md` scopes its spec-canonical and requirement
language governance to Python and adds a ".NET sources of truth" section; `docs/decisions/README.md` scopes its
precedence rule the same way. The behaviour rules that matter are now pinned by tests:

- **RAG never builds a pipeline from model-generated input** (the query text appears only as the `$search` `text.query`
  value, never as a field name, filter or stage): new
  `RAG/RAGPipelineBuilderTests.Query_text_appears_only_as_the_search_query_value_and_never_as_a_field_name_filter_or_stage`.
- **Scope and tenant filters are inside `$vectorSearch.filter` / `$search` `compound.filter`, never a later `$match`**:
  existing `RAG/RAGSecurityTests` (three pipeline tests that assert no `$match`) and
  `Memory/MongoDBMemoryBehaviorTests.SearchPlacesScopeInsideAnnOrEnnStage`.
- **Runtime providers never create indexes during retrieval or persistence**: new
  `RAG/MongoDBRAGProviderSearchTests.SearchNeverCreatesAnIndex` and
  `Memory/MongoDBMemoryBehaviorTests.StoreAndSearchNeverCreateTheVectorSearchIndex` (R-017's explicit
  `EnsureVectorSearchIndexAsync` is a separate provisioning method).
- **Connection strings and credentials never appear in exception messages or logs**: existing Observability
  sentinel-secret telemetry tests, e.g.
  `Observability/MongoDBTelemetryTests.TrackAsync_WhenActionThrows_ClassifiesErrorCategoryAndNeverLeaksMessage` and the
  per-feature `..._WhenDriverThrowsWithSentinelSecret_NeverLeaksSecret...` tests.

ADR triage (all 18 listed with status in `docs/decisions/README.md`): 0011 and 0013 revised for .NET by Task 8's move
to Evergreen; 0012 and 0018 revised for .NET by R-045 and Task 9; 0014 revised for .NET by Task 9. Each carries a
".NET status" line and still holds for Python where applicable; the other 13 stand.

### L-012 · 2026-12-02 · change · Pin SDK 11.0.100 with global.json (R-007)

`dotnet/global.json` pins the build SDK to `11.0.100` (`rollForward: latestMinor`, `allowPrerelease: true`), the
same as `mongo-mevd-provider`, so local builds and CI resolve one known SDK instead of whatever happens to be
installed. Every `actions/setup-dotnet` step in the seven `dotnet-*.yml` workflows now passes
`global-json-file: dotnet/global.json`; the runtime-version lists (`8.0.x`, `9.0.x`, `10.0.x`) are kept because the
library and `PackageSmokeTest` still target `net8.0`/`net9.0`/`net10.0`, and the SDK-only `10.0.x` entries in the
version-resolve, release-coordinator, and NuGet-publish jobs are dropped now that the SDK comes from `global.json`.

### L-013 · 2026-12-02 · change · Shared build props, central package management, CA2007 (R-006, R-020)

`dotnet/Directory.Build.props` now holds the settings every project shares (`LangVersion`, `Nullable`,
`ImplicitUsings`, `TreatWarningsAsErrors`, `AnalysisLevel latest`, `IsPackable false`, CI-conditional
`ContinuousIntegrationBuild`, `EmbedUntrackedSources`), and `dotnet/Directory.Packages.props` declares every package
version centrally, so `PackageReference`s no longer carry `Version=`. The `$(AgentFrameworkVersion)` default moved
here from the two projects that repeated it, so the compatibility-matrix `-p:AgentFrameworkVersion=...` override
still flows through central package management. `tests/PackageSmokeTest` opts out
(`ManagePackageVersionsCentrally=false`) because it consumes the packed package as an ordinary NuGet consumer.
`AnalysisLevel latest` added no new warnings, so it stayed. Library-only analyzer rules moved to
`dotnet/src/.editorconfig`, which also promotes CA2007 (`ConfigureAwait(false)`) to an error for library code only;
`dotnet/.editorconfig` is the new top-most file (`root = true`).

### L-014 · 2026-12-02 · change · Move tests to xUnit v3 (R-014)

Both test projects now use MEVD's test stack: `xunit.v3` 3.2.2 and `xunit.runner.visualstudio` 4.0.1 (replacing
`xunit` 2.x), `Microsoft.NET.Test.Sdk` 18.12.0, and `JunitXml.TestLogger` 7.1.0 (`coverlet.collector` kept). Both
projects set `<OutputType>Exe</OutputType>`, which xUnit v3 requires, and suppress the v3 analyzer `xUnit1051`
(`TestContext.Current.CancellationToken`) in the project files as the MEVD stack does; the only v2-to-v3 break was
that analyzer — no `ITestOutputHelper`, `IAsyncLifetime`, `Assert.ThrowsAsync` or `[Collection]` usage needed
changing.

The nine custom `Skip`-in-constructor integration attributes (`MongoIntegrationFact`, `MongoHistoryIntegrationFact`,
`MongoPersistenceIntegrationFact`, and the ingestion-test equivalents) are removed. Each of the 13 integration tests
now carries `[Fact]`, keeps its existing per-feature `[Trait("Category", "integration-...")]`, and gains
`[Trait("Category", "Integration")]` alongside it (ruling 1: `--filter "Category=Integration"` selects exactly those
13, and every existing `integration-*` filter still selects the same tests as before). Each test also gains an
interim `Assert.SkipWhen` that skips when `MONGODB_URI` **or** `MONGODB_DATABASE` is unset, with a message naming
both variables (ruling 2: today's attributes required both). Task 4 makes MongoDB always available, at which point
the skip becomes a failure rather than a silent skip. Verified: full suite 1,106 passed / 13 skipped (unchanged);
`--filter "Category!=Integration"` 1,106 passed / 0 skipped; `--collect:"XPlat Code Coverage"` writes a
`coverage.cobertura.xml` per test project; the VSTest `trx` logger still writes a `.trx` (990 total, 980 executed)
so `invoke-test-projects-with-trx.ps1` keeps working (retired by Task 8).

### L-015 · 2026-12-02 · change · Integration tests run against a per-process Atlas-local container (D7, L-003, L-007)

The 13 integration tests now run in every `dotnet test`, with no secrets, against a `mongodb/mongodb-atlas-local`
container started through Testcontainers 4.17.0 (as `mongo-mevd-provider` does), or against `MONGODB_URI` when it is
set, in which case no container starts. `tests/MongoDB.AgentFramework.Tests/Infrastructure/` holds
`AtlasLocalFixture` (assembly fixture) and `MongoTestEnvironment` (`Uri`, `CreateDatabaseName`); IngestionSamples.Tests
compiles the same two files through a linked `Compile` item, so it gets its own fixture and container without a
shared test-support project. Each test uses its own `aftest_<test>_<8 hex>` database and drops it afterwards;
`MONGODB_DATABASE` and the Task 3 dynamic skips are gone. Image pinned to
`mongodb/mongodb-atlas-local:8.3.2-20260608T114107Z` (MongoDB 8.3.2, mongot 1.69.0, digest
`sha256:d969ee06...`, the image `latest` resolved to locally): the undated `8.3.2` tag is rebuilt in place, so only
the date-stamped tag is immutable. MEVD uses `latest`; this is a deliberate difference.

The container starts on the first integration test, not when the assembly fixture is created: xUnit v3 creates
assembly fixtures even when a filter selects no integration test, so an eager start (as first written) cost every
`Category!=Integration` run a container and failed it outright without Docker. Without Docker, each integration test
fails in about 2 s with "MongoDB is not available. Integration tests need Docker running (for the Atlas-local
container) or MONGODB_URI set to an existing deployment."; unit tests still pass.

Root cause of the two 2-minute RAG timeouts: the indexes never existed. The tests expected operator-provisioned
`agent_framework_rag_vector`/`agent_framework_rag_search` indexes, which Atlas Local doesn't have, and `$search` and
`$vectorSearch` against a missing index return an empty result, not an error, so the readiness poll could not tell
"not indexed yet" from "no index" and waited out its full timeout. Reproduced on the container: documents present,
`$listSearchIndexes` empty, both stages returning `[]`; the field paths (`text`, `embedding`, `tenant_id`) and the
polled collection were correct. Fix (tests only, no library change): each RAG test creates its collection, inserts its
documents, creates its indexes with `MongoDBRAGIndexManager.Ensure*Async` and waits with `WaitUntil*ReadyAsync`
before querying; the poll timeouts are unchanged. When any `MONGODB_RAG_*` variable is set the tests use that
pre-provisioned collection and indexes in `MONGODB_DATABASE` instead, as before. Only Hybrid validates its indexes
before searching; ANN, ENN and FullText return empty results for a missing index.

Measured on a warm Docker (Apple silicon): full suite 1,119 passed, 0 skipped, in 16 s wall (the plan's "1,113"
predates the 6 tests added since its baseline); integration tests only, 15 s; unit tests only, 3.5 s with no
container. The container takes 5.6 s from create to healthy; the index-building tests take 1 to 3 s each. Two full
runs in parallel both passed (17 s and 20 s), with one container per test process. CI: the ubuntu leg of
`dotnet-quality.yml` now runs the integration tests; the Windows leg passes `-Filter "Category!=Integration"`
through `invoke-test-projects-with-trx.ps1`, because Windows runners can't run the Linux-only image.
`dotnet-integration.yml` is unchanged (push to `main` and weekly, against Atlas), but the tests now create and drop
`aftest_*` databases there, so its database user needs rights beyond `MONGODB_DATABASE`.

### L-016 · 2026-12-02 · change · End-to-end ChatClientAgent tests pin R-026 and R-027 (R-044)

`tests/MongoDB.AgentFramework.Tests/EndToEnd/` now drives the package the way a user does: `RecordingChatClient`
(an `IChatClient` that records every request and returns scripted replies) feeds a real `ChatClientAgent` whose
`ChatClientAgentOptions.ChatHistoryProvider`/`AIContextProviders` are the MongoDB providers. `Microsoft.Agents.AI` is
added to `Directory.Packages.props` at `$(AgentFrameworkVersion)` (resolves 1.13.0) and referenced versionless by the
test project. All three tests are `Category=Integration`.

`HistoryRoundTripsAcrossTwoRuns` passes: the second request replays the first turn's user and assistant messages, in
order. The other two pin the review's known bugs and are `Skip`ped: `RagContextReachesTheModelAsUserContent` (R-026:
the retrieved chunk arrives as a `ChatRole.Tool` message) and `HistoryDoesNotPersistRagContext` (R-027: the injected
context message is persisted and replayed). Both were run without `Skip` and fail for the stated bug; the failure
output is recorded in the Task 5 report.

Test 3 injects its context message through a minimal serializable `AIContextProvider`, not
`MongoDBRAGContextProvider`: the real RAG provider's message carries a `MongoDBRAGResult` (AdditionalProperties and
citation annotation) that `MongoDBChatHistoryProvider.SerializeMessage` cannot round-trip through
`System.Text.Json`, so it would fail before R-027's message-filtering could be observed. The un-serializable
`MongoDBRAGResult` is a separate defect worth its own review item. Full suite: 1,120 passed / 2 skipped; fast loop
(`Category!=Integration`): 1,106 passed.

### L-017 · 2026-12-02 · change · Tests run on every library target framework (R-005)

The test projects now multi-target instead of building for one TFM, so a compile- or run-time break in any
framework the library ships is caught: `tests/MongoDB.AgentFramework.Tests` targets `net11.0;net10.0;net8.0` (the
library's `net8.0`/`net10.0` targets plus `net11.0`), and `tests/IngestionSamples.Tests` targets `net11.0;net10.0`
only, per the ruling, because it references `samples/IngestionSamples`, a single-TFM (`net10.0`) sample that is not
being multi-targeted. Until Task 10 adds `net11.0` to the library, the `net11.0` tests run against the library's
`net10.0` build, which is how a .NET 11 app consumes it today.

CI needed no new runtime: the test-running `setup-dotnet` steps already install `8.0.x`/`9.0.x`/`10.0.x` alongside
the `11.0.100` SDK from `global-json-file`, which is exactly the `net8.0`/`net10.0`/`net11.0` runtime set the new
test TFMs need. Only the TFM note in `.github/workflows/dotnet-quality.yml` changed, to record the test TFMs and
that rationale. Full suite (`dotnet test MongoDB.AgentFramework.slnx`, Release): `MongoDB.AgentFramework.Tests`
991 passed / 2 skipped on each of `net8.0`/`net10.0`/`net11.0`; `IngestionSamples.Tests` 129 passed on each of
`net10.0`/`net11.0`; ~31 s wall. Fast loop (`--framework net11.0 --filter "Category!=Integration"`): 1,106 passed
in ~5 s. Relates to R-005, D1.

### L-018 · 2026-12-02 · change · Agent inner-loop instructions (and a History test-double flake fix)

`dotnet/AGENTS.md` documents the inner loop for coding agents with the commands and times measured in Tasks 3 to 6,
and `dotnet/CLAUDE.md` is the one-line `@AGENTS.md` pointer. It records the fast loop (`dotnet test
MongoDB.AgentFramework.slnx --framework net11.0 --filter "Category!=Integration"`, ~5 s, 1,106 tests, no Docker), the
full loop (`dotnet test MongoDB.AgentFramework.slnx`, needs Docker, one Atlas-local container per test process, safe
to run in parallel), coverage (`--collect:"XPlat Code Coverage"`), the rules (leave `MONGODB_URI` unset; no failing
or newly skipped tests; every skip cites an `R-NNN`; log decisions and changes in this file; revise or supersede any
ADR a change overturns; don't edit `docs/spec/` for .NET-only changes; follow `mongo-mevd-provider` for build, test
and release conventions), and where things live (features, `*TestDoubles.cs` beside their tests, `EndToEnd/`, the
`PublicAPI.*.txt` baseline).

Step 2 (run every command) found the fast loop flaky:
`MongoDBChatHistoryBehaviorTests.ConcurrentBatchesReceiveUniqueMonotonicSequences` failed about one run in three
with a `NullReferenceException` in `HistoryCollectionProxy.Matches`. Root cause: `DeleteOneAsync`/`DeleteManyAsync`
in `HistoryTestDoubles.cs` mutated the shared `List<BsonDocument>` without the `State.LockedAsync` gate every sibling
method uses, so a concurrent insert and delete corrupted the list. Both deletes now take the gate (the fix the
`FindAsync` comment records was applied to the same class of bug); 15 consecutive fast-loop runs pass. Relates to
L-003, Task 7 of the fundamentals plan.

### L-019 · 2026-12-02 · decision · D5: Evergreen packaging, CI and release (R-010)

Carries out L-007 for packaging and release. The .NET package gets an Evergreen project modelled on
`mongo-mevd-provider` (copied from its HEAD `005f782`): Windows and Ubuntu test variants, pack with Garasign
Authenticode signing on every commit, and on a `dotnet-v<version>` tag smoke tests against the packed package, NuGet
push and SSDLC reports. Release tags keep the `dotnet-v` prefix because the Python package shares the repository; the
git tag alias is `^dotnet-v.*`. GitHub Actions keeps a minimal pull-request build like MEVD's `Build.yml`, plus the
security, weekly real-Atlas integration and Agent Framework compatibility workflows. This retires the bespoke GitHub
release, attestation and SBOM workflows and the PowerShell scripts behind them (R-010), and supersedes ADRs 0011 and
0013 for .NET (both still stand for Python). MEVD's manual MyGet push variant is left out. The user creates the
Evergreen project and its variables, as for MEVD; until it is live, `dotnet-build.yml` is the gate.

### L-020 · 2026-12-02 · change · Evergreen packaging and release; minimal PR build (L-019, R-010)

`dotnet/evergreen/` holds MEVD's `evergreen.yml`, `README.md` and scripts, adapted: each script changes to `dotnet/`
first (via `BASH_SOURCE`, since Evergreen sources some of them); solution, project and package names are this
package's; `generate-version.sh` reads `dotnet-v*` tags and falls back to the csproj `<Version>` plus
`-ci.<short sha>`; product and repository names are `mongo-maf-provider` (L-009); `dotnet/sbom.json` is the CycloneDX
skeleton the SSDLC task augments, as in MEVD. Deliberate differences from MEVD:

- `run-tests.sh` runs the whole solution with `Category!=Integration` (`TEST_SUITE=unit`) and then
  `Category=Integration` (`TEST_SUITE=integration`), on every test target framework rather than net11.0 only (L-017),
  and fails if a run reports "No test matches the given testcase filter". JUnit file names add `{framework}` so the
  per-framework runs don't overwrite each other.
- `install-dependencies.sh` also installs the .NET 10 and 8 runtimes, which the net10.0/net8.0 test targets need.
- `run-smoke-tests.sh` runs `Category=Integration` from `tests/MongoDB.AgentFramework.Tests` (integration and
  end-to-end tests) on every test target framework against the packed package, and first evicts that package version
  from the global packages folder so a local re-run can't pick up a stale copy.

`.github/workflows/dotnet-build.yml` replaces `dotnet-quality.yml`: restore, Release build, unit and integration tests,
pack and upload on Ubuntu, plus a Windows unit-test job until Task 10; path-filtered to `dotnet/**`, actions pinned to
MEVD's SHAs. Removed: `dotnet-quality.yml`, `dotnet-release.yml`, `dotnet-release-attestation.yml`,
`dotnet-sbom-provenance.yml` and 34 of the 43 files in `dotnet/scripts/`. Kept, because
`dotnet-agent-framework-compatibility.yml` and `dotnet-integration.yml` use them: `assert-trx-executed.ps1`,
`resolve-agent-framework-versions.ps1`, `verify-agent-framework-compatibility.ps1`, `AgentFrameworkCompatibility.ps1`,
`TrxResults.ps1` and their four `*.tests.ps1`, and `tests/PackageSmokeTest` (the compatibility script builds it). The
retired `build/dotnet-packaging-release` branch was dropped from the integration and security workflow triggers.
Docs: release sections of `dotnet/README.md`, `CONTRIBUTING.md`, `dotnet/CHANGELOG.md`, `dotnet/AGENTS.md` (local
script commands) and the .NET parts of `docs/release/github-repository-configuration.md`; superseded banners on the
.NET release pages in `docs/development/release/`; ADRs 0011 and 0013 marked superseded for .NET.

Verified locally (Docker, `MONGODB_URI` unset): version `0.1.0-preview.1-ci.bb0227d`; unit run green (980 tests on each of
net11.0/net10.0/net8.0, 126 ingestion tests on each of net11.0/net10.0); integration run green (13 per framework, 2 of
them skipped for R-026/R-027, plus 3 ingestion tests per framework); pack produced the
`.nupkg` and `.snupkg`; smoke run 11 passed / 2 skipped on each of net11.0/net10.0/net8.0 against the package, and the
working tree was unchanged afterwards. `evergreen validate` reports the config valid (no project specified, so project
settings and aliases weren't checked). Signing, push and SSDLC need Evergreen credentials. Pending: the user creates
the Evergreen project; record here when it goes live and its first patch build passes.

### L-021 · 2026-12-02 · decision · D3: minimum-only dependency ranges (R-002, R-046)

The library's runtime dependencies are bare versions in `Directory.Packages.props`, which NuGet treats as minimums with
no upper bound. The floor is the oldest version we compile and test against, and what apps get by default, since
NuGet picks the lowest version that satisfies every constraint; apps can always take a newer or patched version
without waiting for us. Policy: (1) a floor is the lowest version we test that has no known vulnerability; (2) we test
at the floors on every pull request and at the latest versions weekly; (3) a security fix in a dependency means
raising its floor in a patch release; (4) floors otherwise move only when we need a newer API, not on every upstream
release. Floors: MAF (`Microsoft.Agents.AI.Abstractions` and `Microsoft.Agents.AI.Workflows`) `1.28.0`;
`Microsoft.Extensions.AI.Abstractions` `10.11.0` (MAF 1.28's minimum);
`Microsoft.Extensions.Logging.Abstractions` `10.0.13`, not the planned `10.0.9`, because
`Microsoft.Agents.AI.Workflows` 1.28.0 requires at least 10.0.13 and a lower floor is an NU1605 downgrade error;
`MongoDB.Driver` `3.14.1` (its latest). Written down in `dotnet/AGENTS.md`, "Dependencies". Revises ADR 0014 for .NET
(still stands for Python).

### L-022 · 2026-12-02 · decision · D4: no runtime Agent Framework version check (R-043, R-046)

`MongoDBAgentSessionStore` and `MongoDBCheckpointStore` no longer compare the resolved Agent Framework assembly
version with a hard-coded `[1.13, 1.17)` range at construction. That gate made the package unusable with any current
MAF (R-046) even when an app deliberately resolved a newer one. NuGet resolution (D3's floors) and the weekly
compatibility workflow replace it. Stored-document `schema_version`/`framework_version` checks are unchanged. Revises
ADR 0018 for .NET (and the Task 9 note on ADR 0012); 0018 still stands for Python.

### L-023 · 2026-12-02 · change · Minimum-only ranges on MAF 1.28; runtime version gate removed (L-021, L-022)

`Directory.Packages.props`: `AgentFrameworkVersion` defaults to `1.28.0` (was `[1.13.0,1.17.0)`);
`Microsoft.Extensions.AI.Abstractions` `10.11.0` (was `[10.7.0,11.0.0)`), `Microsoft.Extensions.Logging.Abstractions`
`10.0.13` (was `[10.0.9,11.0.0)`), `MongoDB.Driver` `3.14.1` (was `[3.10.0,4.0.0)`). The packed nuspec lists each as a
bare minimum. Both stores lose `ValidateResolvedFrameworkAssemblyVersion`, the internal
`Minimum`/`MaximumSupportedFrameworkAssemblyVersion(Exclusive)` constants and the internal `Func<Version>` constructor
overloads; no public API changed (`PublicAPI.Unshipped.txt` untouched). Tests: the ten gate tests (five per store:
in range, below the floor, at the ceiling, default-assembly alarm, connection-string version check) are replaced by
one test per store that constructs against the real resolved MAF and asserts it is at least 1.28. It was written first
against the version seam with a simulated 1.28 assembly, and failed with the gate's `MongoDBConfigurationException`.

MAF 1.17 to 1.28 broke nothing here: the solution built with no errors or new warnings (warnings are errors) and every
test passed unchanged. The cap had hidden no compile or behaviour break in the code we exercise. Not adopted: MAF
1.28's `AgentSessionStore` (R-045, separate work).

CI: `.github/dependabot.yml` ignores all version updates (major, minor, patch) for `MongoDB.Driver`,
`Microsoft.Agents.AI`, `Microsoft.Agents.AI.*`, `Microsoft.Extensions.AI.Abstractions` and
`Microsoft.Extensions.Logging.Abstractions`; test and build packages keep version updates. GitHub's docs say `ignore`
applies to both version and security updates, and the note that `update-types` "only affects version updates, not
security updates" sits under `allow`, not `ignore`; so these entries may also suppress Dependabot security PRs for
those packages. The audit is the backstop either way. `dotnet-agent-framework-compatibility.yml` already ran weekly
(`17 6 * * 1`, since `1d92a87`), testing the latest stable and preview MAF without moving the floor. The audit in
`dotnet-security.yml` lists `MongoDB.AgentFramework`, whose graph resolves at the floors. Demonstrated locally with
`MongoDB.Driver` temporarily at `2.18.0` (GHSA-7j9m-j397-g4wx, high, fixed in 2.19.0): restore failed with NU1903
for every project, and `dotnet list package --vulnerable --include-transitive` reported `MongoDB.Driver` 2.18.0 (and
its transitive `SharpCompress` 0.30.1, `Snappier` 1.0.0); floor restored to 3.14.1, audit clean. Compatibility
scripts: `verify-agent-framework-compatibility.ps1` defaults to `1.28.0` and its report no longer cites the old range;
`resolve-agent-framework-versions.ps1` reads the default range from `Directory.Packages.props` (the csproj stopped
declaring it in L-013). Docs: `dotnet/AGENTS.md` "Dependencies", `dotnet/README.md` session/checkpoint store sections,
`dotnet/CHANGELOG.md`, csproj comments, the overview, ADRs 0012/0014/0018 and the ADR index.

Verified (Docker, `MONGODB_URI` unset): full suite green (985 on each of net11.0/net10.0/net8.0, 2 skipped for
R-026/R-027; 129 ingestion tests on each of net11.0/net10.0); pack and smoke with `0.1.0-preview.1-ci.e00c52f`:
11 passed / 2 skipped on each of net11.0/net10.0/net8.0. Floor and latest MAF are both 1.28.0 today, so this run
covers both.

### L-024 · 2026-12-02 · change · Weekly compatibility run floats all runtime dependencies (L-021, L-023)

The weekly compatibility run overrode only `AgentFrameworkVersion`. So the first MAF release that raised its minimum
`Microsoft.Extensions.AI.Abstractions` or `Microsoft.Extensions.Logging.Abstractions` would have failed our own restore
with NU1605. That would have been a false red, since apps resolve the higher version transitively, and the only fix
would have been raising floors, against L-021 rule 4. The latest versions of the other three runtime dependencies
were also never tested.

`Directory.Packages.props` now makes those floors properties defaulting to the floors, like `AgentFrameworkVersion`:
`ExtensionsAIVersion` (10.11.0), `ExtensionsLoggingVersion` (10.0.13) and `MongoDBDriverVersion` (3.14.1). A plain
restore, build or pack is unchanged, and the packed nuspec still declares the floors.

`dotnet-agent-framework-compatibility.yml`'s resolve job adds a bash step that reads each package's latest stable
version from the NuGet flat-container index, writes it to the job outputs and to `runtime-dependencies.md` in the
resolution artifact, and passes it to every matrix run. `verify-agent-framework-compatibility.ps1` takes
`-MSBuildProperties Name=Value,...` and appends them to all seven dotnet invocations (restore, build, test, pack, and
the PackageSmokeTest consumer restore and run). Its reporting self-test asserts that every invocation passes them.
`PackageSmokeTest.csproj` references the three packages conditionally, as it already did for MAF, so the consumer graph
also uses the floated versions.

Resolved today: `Microsoft.Extensions.AI.Abstractions` 11.0.1, `Microsoft.Extensions.Logging.Abstractions` 11.0.0,
`MongoDB.Driver` 3.14.1. With these and MAF 1.28.0, the library restored to exactly those versions, the solution built,
and the unit tests passed on every test TFM. The 11.x Microsoft.Extensions packages emit "doesn't support net8.0/net9.0"
MSBuild warnings, which don't fail the build. Rule 2 in `dotnet/AGENTS.md` and the `dependabot.yml` comment now say
exactly what runs weekly.

### L-025 · 2026-12-02 · decision · D1: target `net11.0`, `net10.0`, `net8.0` and `net472` (R-001, R-003)

The library targets `net11.0;net10.0;net8.0;net472`, the same as `mongo-mevd-provider` (`1fe2bf8`). `net11.0` is the
current release and MEAI already ships `net11.0` assets (R-001). `net10.0` is the current LTS. `net472` serves MAF's
.NET Framework users (R-003); `netstandard2.0` is impossible (L-004). `net9.0` is dropped. Support dates, checked
today against Microsoft's .NET support policy page and `releases-index.json`: .NET 8 (LTS) and .NET 9 (STS) both
reached end of support on 2026-11-10 (9's STS support was extended to 24 months, so it ended the same day as 8);
.NET 10 (LTS) and .NET 11 (STS) are supported until 2028-11-14. So `net8.0` is now out of support too. It stays
anyway, as in MEVD: MAF 1.28 still ships `net8.0` assets, apps still on .NET 8 or 9 keep a matching build, and it costs
one more test TFM. Revisit when MAF drops `net8.0`. No ADR covered target frameworks, so none is revised.

### L-026 · 2026-12-02 · change · Target `net11.0`, `net10.0`, `net8.0` and `net472` (L-025, R-001, R-003, L-004)

The library's `TargetFrameworks` is now `net11.0;net10.0;net8.0;net472`. The package has `lib/net11.0`, `lib/net10.0`,
`lib/net8.0` and `lib/net472`.

`net472` shims follow MEVD. `dotnet/eng/LegacySupport.props` compiles folders of `dotnet/src/LegacySupport/` into the
`net472` build only, each switched on by an `Inject*OnLegacy` property that the library csproj sets before importing it.
MEVD sets these in `src/Directory.Build.props`; there is one source project here, so they sit in its csproj. Copied
from MEVD: `CallerAttributes`, `DiagnosticAttributes` (for `[NotNull]`) and `IsExternalInit`. MEVD's `SystemIndex`,
`TrimAttributes` and `UnreachableException` are not copied, because the build doesn't need them (`System.Index` comes
from `Microsoft.Bcl.Memory`, which MAF brings in). Added: `RequiredMembers` (`required` members), `TimeProvider`
(`GetUtcNow` and `System` only, for `MongoDBRAGProvider`'s internal clock) and `BclPolyfills`. `BclPolyfills` uses
C# 14 extension members to add, with the .NET signatures, the static or instance members the code calls:
`ArgumentNullException.ThrowIfNull` (47 call sites), `SHA256.HashData`, `HMACSHA256.HashData`, `Convert.ToHexString`,
`float`/`double.IsFinite`, `Enum.GetValues<T>`, `string.Join(char, ...)`, `string.Create(IFormatProvider, ...)`,
`string.StartsWith(char)`, `Stopwatch.GetElapsedTime`, `ValueTask.CompletedTask`, `Stream.Write(ReadOnlySpan<byte>)`,
`KeyValuePair.Deconstruct`, `Enumerable.TakeLast` and a `CryptographicOperations.FixedTimeEquals` copied from the
runtime. So feature code has no `#if`. Two call sites changed instead, with the same result on every target: an array
range (`segments[..(i + 1)]` needs `RuntimeHelpers.GetSubArray`) became `string.Join(".", segments, 0, i + 1)`, and the
`Dictionary` copy constructor that takes an `IEnumerable` became `ToDictionary`. All the shims are internal.

`net472`-only `PackageReference`s, at the versions MAF 1.28.0's `.NETFramework4.7.2` dependency groups require (from the
`Microsoft.Agents.AI.Abstractions`/`Workflows` 1.28.0 nuspecs): `Microsoft.Bcl.AsyncInterfaces` 10.0.13,
`System.Text.Json` 10.0.13, `System.Threading.Tasks.Extensions` 4.6.3 and `System.Diagnostics.DiagnosticSource`
10.0.13. Like the other floors (L-024), each is an overridable property (`BclAsyncInterfacesVersion`,
`SystemTextJsonVersion`, `TasksExtensionsVersion`, `DiagnosticSourceVersion`). Fixed versions would have failed the weekly
compatibility run straight away: with today's latest `Microsoft.Extensions.AI.Abstractions` 11.0.1 and
`Microsoft.Extensions.Logging.Abstractions` 11.0.0, the `net472` restore failed with NU1605 (they need
`System.Text.Json`, `Microsoft.Bcl.AsyncInterfaces` and `DiagnosticSource` 11.0.0). The workflow now resolves and
passes the latest stable of all four. `.github/dependabot.yml` ignores version updates for them, like the other floors.

Tests: `dotnet/tests/Directory.Build.props` (as MEVD's `test/Directory.Build.props`) sets `NetFrameworkTfm` to `net472`
on Windows only and now holds the `xUnit1051` suppression that both test csprojs used to repeat. Only that one
suppression moved; MEVD's other test settings are not needed here. `MongoDB.AgentFramework.Tests` targets
`net11.0;net10.0;net8.0;$(NetFrameworkTfm)`. `IngestionSamples.Tests` stays `net11.0;net10.0` (its sample is
`net10.0`-only). For `net472` the test project also compiles `IsExternalInit`, because it sees both the library's copy
(through `InternalsVisibleTo`) and Docker.DotNet's (CS8356). It also references `System.Reflection.DispatchProxy`
4.8.2 for the test doubles, and has test-only shims in `tests/MongoDB.AgentFramework.Tests/LegacySupport/` (non-generic
`TaskCompletionSource`, `Task.WaitAsync`, `Order`, `File.ReadAllTextAsync`, `ValueTask.FromResult`,
`DateTimeOffset.UnixEpoch`, `RandomNumberGenerator.GetBytes`, `Array.Clear(Array)`, `Type.GetMethod` by generic
arity). Two test lines changed on every target: `IReadOnlySet<string>` became `ISet<string>`, and an array slice
pattern became `Skip(1)`. `PackageSmokeTest` targets `net11.0;net10.0;net8.0`. It has no `net472` target because the
compatibility workflow runs on Linux.

CI: on Windows (Evergreen's `windows-unit-tests` variant and the `windows-latest` job in `dotnet-build.yml`), the
existing `Category!=Integration` run now includes `net472`. Atlas Local needs Linux containers, so integration tests
stay on Ubuntu. No script needed a TFM change: `run-tests.sh` runs the solution on every test TFM, and the
`install-dependencies.sh` runtime list was already `10.0`/`8.0` (Task 6). Only comments changed. `9.0.x` is dropped
from the `setup-dotnet` steps in `dotnet-integration.yml`, `dotnet-security.yml` (two jobs) and
`dotnet-agent-framework-compatibility.yml`, because nothing targets `net9.0` now (L-012 kept it for `net9.0`).
Docs: `dotnet/README.md` "Supported frameworks", `dotnet/AGENTS.md`, `dotnet/CHANGELOG.md`.

Verified on macOS. The `net472` library builds with warnings as errors, and the `net472` test project compiles with
`-p:NetFrameworkTfm=net472`. The `net472` tests could not be run: there is no Windows machine, and they first run on
Windows CI. Full suite (Docker, `MONGODB_URI` unset): 983 passed and 2 skipped (R-026/R-027) on each of
net11.0/net10.0/net8.0, and 129 ingestion tests passed on each of net11.0/net10.0. Pack (`0.1.0-preview.1-ci.6e04add`) has all four `lib/` folders,
and the `net472` dependency group lists the four BCL packages. Smoke passed 11 and skipped 2 on each of
net11.0/net10.0/net8.0. `PackageSmokeTest` passed on each of net11.0/net10.0/net8.0. With the weekly run's floated
versions, the solution restored and built (including `net472` tests) and the unit tests passed.

### L-027 · 2026-12-02 · change · Strong-name the assembly (R-004, L-008, MEVD 89e6851)

The library and every other project under `dotnet/` are now strong-named with the MongoDB C# driver's checked-in key,
copied from `mongo-mevd-provider` as `dotnet/MongoDB.Driver.snk` (MEVD commit 89e6851, "Strong-name the assembly with
the MongoDB C# driver key"). `dotnet/Directory.Build.props` sets `SignAssembly`, `AssemblyOriginatorKeyFile` and the
`MongoPublicKey` property exactly as MEVD's commit does. Both `InternalsVisibleTo` entries carry
`Key="$(MongoPublicKey)"`: the library's to `MongoDB.AgentFramework.Tests`, and `samples/IngestionSamples`'s to
`IngestionSamples.Tests` (the sample's test doubles implement its internal interfaces, so that entry is a real friend
reference in a signed assembly). Tests use `System.Reflection.DispatchProxy`, not Moq/Castle, so no
`DynamicProxyGenAssembly2` entry was added. `AssemblyVersion` is left at its default, as MEVD does; the plan brief's
major-only `AssemblyVersion` is not applied (a deliberate follow-MEVD difference). The public key token
`94992a530f44e321` — the same identity as `MongoDB.Driver` and `MongoDB.VectorData` — is recorded in
`dotnet/CHANGELOG.md`, and the never-change rule in `dotnet/AGENTS.md` and `dotnet/evergreen/README.md`. This must
land before the first release: adding or changing the key afterwards is a binary break (L-008, R-004).

Verified on macOS: the public key token is `94992A530F44E321` on every target (net11.0/net10.0/net8.0/net472). Full
suite (Docker, `MONGODB_URI` unset): 983 passed and 2 skipped (R-026/R-027) on each of net11.0/net10.0/net8.0, and 129
ingestion tests passed on each of net11.0/net10.0. Pack `0.1.0-preview.1-ci.4d43bfe` has all four `lib/` folders; smoke
passed 11 and skipped 2 on each of net11.0/net10.0/net8.0.

### L-028 · 2026-12-02 · change · Package metadata, README and project-file cleanup (R-008, R-009, R-012, R-013, L-009)

Package metadata moves to `dotnet/Directory.Build.props`, as MEVD has it: `Authors` `MongoDB`,
`Company`/`Copyright` `MongoDB, Inc.`, `PackageLicenseExpression` MIT, `PackageProjectUrl`/`RepositoryUrl`
`https://github.com/mongodb/mongo-maf-provider` (L-009), `PublishRepositoryUrl`, `PackageRequireLicenseAcceptance`
false, and `PackageReadmeFile` README.md. A new `dotnet/Directory.Build.targets` adds `Microsoft.SourceLink.GitHub`
and packs `README.md`, for packable projects only. Because a relative path in an imported file resolves against the
*importing* project, the item is `$(MSBuildThisFileDirectory)README.md` — `dotnet/README.md`, the .NET README (R-008),
not the repo-root README that opens with Python install instructions.

The library csproj drops the moved metadata, the `Microsoft.SourceLink.GitHub` reference and the README item, and the
SDK defaults and redundant settings `DebugType portable`, `Deterministic`, `IncludeSymbols` and `SymbolPackageFormat`
(the pack script passes the symbols settings; `DebugType` stays at the SDK's portable default — a deliberate difference
from MEVD's `embedded`, because `pack-packages.sh` publishes a `.snupkg`). Its multi-paragraph comments are cut to one
line where a setting is non-obvious. `PublicApiAnalyzers`, `EnablePackageValidation`, `PackageOutputPath`, the PublicAPI
files and everything else functional stay.

The test projects drop their explicit `Microsoft.Agents.AI`/`Microsoft.Agents.AI.Workflows` (and
`Microsoft.Agents.AI.Abstractions`) references (R-012). They were redundant: the library's own
`Microsoft.Agents.AI.Workflows` reference pulls in `Microsoft.Agents.AI` (its nuspec depends on it), and both flow
transitively through the ProjectReference, so the tests compile and run unchanged. The comment's stated reason
(clean-restore asset flow through a ProjectReference) was wrong, as R-012 says.

`dotnet/README.md` (the packed readme) loses its Status paragraph describing CI internals, which named Evergreen and a
GitHub Actions build that are not live yet, and its relative links (`../docs/...`, `evergreen/README.md`) become
absolute `https://github.com/mongodb/mongo-maf-provider/...` links. The stale comments in `tests/PackageSmokeTest/`
that named the deleted `verify-package.ps1` and `ConsumerCacheVerification.ps1` now describe
`scripts/verify-agent-framework-compatibility.ps1`, the only thing that drives that project.

### L-029 · 2026-12-02 · change · Address final branch-review findings (R-001, R-002, R-003, R-008, R-009, R-012, R-045, R-046)

One fix wave for the final whole-branch review; no library behaviour change.

Release-facing docs. `dotnet/README.md` drops the "no version published, no `dotnet-v*` tag" sentence and the "1.0
gated on an upstream session-hosting contract" paragraph, which were false at the floor. Its Status table and Session
Store/Checkpoint sections no longer say MAF has "no public session-hosting persistence contract" or that the stores are
"verified 1.13.0 through 1.16.0": they now say the stores are tested at MAF 1.28, that MAF 1.28 ships a public
`AgentSessionStore`, and that adopting it is tracked as R-045. `dotnet/CHANGELOG.md` folds the never-published
`[Unreleased]` entries into `[0.1.0-preview.1]` (the version in the csproj was never published), drops its own "no
version published" sentence, corrects the Session Store known limitation the same way, and fixes the two stale
`github.com/mongo/ms-agent-framework-mongodb` links to `https://github.com/mongodb/mongo-maf-provider` (R-008, R-009,
R-045, R-046).

CI. `.github/workflows/dotnet-integration.yml` adds `--framework net11.0` to the test step, so each matrix leg runs one
TFM against the shared real Atlas cluster instead of all three concurrently (3x self-provisioned `aftest_*` databases
and search indexes, TRX overwritten per TFM). `.github/workflows/dotnet-build.yml` adds `timeout-minutes: 30` to both
jobs and `python/tests/contracts/fixtures/**` to both path filters, because the test project consumes
`python/tests/contracts/fixtures/history_contract.json`.

`dotnet/evergreen/run-smoke-tests.sh` backs up any pre-existing `dotnet/nuget.config` (any case variant) before it
starts and restores it from the trap, and the trap removes every NuGet config variant the run created. Previously it
overwrote a pre-existing `nuget.config` and deleted it on exit, and a stray `dotnet/NuGet.Config` was seen after some
runs.

Dependencies. `dotnet/Directory.Packages.props` drops the unreferenced `Microsoft.Agents.AI` `PackageVersion` (R-012
removed the last reference); `.github/dependabot.yml` drops the exact-name ignore for it, keeping the
`Microsoft.Agents.AI.*` pattern; L-023's "test-only `Microsoft.Agents.AI`" floor note is corrected (R-002, R-012).
RS0026/RS0027 move from `dotnet/src/.editorconfig` to `<NoWarn>` in the library csproj, so they are suppressed when
the project is built through a symlinked path (they fired from `/tmp` -> `/private/tmp`).

Docs. `dotnet/AGENTS.md` documents the integration-test contract (`await AtlasLocalFixture.EnsureStartedAsync()` before
reading `MongoTestEnvironment.Uri`, `MongoTestEnvironment.CreateDatabaseName(...)` dropped in `DisposeAsync`,
`[Trait("Category", "Integration")]`; both types in `tests/MongoDB.AgentFramework.Tests/Infrastructure/`) and corrects
the per-feature list to `--filter` category values (there is no `integration-ingestion` job; `integration-rag` is the
`integration-rag-vector` job). `docs/spec/README-dotnet.md` records R-001/R-002/R-003 as resolved (L-023, L-026). The
csproj's `<Version>` comment no longer cites `docs/spec` or a session-contract gate. ADR 0012's .NET status line cites
L-022 instead of "Task 9". `CONTRIBUTING.md`'s .NET release steps now require bumping `PackageSmokeTest`'s
`MongoDB.AgentFramework` package version with `<Version>`, and confirming the commit to be tagged has green Evergreen
and GitHub Actions runs before tagging (releases do not gate on the Windows or unit-test variants, as in MEVD)
(R-001, R-003, R-009, R-045).

Verified on macOS (Docker, `MONGODB_URI` unset): `dotnet build MongoDB.AgentFramework.slnx` succeeds with 0 warnings,
and the same library build from a symlinked path (`/tmp/af-symlink-check`) is also 0 warnings (with `-p:NoWarn=`
overridden the RS0026/RS0027 errors reappear, proving the analyzer runs there). Fast loop (`--framework net11.0
--filter "Category!=Integration"`): 972 + 126 passed, 0 failed. Pack `0.1.0-preview.1-ci.43ab480` and smoke (11 passed
/ 2 skipped on each of net11.0/net10.0/net8.0) run with a pre-existing untracked `dotnet/nuget.config` in place: the
file is byte-identical afterwards (`cmp`) and no other NuGet config remains; a second smoke run with no pre-existing
file leaves none behind. The three edited YAML files parse. `.github/dependabot.yml`, `dotnet-build.yml` and
`dotnet-integration.yml` parse with `yaml.safe_load`.

### L-030 · 2026-12-03 · decision · No `dotnet format --verify-no-changes` in the PR build

Not added back after Task 8 retired it. With no code-style rules in `dotnet/.editorconfig`, it would enforce only
default whitespace formatting (analyzer warnings already fail the build through `TreatWarningsAsErrors`), and
`mongo-mevd-provider` doesn't run it either. Revisit together with MEVD if the providers adopt shared style rules, in
which case `EnforceCodeStyleInBuild` is the better place to enforce them.

### L-031 · 2026-12-03 · change · Polish from an independent whole-branch review (R-045)

An independent review agent read the whole branch for cleanup, verbose comments and non-idiomatic .NET; no library
behaviour change.

Public docs. `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` remarks no longer say MAF has no public session
persistence contract or cite "researched at 1.13.0 through 1.16.0"; they say MAF 1.28 provides `AgentSessionStore` and
the store doesn't derive from it yet (R-045). The checkpoint store's `CheckpointManager` paragraph about versions below
the floor, and its "version-gate behavior" wording, are gone.

CI and build. The four `dotnet-*.yml` workflows pin one version per action (checkout v7.0.1, setup-dotnet v6.1.0,
upload-artifact v7.0.2, the SHAs `dotnet-build.yml` already used); three had older pins. They use only the plain
`global-json-file`, `dotnet-version` and artifact inputs, but the changed workflows have not run yet.
`PackageSmokeTest.csproj` reads its `MongoDB.AgentFramework` version from the library csproj's `<Version>` instead of
repeating it, checked with `dotnet msbuild -getProperty`; `CONTRIBUTING.md` no longer asks for a second bump.

Docs and tests. Dated banners on the `docs/development` pages that still described the 1.13.0 floor, the version gate
or the removed packaging workflows (the release pages already had one). R-ID narration removed from three test
comments; `Skip` citations stay.

Not changed. `CapabilityResult` keeps `ToDictionary(..., StringComparer.Ordinal)`: `detectedValues` is an
`IReadOnlyDictionary`, and the `Dictionary` copy constructor that takes one and a comparer doesn't exist on `net472`.
References to `review-feedback.md` stay in durable files while the branch is in progress; they go with the doc.

Verified: `dotnet build MongoDB.AgentFramework.slnx -p:NetFrameworkTfm=net472` 0 warnings; fast loop 972 + 126 passed.


### L-032 · 2026-12-03 · change · RAG context is one User message; history keeps injected context out (R-026, R-027, R-047)

Found by running the two skipped end-to-end tests and a real RAG + history agent against Atlas Local: the model got a
`Tool` message with no tool call (R-026); `MongoDBChatHistoryProvider` stored injected context and replayed it next
to a fresh injection, so a chunk appeared twice from turn 2 (R-027); and with the real RAG provider on the same agent
`RunAsync` threw `InvalidCastException` serializing the `BsonDocument` in the message's `_rag_result` property (R-047).
MAF's default store filter only excludes `ChatHistory`-sourced messages, not `AIContextProvider`-sourced ones.

Decision (the user chose option B): `MongoDBRAGContextProvider` returns one `ChatRole.User` message with a
`TextContent` per chunk, each with its own `CitationAnnotation` whose `RawRepresentation` is the complete
`MongoDBRAGResult`. Per-chunk id, score and source moved from the message to the content's `AdditionalProperties`;
the message keeps only `_rag_generated`. `ResultKey` (`_rag_result`) is removed. Trade-off: chunk text is now
user-role, so it loses the "retrieved data is not instructions" separation the `Tool` role gave; documented in
`docs/development/rag/dotnet-rag-vector-search.md`.

`MongoDBChatHistoryProvider` defaults `StoreInputRequestMessageFilter` to external-source messages only; a filter set
in the options replaces the default. This also keeps Memory context out of history.

Tests: RAG context-provider unit tests rewritten for the new shape plus serialization, tagging and per-chunk citation
tests; three history unit tests (default filter, unserializable injected property, explicit filter replaces default).
The two skipped end-to-end tests now run, and two new real-database tests run history + RAG and history + Memory + RAG
on one agent over two turns. With the default filter disabled, all three history end-to-end tests fail.

Verified: full suite 993 tests on each of net8.0, net10.0 and net11.0 plus 129 ingestion tests, 0 skipped, 22 s wall;
`-p:NetFrameworkTfm=net472` build clean.

Follow-up from three independent reviews of the change (RAG shape, history filter, test coverage; the coverage review
also ran 11 mutations of the production code, all caught):

- The history fix is scoped to `MongoDBChatHistoryProvider`. Agent Framework's `InMemoryChatHistoryProvider`, which a
  `ChatClientAgent` creates when none is set, still stores context-provider output and replays it next to a fresh
  injection from turn 2. Not fixable here; documented, with `InMemoryHistoryInteropTests` pinning the supported
  `StorageInputRequestMessageFilter` setting.
- `SerializeMessage` also maps `InvalidCastException`, `NotSupportedException` and `InvalidOperationException` to
  `MongoDBMappingException`, so R-047's failure mode is a mapped error on the paths the default filter doesn't cover
  (opt-out filter, direct `SaveMessagesAsync`).
- `RAGQuickstart` and `MemoryAndRAG` read the per-chunk properties from the text parts (they read the message and
  printed nothing or `[unknown]`).
- Docs: the exact default predicate (`External` only; custom source types are dropped too), `ChatMessage.Text` joins
  chunks with no separator (decided to document it and keep one part per chunk), `TextSearchProvider` emits one
  formatted string, and in a `ChatClientAgent` run the RAG query only ever sees the current external message.
  `dotnet-history.md` records the deviation from the spec; CHANGELOG notes both behavior changes.
- Tests added: unserializable message mapping, direct save bypasses the filter, all-filtered batch, custom source
  type, null source name, JSON carries no result metadata, in-memory history with the external-only filter, streaming
  and non-streaming history + RAG, embedded queries never contain chunk text, and both Memory/RAG provider orders.

### L-033 · 2026-12-03 · change · Start an upstream issues list in the review doc (L-032)

`docs/review-feedback.md` gets an "Upstream issues" section with its own IDs (`U-001` onwards) for problems in
dependencies that we work around or document but can't fix here: the in-memory chat history storing context-provider
messages (U-001), `ChatMessage.Text` joining text parts with no separator (U-002), and NuGet restore breaking under a
symlinked path (U-003, needs a minimal repro). None is filed yet. The Google Doc copy doesn't have it.

### L-034 · 2026-12-03 · change · Fixes from the final whole-branch review (L-029, L-031)

Four independent reviewers read the whole branch (CI and release machinery, the packed artifact and API, claims against
reality plus security, whole-suite coverage and health). No blockers. Fixed here, on the fundamentals branch because
that is where each problem was introduced; the coverage and test-double work is split out. L-032 and L-033 are logged on
the RAG/history branch, which stacks on this one.

SourceLink was broken in every shipped PDB: the explicit `Microsoft.SourceLink.GitHub` reference in
`Directory.Build.targets` makes the SDK suppress its own built-in SourceLink targets (`SuppressImplicitGitSourceLink`
when the package's `PkgMicrosoft_SourceLink_Common` property is set) while the package's own targets are never
imported, so no `.sourcelink.json` was generated; a stale `net9.0` file from the dropped target masked it. The reference
and its `PackageVersion` are removed. `evergreen/verify-sourcelink.sh` fails a pack when a Release build has no SourceLink
file for any target framework (skipped without an `origin` remote); `pack-packages.sh` and the PR build run it. Checked
by packing: all four PDBs carry the GitHub mapping and no local paths, and the check fails when a file is removed.

Credentials: `fetch-kondukto-token.sh` and `sign-packages.sh` wrote `kondukto_credentials.env` and `signing-envfile` into
the working tree with default permissions (the signing file appended on every run). Both now live under the git-ignored
`artifacts/`, are created readable only by the current user, and the signing file is removed after use; both names are
also in `.gitignore`. `sign-packages.sh` is sourced by Evergreen, so it uses a subshell umask and no trap. The jsign
command line lost its confusing nested quotes but expands the same. Not run end to end (no credentials).

Test infrastructure: `AtlasLocalFixture` publishes the unauthenticated container port on `127.0.0.1` only (checked with
`docker ps`; this breaks a remote `DOCKER_HOST`, which the user accepted). Test runs pass `--blame-hang-timeout 10m
--blame-hang-dump-type none` in `run-tests.sh`, the smoke script and the workflows, so a single hung test is killed
(checked: a 4 s timeout aborts a run and names the test). Workflows: `timeout-minutes` on the integration and
compatibility jobs, concurrency groups on the build and integration workflows, `matrix.version` passed through `env:`, the
integration preflight requires only `MONGODB_URI` (`MONGODB_DATABASE` is read only by the RAG tests in pre-provisioned
mode), the PR build's pack step passes `--include-symbols -p:SymbolPackageFormat=snupkg` so the upload finds a symbols
package, and CodeQL builds `MongoDB.AgentFramework.slnx` explicitly (`build-mode: manual`) because autobuild looks for
`.sln`/`.csproj`.

Other: `push-packages.sh` wait loop now increments its counter (inherited bug from `mongo-efcore-provider`, which should
be told); symbols already go to the symbol server because `dotnet nuget push` pushes a `.snupkg` beside the `.nupkg`
unless `--no-symbols` is passed (a comment records this; the user decided symbols should be published). A package icon
is added, the same `packageIcon.png` that `mongo-efcore-provider` and the C# driver ship. The ADR 0012 index row cites
L-022, the compatibility matrix doc describes the removed `dotnet-quality.yml` in the past tense, a csproj comment records
that the packed net11.0 dependency group omits `Microsoft.Extensions.Logging.Abstractions` (it arrives transitively), and
`evergreen/README.md` documents the new script, credential location and timeout.

Not changed. The 18 public overrides without a `<summary>` already have `<inheritdoc />`, the standard form. The
reviewer's suggestion to add an explicit `Microsoft.NETFramework.ReferenceAssemblies.net472` reference was not applied: it
can't be checked without Windows, and the first Windows CI run will show whether the targeting pack is present.

Verified on macOS: `-p:NetFrameworkTfm=net472` build 0 warnings; full suite on net8.0, net10.0 and net11.0 plus the
ingestion tests all pass (the two R-026/R-027 skips still exist on this branch); `TEST_SUITE=unit bash
dotnet/evergreen/run-tests.sh` exits 0; the four workflows parse; the shell scripts pass `bash -n`.

### L-035 · 2026-12-03 · decision · Chat History stores exact JSON bytes, schema version 3 (R-029)

Messages were stored by parsing the serializer's JSON into a `BsonDocument`, which retypes numbers by heuristic and so
isn't exact. Decided: store the serializer's UTF-8 bytes as BSON Binary, as the session and checkpoint stores already do.
Nothing queries inside the payload, so it needn't be structured. `schema_version` becomes 3 and version 1 and 2 documents
are rejected with a migration error, not read or migrated, because the package is unreleased. Revises ADR 0008. The
test-double fidelity work was split off to its own slice.

### L-036 · 2026-12-03 · change · Chat History exact-bytes storage (L-035, R-029)

`SerializeMessage` and `DeserializeMessage` use `SerializeToUtf8Bytes` / `Deserialize<ChatMessage>(bytes)`; the batch
fingerprint hashes the payload bytes (Base64). `SchemaVersion` is 3 (`PublicAPI.Unshipped.txt` updated). The shared
`history_contract.json` fixture still says schema 2 because it belongs to Python; the .NET contract test no longer
asserts the schema version against it. New tests: exact read-back of numbers and text (unit and real Atlas Local),
stored bytes equal the serializer's, v2 and non-Binary payloads rejected, retry with equal separate instances converges.

What the old path did, found by probing each value on its own: `ulong.MaxValue` and `decimal.MaxValue` threw a raw
`OverflowException` from `BsonDocument.Parse` (not a `MongoDBMappingException`, so the whole save failed); `1.50m` came
back `1.5`, `-0.0` came back `0`, `double.Epsilon` and `1e300` came back respelled, and 28-digit decimals collapsed to
doubles. `long` values beyond 2^53, `long.MinValue`, `1.0m` and `0.1 + 0.2` survived, so the review's "large integers"
only applies beyond `long`.

Final review (fresh reviewer) found three Important issues, all fixed with tests that failed first: a corrupt stored
payload (for example a `data:` URI content with a bad URI) escaped as a raw `UriFormatException` because
`FormatException` was dropped from the read catch; NaN or infinity in a message escaped as a raw `ArgumentException`
on save (older than this change); and the developer guide and README still described schema 2. Both catch filters now map
`JsonException`, `FormatException`, `ArgumentException`, `NotSupportedException` and `InvalidOperationException`. Known and
left: a write that collides with a v2 document of the same explicit message id reports a generic duplicate-identity
`MongoDBPersistenceException`, not a version message; and "equal" messages whose `AdditionalProperties` were built in a
different order serialize to different bytes, as they did before.

Coverage review (three fresh reviewers: unit gaps by mutation sweep, real-Atlas gaps, adversarial correctness) added tests
for the pre-insert duplicate check, fingerprint covering the exact bytes (including `1.50m` against `1.5m`), explicit-id
retry from a new instance, v2 documents and reservations, a JSON `null` / truncated / non-object / invalid-UTF-8 payload,
unserializable values writing nothing, one-value-per-case read-back, mapping telemetry, and on real Atlas: stored bytes and
subtype, latest-N window, partial-write retry by a new instance, v2 documents in a real collection and clearing them,
corrupt payloads, and a message near the 16 MB limit. The reviewers also found two older product bugs, confirmed on real
Atlas and not fixed here (tests for them would fail, so they are not landed): two concurrent first writers to a new session
often fail with E11000 on the sequence-counter upsert, and a message over 16 MB throws a raw `FormatException` after the
counter and reservation were written.
The two older bugs are logged as R-048 and R-049 in the review doc, and replacing the hand-written test doubles with real-server
tests is tracked as R-050.
Second review round (regressions, consequences, test risks): a null element in a direct batch now fails with
`MongoDBMappingException` as before, not a raw `NullReferenceException` (test first); the E2E tool-call test also asserts
two requests and that the replayed content is new instances; theory switches throw on an unknown case; duplicate and
reservation tests assert the message, not only the type. Found and recorded, not fixed: exact bytes store escaped text, so
escape-heavy messages (emoji, quotes) reach the 16 MB limit sooner than before (added to R-049); duplicate checks now depend
on exact bytes, so nodes on different serializer versions can disagree during a rolling upgrade.
Third-round doc fixes: ADR 0008's revision is scoped to .NET (banner, section title, index row) because Python stays on schema 2;
CHANGELOG entry; version 1 documents are skipped, not rejected (no scope discriminator), so the docs and the error text now say
only version 2 is rejected, and that a migration must deserialize and re-serialize (a naive JSON conversion gives bytes the
duplicate check rejects); mixed-version and rollback behavior documented. Known and left: the sequence counter of an upgraded
session keeps `schema_version` 2 (it is never checked); the shared fixture's `schema_version` is now checked by neither language.
Known and left: the unsupported-version message was reworded to say only version 3 is readable; `RetryStateVersion` is
unchanged, so retry entries keyed by old fingerprints in a persisted session are never matched or pruned.

Verified: new tests failed first on the old code (the retry test too, because of the overflow); the whole History,
EndToEnd, telemetry and API tests pass on net11.0 including the real Atlas Local test; mutation check (bytes pushed
back through `BsonDocument.Parse`) fails the exact read-back tests on both the double and Atlas Local; full
`dotnet test MongoDB.AgentFramework.slnx` passes on net8.0, net10.0 and net11.0; `-p:NetFrameworkTfm=net472` builds with
0 warnings. Not verified: the `net472` tests (can't run on macOS) and CI.

### L-037 · 2026-12-04 · decision · Chat History save and clear use transactions (R-032)

A save of N messages cost about 2N+4 sequential round trips (N duplicate finds, reservation find, counter upsert,
reservation insert, N inserts, reservation delete) and reservation documents left by a crash had no TTL. The reservations
existed so a retry after a partial write refilled the gaps with the original sequence numbers; no document records why
transactions weren't used (the Checkpoint store already uses them). Decided: use multi-document transactions; a standalone
`mongod` is a degenerate deployment and Atlas Local is a single-node replica set. Save does an `_id $in` pre-check, then one
transaction (counter `$inc`, one ordered `InsertMany`); a duplicate key is resolved by re-reading the batch after the
transaction returns. Accepted consequences: History requires transactions (`MongoDBCapabilityException` otherwise); order is
commit order, so a batch retried after a later batch is ordered after it; a partly stored batch is a non-retryable conflict;
clear is one transaction. Revises ADR 0008 for .NET only. An independent review of the design found duplicate-key detection
missing `InsertMany`, a convergence check that could never succeed after an abort, and the client-side standalone error shape
(all checked against the code and the driver source before acting). Spec and plan are untracked working notes.
R-048 and the leftover part of R-049 are expected side effects, proven by tests below; R-049's exception type is untouched.

### L-038 · 2026-12-04 · change · Chat History transactional save and clear (L-037, R-032)

Save: one `$in` read, then `WithTransactionAsync` (majority write concern, primary reads) with the counter `FindOneAndUpdate`
(`_id`-only filter) and one ordered `InsertMany`; reservation documents, the retry token and `ValidateReservation` are gone
(`Token` in stored retry state is ignored, `RetryStateVersion` stays 2). `IsDuplicateKey` also matches `MongoBulkWriteException`.
Cancellation handling was first left to the driver, which stranded transactions; fixed in L-041. Clear: messages, counter and any
stale reservations in one transaction. New internal `MongoDBTransactionSupport` recognizes both the server's code 20 and the driver's client-side `NotSupportedException`; the Checkpoint store uses it (R-051).
Test doubles gained a session/transaction chain with rollback, `InsertMany` and `$in`. Verified on real Atlas Local: a save is
`find`, `findAndModify`, `insert`, `commitTransaction` for 1 and for 50 messages; 25 rounds of concurrent first writers
(distinct and identical batches) all succeed with contiguous sequences (R-048 reproduced before the change); a failure after the
insert leaves no messages and no counter; a commit applied but with a lost reply converges on retry with no burnt sequence; an
oversized message in a batch leaves nothing behind; a partly stored batch conflicts; clear is atomic. (An earlier version of this entry also claimed a cancelled save doesn't block the
next one and that saves racing clears never strand messages; the cancellation claim was wrong and the race test was vacuous, see L-041.)
The real standalone `mongod`, sharded clusters, large-session clear and large batches were verified later by the reviewers (L-041).

### L-039 · 2026-12-04 · decision · Revisit Chat History payload readability (R-052)

Asked whether the Binary payload (L-035) makes stored history unreadable. It does in tools (base64 `BinData`), and the text is
recoverable by decoding. Decided only to track it: added R-052 (question) to revisit Binary versus a BSON string. No code change. R-052 was then widened to the
session and checkpoint stores, which already stored their payload the same way before R-029.

### L-040 · 2026-12-04 · decision · R-019 resolved: keep the transaction requirement

R-019 asked whether requiring transactions in the Checkpoint store is acceptable given standalone local servers. Decided: yes. A
standalone `mongod` is a degenerate deployment, Atlas Local is a replica set, and the stores should use MongoDB's transactions rather
than avoid them. Consistent with L-037 (Chat History now requires them too). The error is explicit (`MongoDBCapabilityException`) and
the client-side standalone shape is detected (R-051). Also confirmed: R-051 stays recorded as fixed, and R-052 covers all three stores.

### L-041 · 2026-12-04 · change · Fixes from four independent reviews of the transactional History change (L-037, L-038)

Four fresh reviewers (coverage, regressions against the previous build, real-server transaction behavior, test infrastructure and docs) ran
in copies. The cancellation, clear and read-concern findings were reproduced here on real Atlas Local before acting.
- **A cancelled or timed-out save or clear stranded its server transaction for 60 to 90 s** (the driver ends the transaction with the
  already-cancelled token and never sends `abortTransaction`), blocking later saves and clears from other application instances and
  `dropDatabase`. Reported by three reviewers and reproduced here. L-038's claim that it wasn't reproduced was wrong: the tests used a
  second `MongoClient` with the same settings, which shares the first one's cluster and server-session pool, and the next save reused
  the stranded session, whose higher transaction number aborted it. On cancellation, save and clear now mark the session dirty and send
  a best-effort, unawaited `killSessions` for it with its own 5 s timeout (a user can kill its own session without extra privilege;
  awaiting it would slow the cancel when the network is what failed). Tests use a client with a different `ApplicationName`.
  The Checkpoint store has the same pattern; not changed here.
- **Clear never finished on a busy session** (it deleted the messages first, so every committed save conflicted its counter delete and
  restarted it, until the driver's 120 s limit). It now deletes the counter first, so saves wait for the clear.
- **Transaction read concern** is pinned to `local`: a client default of `available` or `linearizable` was rejected inside a transaction.
- **Test coverage added:** write concern and read concern on the commit, the primary read of the pre-check, `created_at` and `expires_at`
  and a MaxAge read, a held counter timing out a save and a clear, a mixed batch, overlapping explicit batches from two providers, large
  batches (hundreds to thousands of messages, tens of MB), clear resetting the counter, a counter duplicate key being retryable (not
  convergence), a tampered later message in a fully stored batch, a save that times out mid-transaction. The fake no longer lets a read
  outside a transaction see its uncommitted inserts, throws the real bulk duplicate-key shape, and counts session starts.
- **Docs and samples:** the History sample and its `.env.example` and README now say a replica set is required; the Checkpoint store doc and a
  stale `cref` are corrected.
- **Not changed, for decision:** a replica set that cannot reach majority (for example a PSA set with its secondary down) now hangs saves
  and clears because majority write concern is forced (the previous build succeeded); a counter that falls behind stored messages wedges the
  session until it is cleared (the previous build burned values and recovered); a batch the previous build had partly written is reported
  as partly stored after an upgrade; rolling back to the previous build breaks sessions with pending retry state (the new build writes no
  `Token`); a batch with duplicate message IDs gets a misleading message; the `_id $in` pre-check fails above roughly 430,000 ids; the
  unsupported-deployment check matches the driver's message text; majority-read-concern races on a multi-node set are untested.
- **Proved sound by the reviewers (on real servers):** a real standalone `mongod` (save, clear and the Checkpoint store raise
  `MongoDBCapabilityException`, confirming R-051), sharded clusters on 8.x and 7.0, batches and clears of up to hundreds of thousands of small
  messages and tens of MB, up to 500 concurrent writers to one session with contiguous unique sequences, duplicate-key shapes inside a
  transaction, and upgrade compatibility with data from the previous build (old counter, indexes, retry state with a `Token`).

### L-042 · 2026-12-04 · change · Decisions on the review's open items; counter repair, retry-state token, duplicate IDs, chunked pre-check

Decided with the user, from L-041's "not changed" list: (1) document that a replica set that cannot reach majority makes saves and clears wait
until `PersistenceTimeout` (done: development doc, README, ADR 0008); (2) repair a counter that has fallen behind the stored messages:
on a duplicate key where none of the batch is stored, raise the counter to the highest stored sequence with `$max` and retry once, else report
the conflict (the previous build self-healed this by burning values; without it the session stayed wedged until cleared); (3) nothing for a batch
the previous build had partly written (the package is unreleased); (4) write a `Token` in new retry state again so the reservation-based build can
still read it after a rollback (this build still loads state without one); (5) reject a batch that contains the same message ID twice before any
write, with a clear message, and read the `_id $in` pre-check in chunks of 5,000 so a very large batch cannot exceed the server's message size
limit (the old single read failed above about 430,000 ids); (6) filed R-053 to apply the cancellation and read-concern fixes to the Checkpoint
store. Tests were written first and failed for the stated reasons: a deleted and a lowered counter, the token in persisted state, duplicate IDs,
and the read count for a 10,001-message batch.

### L-043 · 2026-12-04 · change · Fixes from the second round of four independent reviews (L-041, L-042)

Four fresh reviewers (coverage, regressions, real-server transaction behavior, test infrastructure and docs) ran again in copies; findings
were reproduced or measured on real servers before acting.
- **Cancellation, again.** The `killSessions` backstop (L-041) is not available on Atlas M0 and Flex clusters or to Stable API strict clients
  (the server rejects it and the error was swallowed, so a cancelled save stranded its transaction for 60 to 90 s there), and it can reach the
  server before the transaction-starting command it was meant to end (about 1 in 300 cancellations, more under load), leaving that
  transaction open. Now the callback aborts its own transaction with a short deadline of its own on cancellation (works on every tier) and
  checks the token before the driver commits (a cancelled token made the driver mark the transaction committed without sending anything);
  the kill stays as a backstop for the in-flight race and is sent at once and again after 1 s and 5 s (the session is dirty, so it is never
  reused and a late kill cannot touch other work). A network stall longer than the kill timeouts can still hold a session for up to about
  60 s (documented). Cost: each cancelled transaction discards one server session.
- **Indexes.** No History query used the History indexes: both are partial on `{_kind: message, scope_discriminator: {$type: string}}` and the
  planner does not infer the `$type` term from an equality, so loads, clears and the counter repair scanned the whole collection (200,000
  documents examined for one session among 1,000, against 100 with the term). `ScopeFilter` now states `$type: string` as well.
  The loads and clears behaved this way before this work; the repair inherited it.
- **Sharding.** On MongoDB 7.0 a save failed on a sharded History collection (`ShardKeyNotFound`) because the counter filter was `_id` only;
  the counter filter now also carries the scope fields (the shard key prefix). 8.x was unaffected.
- **Counter repair** is bounded and precise: it considers only int and long sequences and ignores a value above 2^53 (a tampered `long.MaxValue`
  was written into the counter and broke every later `$inc`), runs only when the duplicate key names the sequence index (a user's own unique
  index no longer triggers a second transaction and a misleading message), and retries once whatever the repair found. It acts only when a
  sequence collides, so a counter that falls into a gap below stored messages is still not noticed (documented; the previous build was the same).
  The repair's counter upsert runs outside a transaction with the scope fields in its filter, so a server does not retry a duplicate-key
  upsert when two repairers race to create the counter (`E11000 _id_`; found as a flake in the suite under parallel load, then reproduced
  deterministically); the repair now retries it.
- **Tests.** Added the reviewers' tests (stranded transactions on private-cluster clients for save, clear and Stable API strict, the kill
  race with a delaying TCP proxy, index use via explain, shard-key prefix, repair `$max` and scope and primary reads, chunk boundaries across 5,000
  ids, case-sensitive ids, in-flight cancellation) and fixed existing ones: two clear-cancellation tests had a cancel point before the first
  command and could no longer fail; tests that interrupted through the shared default client could be masked by another test class reusing the
  stranded session; the next save's 5 s deadline included client start-up (now a ping first and 20 s, still far below the 60 to 90 s a regression
  costs); URIs built by concatenation became settings; the review-process names were removed from test classes.
- **Docs.** The least-privilege row said `findAndModify` (not a real privilege action) and omitted `update`, which the counter upsert needs; it now
  lists find, insert, update, remove and mentions the best-effort `killSessions` on `admin`. The development doc's save, clear and cancellation text
  is rewritten as one section; the PersistenceTimeout doc and ADR 0008 are corrected.
- **Filed, not fixed.** R-054: tool approval with the default per-run persistence re-emits a message id with different content, which breaks the
  session in the previous build as well (a framework behavior; per-service-call persistence works). R-053 now also names the killSessions limits.
- **Not changed.** The other samples still use `mongodb://localhost:27017` without `directConnection=true` (the Workflow sample has required a
  replica set all along and says so).

### L-044 · 2026-12-07 · change · Fixes from the third round of five independent reviews (L-041, L-043)

Five fresh reviewers (test coverage with 48 mutations, regressions against `HEAD`, transaction behavior on real servers, cancellation and
concurrency, docs and test-suite health) ran in copies; findings were reproduced or read in the code before acting. The full suite passed on
every target framework before the changes (no failures, no skips) and after them; the `net472` test project compiles.
- **Large clear.** A clear deleted the counter, every message and every reservation in one transaction, which fails once it outlives the
  server's limits: 3,000,000 tiny messages failed after 131 s (`-31800`, oldest pinned transaction ID) and 800,000 against
  `transactionLifetimeLimitSeconds=8` failed after 12 s, in both cases with nothing deleted and every later clear failing the same way. A plain
  `DeleteMany` of 3,000,000 took 28 s. Now, while more than one batch (10,000) remains, messages are deleted in batches by `_id` outside a
  transaction with majority write concern; the transaction then deletes the counter, the rest and any reservations. A clear is therefore not
  all or nothing: one that fails or is cancelled between batches leaves the session usable (the counter is untouched) and is finished by
  running it again. Ruled by the user as part of "make all the other fixes" (the reviewers recommended it over a documented size limit).
  Verified on Atlas Local with 20,005 messages (batches, then one small transaction, then the session restarts at sequence 1); not at
  millions of messages, and not on small Atlas tiers.
- **Checkpoint store** pins read concern `local`, primary reads and majority write concern (R-053 part 2). An `available` or `linearizable`
  client default made `CreateCheckpointAsync` fail with code 72. R-053 part 1 (cancellation) stays open.
- **Driver `TimeoutException`** (no server selected) now surfaces as `MongoDBPersistenceException` from save and clear and as
  `MongoDBRetrievalException` from load; it escaped raw before (load did at `HEAD` too).
- **Abort latency documented, not changed** (user's choice). The awaited abort has its own 5 s deadline, so a cancel or timeout on a stalled
  link takes up to about 5 s longer (a 1 s `PersistenceTimeout` took about 6 s); the code comment that called the cancel "prompt" now says so.
- **Not changed.** The three `killSessions` commands sent after an abort that succeeded: a clean abort does not prove the server saw the transaction (the
  driver sends nothing when it believes no command was sent; not tested), and the kill is the backstop for that in-flight race.
  Reported by one reviewer as low; skipped on purpose.
- **Tests added.** The reviewers' mutation survivors: a cancelled save or clear is aborted and never committed (the kill backstop had hidden
  its removal), an unacknowledged clear delete fails, the sequence-index duplicate as a command or write exception triggers the repair
  once. The repair tests carry a timeout because removing the once-only guard hung the run. New: batched clear (unit and Atlas Local), driver
  timeout mapping, Checkpoint read concern on a real server. Mutation checks: batch size, timeout mapping and Checkpoint pinning each make
  their tests fail (the batch-size mutation makes the unit double hang, so those tests have a timeout).
- **Docs.** ADR 0008 sentence repaired and pointed at the development doc; clear, abort latency and timeout mapping in the development
  doc, README and CHANGELOG (standalone `mongod` stated as breaking); R-032 and R-048 marked resolved and R-049's leftover text corrected; the
  shard-key test class says it checks the filter only.
- **Filed.** R-055: the History cancellation tests have not run on real Atlas and the kill-race test cannot (SRV, TLS, `$currentOp`); to be
  run once CI is running (user, 2026-12-07). Left as is, noted by reviewers: a save interrupted across an upgrade from `HEAD` throws "partly
  stored" instead of completing, and reservation documents `HEAD` left behind have no TTL until a clear; `FinishRetryAttempt` could mask the
  original exception on corrupt retry state (not run); a cancel landing between the token check and the commit leans on the kill backstop.
- **Hang dumps.** A hang-blame run left about 18 GB of dumps in `dotnet/tests/MongoDB.AgentFramework.Tests/TestResults/` (git-ignored); delete it.

### L-045 · 2026-12-07 · change · Fixes from the final round of five independent reviews (L-044)

Five fresh reviewers (coverage by mutation, regressions with scale runs, real servers and topologies, cancellation and concurrency, docs and
suite health) found no blocker; every finding was in the batched clear (L-044) or at its edges, plus one Checkpoint item. Claims were
reproduced or read in the code before acting. Applied on the user's go-ahead ("Yes").
- **Batched clear, order and cost.** The batch `find` had a limit and no sort, so each batch deleted an arbitrary 10,000 messages: with random
  message ids a load during or after an interrupted clear saw thousands of gaps in the sequence (35,000 messages polled during a clear; 200,000
  with a 1 s timeout left 160,000 spread over the whole range). It now sorts by `sequence`, so an interrupted clear leaves the newest messages
  (a briefly partial window inside the batch being deleted remains). The batch delete scanned the whole session per batch (35,000 documents
  examined for a 10,000-id batch, so a clear grew with N squared over the batch size; 1M messages took 40 s, and 26 s with this and the sort);
  it now carries a hint on `_id`.
- **Non-string `_id`.** The ids stay `BsonValue`s: one message-shaped document with an integer `_id` made a clear throw a raw
  `InvalidCastException` and leave everything in place; `HEAD`'s single delete cleared it.
- **No support, nothing deleted.** On a standalone `mongod` holding 10,000 or more messages (written by `HEAD`) the batches ran before the
  transaction failed (25,000 became 5,000, then "nothing was cleared"). The session now starts first and, once a full batch is found, a
  read-only transaction proves support before the first delete; the extra cost is one transaction (two round trips) on a clear that is
  already large.
- **Checkpoint store.** The reads that decide whether a retry already stored a checkpoint (`TryConvergeAsync`) go to the primary; with a
  `secondary` read preference and a lagging secondary an identical retry threw `MongoDBConcurrencyException` in 2 of 3 runs (this predates
  the change). A driver `TimeoutException` now surfaces as `MongoDBPersistenceException` or `MongoDBRetrievalException` at every catch site, as
  in History.
- **Tests.** The coverage reviewer's mutation survivors, now covered: scope isolation of the batched clear (dropping the scope filter survived
  all existing tests), unacknowledged batch delete, majority and primary reads on the batch, the batch-size boundary and its telemetry count,
  the support-check message guards, the legacy-reservation scope, `TimeoutException` retryability on save, and the Checkpoint write concern.
  New for this round: oldest-first (shuffled ids, interrupted clear leaves a suffix), non-string `_id`, no-transactions clear deletes nothing,
  hint and sort on the wire, the Checkpoint read preference on the wire, Checkpoint timeout mapping. Mutation checks: sort, hint, `BsonValue` ids,
  the support check, the Checkpoint primary read and the Checkpoint timeout mapping each make a test fail. Review-process labels
  (`G1` to `G11`, `C1` to `C9`, "Round-2") were removed from test comments and summaries.
- **Docs.** "at least one full batch (10,000)" (was "more than one"), oldest first and what a load sees, the support check, the stale
  `af_history_dotnet_test_` sentence, the ADR index row (R-032, L-037) and CHANGELOG lines for both `TimeoutException` mappings and the Checkpoint
  standalone error.
- **Left as is.** One cancelled clear was followed by a 3.96 s save from another client (1 of 40 iterations; 100 more found nothing, and no
  transaction stayed open): a latency tail. A timed-out majority write may already be applied on the primary (documented; a retry converges).
  Sharded clear while chunks migrate was inconclusive (the reviewer's shard containers were killed). Not run by anyone: Atlas tiers, Stable API
  strict clients, a step-down inside the final transaction. The 3M-message clear took 7 min 24 s with the server cache limited to 2 GB.
- Verified after the changes: the full suite on every target framework (no failures, no skips) and a `net472` test compile.

### L-046 · 2026-12-09 · decision · Wall-clock deadline tests move to an injectable `TimeProvider` (R-056)

No test may depend on wall-clock milliseconds. Production deadline and polling code takes an internal `TimeProvider`; tests drive it
with `FakeTimeProvider`. Choices, made with the user:

- **Seam shape:** an internal settable `TimeProvider` property per class (the pattern `MongoDBRAGProvider` already had), defaulting to
  `TimeProvider.System`; no constructor or public API change. `BoundedExponentialPolling.RunAsync` takes the provider as a required
  parameter so no caller can silently use the real clock.
- **net472:** `Microsoft.Bcl.TimeProvider` (floor 8.0.1, property `BclTimeProviderVersion`) replaces the internal shim in
  `src/LegacySupport/TimeProvider/`, which had only `GetUtcNow()` and could not carry timers, `Delay` or a `CancellationTokenSource`
  deadline. This adds a `net472`-only runtime dependency (policy text, dependabot ignore and the weekly compatibility workflow updated). 8.0.1 is
  the lowest version `Microsoft.Extensions.TimeProvider.Testing` 8.10.0 accepts on `net472`, so a lower floor would never be tested.
- **`#if` in a helper:** `Internal/TimeProviderExtensions.cs` (`CreateDeadlineSource`, `DelayAsync`) has two `#if NET8_0_OR_GREATER`
  branches because `net472` has neither `new CancellationTokenSource(timeout, provider)` nor `Task.Delay(delay, provider, token)`. A departure
  from "add a shim rather than `#if`", kept to one small internal file.
- **Left alone:** `MongoDBTelemetry` (metrics), the `Func<DateTimeOffset>` clocks in the Checkpoint and Session stores, History's abort
  deadline, retry backoff and `killSessions` timings (R-053/L-044), `DateTime.UtcNow` in History, and the History and end-to-end tests that
  need a real server.
- **One deliberate real-clock test:** `DeadlineClockTests.RealClockStillBoundsAHungOperation` (a never-completing operation must eventually
  time out on the default clock; no margin to flake on).

### L-047 · 2026-12-09 · change · Injectable `TimeProvider` and fake-clock tests (L-046, R-056)

- **Production:** `TimeProviderExtensions`; `BoundedExponentialPolling` (monotonic start, per-attempt deadline, delays); the shared Hybrid
  deadline in `MongoDBRAGIndexManager`; the readiness waits in `MongoDBMemoryProvider`, `MongoDBMemoryIndexManager` and
  `MongoDBRAGIndexManager`; `WithDeadlineAsync` in the Memory, RAG, Checkpoint, Session and History classes (now instance methods; the
  deadline source and the caller's token are linked in that order).
- **Tests:** the package `FakeTimeProvider` replaces the hand-written one; `FakeClockExtensions.RunAsync` advances virtual time until an
  operation finishes (the real pause between advances only lets continuations register timers; `maxSteps` is an iteration guard). Converted:
  the four flaky readiness tests, the Hybrid shared-deadline test (60 s budget, 15 s poll, asserts the Search index was really polled and
  under 75 s of virtual time), the Checkpoint multi-page retrieval test (200 ms delays on the fake clock against a 300 ms deadline), every
  10 and 20 ms timeout test, the polling tests (new: backoff schedule, a clock jump past the deadline) and the success-path readiness
  tests. The widened margins are gone. New: `DeadlineClockTests` (idle clock, caller cancellation not a timeout, real clock), and deadline
  tests for the session store and History (a `FindDelay` hook on the session double; a `Clock` on both embedding doubles).
- **Mutation checks:** real clock in polling (three variants), in each of the five deadline helpers, in the two managers and the Memory
  provider's wait, ignoring elapsed time in the Hybrid wait, and an always-exhausted Hybrid branch each make a test fail. One mutant survives
  by design (a `Stopwatch` start timestamp on the fake clock: same behaviour on the real clock).
- **Found on the way:** `RunAsync<T>` in the test helper must cast its lambda to `Func<Task>` (a plain lambda picked the generic overload and
  recursed); History maps a deadline to `MongoDBTimeoutException`; `IngestionSamples.Tests` wildcard-links `Infrastructure/`, so the helper
  is excluded there.
- **Final review (one independent reviewer, read-only):** no critical findings. Fixed: three success-path tests still raced real 1 to 2 s
  deadlines; the Hybrid test could not tell polling from an exhausted budget. Also done: explicit dependabot ignore, floor rationale text,
  `SuppressTfmSupportBuildWarnings` scoped to `net472`, `[Fact(Timeout)]` on tests that would hang rather than fail, the helper's inline
  invariant documented, the remaining 5 s single-inspection tests on the fake clock, and using order.
- **Not verified:** `net472` only compiles (it cannot run on macOS), so `TimeProviderExtensions`' `net472` branches and `FakeTimeProvider`
  there are checked by Windows CI. Verified: the full suite on net11.0, net10.0 and net8.0 with Docker, pack and smoke (the package lists
  `Microsoft.Bcl.TimeProvider` in the `net472` group only), the PublicAPI baseline unchanged, and a 25-run loop of the converted tests under
  CPU load with no failures.

### L-048 · 2026-12-10 · change · Raise the `System.Text.Json` floor to 10.0.16 (GHSA-jhxf-6qff-p2jg)

- **Why:** the advisory (high, denial of service, published 2026-12-10) covers `System.Text.Json` 10.0.13, so NuGetAudit failed restore (NU1903)
  repo-wide. Fixed in 10.0.16 (11.0.1 for 11.x). Policy D3: raise the floor; no release exists yet, so this ships in 0.1.0-preview.1.
- **Change:** `SystemTextJsonVersion` and `BclAsyncInterfacesVersion` (which `System.Text.Json` 10.0.16 requires; NU1605 otherwise) are 10.0.16.
  `System.Text.Json` is now a direct reference on every target framework, not `net472` only: on `net8.0` it came transitively from
  `Microsoft.Extensions.AI.Abstractions` at its own minimum (10.0.13), so a `net472`-only bump left `net8.0` on the vulnerable version
  (`net10.0` and `net11.0` had no `System.Text.Json` package at all). The packed nuspec lists it for `net8.0` and `net472`; NuGet prunes it
  for `net10.0` and `net11.0`, where it is part of the runtime, so the floor cannot protect those consumers: they must update their .NET
  runtime to 10.0.16 / 11.0.1, which the advisory also covers (`Microsoft.NETCore.App.Runtime.*` 10.0.0-10.0.15 and 11.0.0). AGENTS.md,
  the CHANGELOG, the library csproj comment, the `Directory.Packages.props` comment, the dependabot comment and the compatibility
  workflow's comment updated; the workflow's logic and the dependabot ignore need no change (they go through the property).
- **Other packages in the advisory:** on macOS, `Microsoft.Bcl.Cryptography` and `System.Formats.Cbor` were not in the graph and
  `dotnet list package --vulnerable --include-transitive` reported nothing for any project after the change. But restore on macOS skips
  the `net472` test target, so that check missed the `net472` test graph, where `Microsoft.Bcl.Cryptography` is (L-049).
  `Microsoft.NETCore.App.Runtime.*` is the shared runtime (see above).
- **Verified:** restore with the audit on, unit tests on `net11.0`, and the packed nuspec lists `System.Text.Json` 10.0.16 in the `net8.0`
  and `net472` groups. **Not verified on this branch:** integration tests, the smoke test, `net472` runtime (it cannot run on macOS) and Windows CI.

### L-049 · 2026-12-10 · change · Lift `Microsoft.Bcl.Cryptography` to 10.0.16 in the `net472` test graph (GHSA-jhxf-6qff-p2jg)

- **Why:** L-048 checked on macOS, where restore skips the `net472` target of the test project, so it missed that target. There, `Testcontainers`
  -> `SSH.NET` 2026.0.0 -> `Microsoft.Bcl.Cryptography` 10.0.10 failed NuGetAudit (NU1903). Test-only; the library's graph and nuspec are unchanged.
- **Change:** `Microsoft.Bcl.Cryptography` 10.0.16 (first patched 10.x) in `Directory.Packages.props`, and a `net472`-only `PackageReference` in
  `MongoDB.AgentFramework.Tests`. Audit stays on. No Dependabot change (test packages still get updates).
- **Verified:** `net472` restore (audit on), `net472` compile with 0 warnings and `dotnet list package --vulnerable --include-transitive` clean on
  macOS; unit tests on `net11.0`. **Not verified:** `net472` runtime and Windows CI.

### L-050 · 2026-12-10 · decision · No test doubles unless extremely hard; Persistence tests run on the real server (R-050, first slice)

- **Decision (the user's rule, 2026-12-09):** no test doubles unless testing against the real dependency is extremely hard; use Atlas Local. The one
  allowed wrapper is `FaultInjector`, a forwarding proxy over a real collection that can fail, hang or hook the nth call (why: a failure at an exact
  call, such as after the insert reached the server, can't be produced by the server). A new double needs the user's approval. Rule added to AGENTS.md.
- **Done for Persistence (Session and Checkpoint stores):** both double files are deleted. Data, failure, time and capability tests run on Atlas Local;
  option-validation, constructor and lifecycle tests run over a lazy real client (`LazyCollection`, no Docker). Real clients replaced the fake-client
  lifecycle tests, and the telemetry and deadline tests that used the doubles moved too. History, Memory and RAG still have doubles: each is its own R-050 slice.
- **Result:** the migrated tests all passed on first contact with the real server, and they found no production defect in either store. New tests added
  against real behavior (concurrent saves, same-id races, rollback after a failed insert, tenant isolation) also passed first time. The independent
  review of the slice did find one: the Session store let a raw driver `TimeoutException` escape (R-058, fixed in L-057).
- **Verified:** full suite on `net8.0`, `net10.0`, `net11.0` and `IngestionSamples.Tests`; mutation checks per group (L-054). **Not verified:** `net472` at runtime (L-051).

### L-051 · 2026-12-10 · decision · `net472` runtime gap accepted for the moved tests; manual Windows script as mitigation

- **Gap:** the Windows CI job has no Docker and runs only `Category!=Integration`, so the tests that moved to the real server no longer run on .NET
  Framework in CI. The `FaultInjector` proxy and the race and `Hang` tests have only been compiled for `net472`, never run.
- **Mitigation:** `dotnet/scripts/run-net472-tests.ps1` (Windows only, manual; Docker Desktop in Linux-container mode or `-MongoUri`).
  **Reviewed by reading and one independent static review; NOT executed** (PowerShell is not installed on the dev machine). The first Windows run is
  the real test; report failures.
- **See also** L-049 (a separate `net472` test-graph audit failure). The `net472` compile of the whole test project is checked on macOS with `-p:NetFrameworkTfm=net472`.

### L-052 · 2026-12-10 · change · Spike results that shaped the Persistence tests

- **TTL monitor:** `ttlMonitorSleepSecs` can be set with `setParameter` on the pinned Atlas Local image, and real expiry then takes about a second
  (the default monitor sleeps 60 s). So real-expiry tests are in the normal loop. The parameter is server-wide (AGENTS.md note).
- **Disposal:** after `MongoClient.Dispose()` every later operation, `GetDatabase` and `GetCollection` throws `ObjectDisposedException`, on a dead host
  and on a real server. So lifecycle disposal is tested on a real client with no wrapper; a database name containing `.` makes the store's own
  `GetDatabase` fail after it created its client, which is the trigger. The driver's name validation is eager but narrow (empty, `.`, null char).
- **Lazy client:** `new MongoClient` starts cluster monitors immediately. A `LazyCollection` store is lazy for the store's operations, not for the
  driver; it never touches Docker, and the test clients use unique `appName`s so one test's disposal can't hit a shared cluster.
- **Verified:** run against the pinned Atlas Local image and `MongoDB.Driver` 3.14.1 on `net10.0`.

### L-053 · 2026-12-10 · change · What the real server showed

- **R-053 part 1 reproduces on a real server** (known, still open): a save cancelled or timed out inside its transaction leaves the transaction open
  on the server. `dropDatabase`, or a save to the same session from a client with its own session pool, waits on the order of a minute and a half
  (WriteConflict retries until the server reaps it); a client sharing the pool reuses the session and ends it at once. The tests work around it: the
  persistence-timeout test hangs the save's pre-check find, and the cancellation test uses its own client. No production change.
- **Contention:** contending saves get `WriteConflict` (112, transient), which the driver's `WithTransactionAsync` retries, not the store. A same-id race
  gets a real E11000 that the store converges on (same content) or reports as `MongoDBConcurrencyException` (different content); the loser's counter
  increment rolls back, so no sequence is burned. The duplicate-key branches had not run on a real server before.
- **Capability:** on a real standalone only the client-side `NotSupportedException` branch is reachable (the driver knows the topology after the store's
  pre-check connects). The server-side code-20 branch is no longer exercised end to end; the shared classifier (`MongoDBTransactionSupport`) is unit-tested.
  Look-alike errors (other code-20 text, unrelated `NotSupportedException`) are injected inside a real transaction.
- **Standalone image:** the official `mongo` image pinned by tag and digest (`StandaloneMongoFixture.Image`; the tag alone is rebuilt in place), started
  lazily, one container per test process. The capability test is skipped when `MONGODB_URI` is set, citing R-057.
- **Verified:** with an Atlas Local container as the external deployment (`MONGODB_URI` set), the converted tests passed and the capability test skipped.
  **Not verified:** any other external deployment, Atlas tiers.

### L-054 · 2026-12-10 · change · Coverage-driven tests for both stores

- **Method:** measured coverage of both stores after the migration, ranked the unexecuted branches by risk, wrote tests for the top tiers, and checked each
  new test with a mutant of the branch it covers. Order: continuation-token edges (the paging authorization boundary), `ValidateIndexes` mismatch
  branches, duplicate-key branches with nothing visible to converge on, schema gates, CAS on a missing session, retry convergence, corrupt stored
  payloads, error mapping for real index-command and driver errors, unacknowledged delete, real TTL expiry (both stores; the Checkpoint test also proves
  the TTL index's `doc_type` isolation).
- **Result:** nearly all mutants were killed; the one survivor (the explicit signature-length check, redundant with `FixedTimeEquals`) is equivalent.
  These tests found no production defect, and this slice changes no production code. The independent review of the slice later found one
  (R-058, fixed in L-057).
- **Follow-ups (not tested):** the `OperationCanceledException` rethrow catches (neutral; entry-check and mid-call cancellation are covered elsewhere);
  signed-but-malformed token payloads (need the signing key and its framing); `schema_version` missing or not Int32, and payload or parent fields missing
  entirely (shapes the stores never write); legacy duplicate-key code 11001; null `database` and `client` arguments of the new constructor overloads;
  a failing `StartSessionAsync`. Unreachable on a real server: first-batch-empty cursors and the `MongoDBIntegrationException` rethrows.
- **Verified:** Persistence tests repeated (the TTL pair 10 times together with the rest) without failure. A review found a race between the two TTL tests
  (one test's fast monitor could reap the other's document before its precondition check); fixed by checking before the TTL index exists.

### L-055 · 2026-12-10 · change · Verification of the Persistence slice and what remains

- **Ran:** the full suite on `net8.0`, `net10.0`, `net11.0` and `IngestionSamples.Tests` after most tasks; the no-Docker fast loop (`DOCKER_HOST` pointed
  nowhere) passes with no Integration class in it; mutation checks per test group; repeated runs of the Persistence tests; the `net472` compile on
  macOS; independent review rounds per task, findings fixed.
- **Did NOT run:** `net472` at runtime; Windows CI for this slice; `run-net472-tests.ps1` (L-051); the external-deployment TTL path (a bounded wait of up to
  a couple of minutes instead of the fast monitor); Atlas tiers; the weekly real-Atlas job.
- **Unverified (inferred, not run):** the real-Atlas `integration-persistence` job in `dotnet-integration.yml` (`MONGODB_URI` from a secret; push to
  `main`, weekly and `workflow_dispatch`; `--framework net11.0`; 45-minute timeout) now runs the whole real-server Persistence suite instead of a
  handful of tests, and each TTL wait on that path can take up to the bounded longer time. Nobody has timed it: time one `workflow_dispatch` run, or
  move the slow tests into their own category if it is slow.
- **Cleanup done on the way:** `IngestionSamples.Tests` links only `AtlasLocalFixture` and `MongoTestEnvironment` (it linked every `Infrastructure/*.cs`);
  shared helpers for `ReplaceIndexAsync`, the code-20 error (`ServerErrors`) and `WaitUntilReachedAsync`; `FastTtlMonitor` restores the parameter and
  reports both failures if the wait and the restore both fail.
- **Deferred follow-ups (minor):** regroup the new Behavior-test sections into dedicated classes (continuation tokens, index validation; the Checkpoint
  Behavior file is very large); `TenantAndWorkflowScopes...` varies only the tenant; `PagingTheSameSessionFromTwoTenants...` checks latest and index for
  tenant A only; redundant assertions in the two-writer test; `ServerErrors.CommandFailed` hard-codes the command `insert`; the `RealDatabase` drop
  test needs no Docker but sits in an Integration-tagged class; the `FaultInjector` race and `Hang` tests have never run on `net472`.

### L-056 · 2026-12-10 · change · Test fixes from three independent reviews of the Persistence slice
- **What:** fresh agents with no session context reviewed the committed slice through three lenses (test fidelity with their own mutants, concurrency and
  test infrastructure with stress runs, dependencies/docs/CI/PR stack). Fixed here: the driver-timeout coverage the old double tests had on the save's
  pre-check read, and every other catch that maps a driver `TimeoutException`, is pinned again (exact wrapper type, inner exception, call log, nothing
  stored); the server's "no transactions" reply is pinned inside a real transaction; a Session `Create`/`Set` retry with an unrounded explicit expiry
  converges (BSON keeps milliseconds); `FaultInjector` rejects a second rule for the same call; 30 s guards name the call they waited for (`HangGuard`);
  test classes dispose their database only if it was created; a misleading Session test name corrected.
- **Why the race tests pre-create the collection (verified, was "not investigated"):** without it the loser's counter upsert gets no fast `WriteConflict`
  (implicit collection creation defers the conflict to commit), so the loser never retries, the gate on its second call never fires, and the winner
  waits out its guard. The pre-create is now one helper with that comment.
- **Verified:** each new test fails under a scratch mutation of the production code it covers (all killed); full suite on `net8.0`, `net10.0`, `net11.0`
  and `IngestionSamples.Tests`; no-Docker loop with Docker unreachable; `net472` compile (0 warnings). **Not verified:** as L-051.
- **Follow-ups (minor):** a small `HangGuard` edge when the guard and the signal complete together; the code-20 test doesn't assert the call log; the
  `FaultInjector` duplicate-rule test needs no server but sits in an Integration-tagged class; a failing cancellation test can leave a stranded
  transaction that makes `RealDatabase.DisposeAsync` wait about a minute (bound the drop). The Session store's raw `TimeoutException` finding is R-058.

### L-057 · 2026-12-10 · change · Session store maps a driver `TimeoutException` (R-058)

- **Finding:** the independent review of the Persistence slice (L-056) found that `MongoDBAgentSessionStore` caught only `MongoException`, so a driver
  `System.TimeoutException` (no server could be selected) escaped raw from `GetAsync`, `CreateAsync`, `SetAsync`, `DeleteAsync`, `ListAsync`,
  `EnsureIndexesAsync` and `ValidateIndexesAsync`. The Checkpoint store and History already map it at every catch (L-040 to L-045).
- **Fix:** each of those catches is now `catch (Exception exception) when (exception is MongoException or TimeoutException)`, as in the Checkpoint store,
  with the wrapper each site already used for `MongoException`: `MongoDBPersistenceException` for create, set, delete and index provisioning,
  `MongoDBRetrievalException` for get, list and index validation. The inner exception is kept. Caller cancellation and the store's own deadline
  (`MongoDBTimeoutException`, a `MongoDBIntegrationException`) are unchanged. No public API change. Telemetry classifies by the wrapper, so a driver
  timeout is now recorded as `persistence` or `retrieval` (it was `unknown`), as for the Checkpoint store.
- **Tests (written first, failed with the raw `TimeoutException`):** one per catch in `MongoDBAgentSessionStoreBehaviorTests`, pinning the wrapper type,
  the inner exception, the `FaultInjector` call log and that nothing was written; the index pair uses `LazyCollection` for the driver's own
  server-selection timeout. A sibling test that overclaimed "concurrent" is renamed for the interleaving it runs.
- **Mutation:** reverting any one catch to `MongoException` fails its test (all killed).
- **Not fixed (follow-up, R-059):** the follow-up reads after a duplicate key (create, unconditional set), after a missed compare-and-swap (set) and
  after a delete that matched nothing sit outside any catch, so a `MongoException` or `TimeoutException` there still escapes raw. The Checkpoint store
  wraps its equivalent reads. Also in R-059: Get's catch now covers the agent's `DeserializeSessionAsync` (user code), so a `TimeoutException` from a
  custom deserializer is wrapped as `MongoDBRetrievalException`; narrowing the try to the read would avoid it.
- **Verified:** Persistence, Observability and Infrastructure tests on `net11.0`; no-Docker loop with Docker unreachable; `net472` compile (0 warnings);
  full suite on `net8.0`, `net10.0`, `net11.0` and `IngestionSamples.Tests`. **Not verified:** as L-051.

### L-058 · 2026-12-11 · change · Session store maps driver failures in its follow-up reads (R-059)

- **Finding:** R-059, from the review of L-057. The read of the existing session after a duplicate key (create, unconditional set), after a missed
  compare-and-swap (set) and after a delete that matched nothing ran outside any catch (or inside a catch handler), so a `MongoException` or
  `TimeoutException` escaped raw.
- **Fix:** the four reads go through `FindExistingForPersistAsync`, which maps both to `MongoDBPersistenceException` with the inner exception kept, as
  the Checkpoint store's read helper does. `GetAsync`'s try now covers only the `FindOneAsync` read, so a `TimeoutException` thrown by an agent's own
  `DeserializeSessionAsync` is no longer wrapped as `MongoDBRetrievalException`. No public API change.
- **Tests (written first, all failed before the fix):** one theory per follow-up read, run with a `TimeoutException` and a `MongoConnectionException`
  and pinning the wrapper, the inner exception and the `FaultInjector` call log; one test for the deserializer timeout, through a new optional
  `FakeSessionAgent.DeserializeFailure`.
- **Verified:** full suite on `net8.0`, `net10.0`, `net11.0` and `IngestionSamples.Tests`; `net472` compile (0 warnings). **Not verified:** as L-051.
  No separate mutation run: the red run before the fix is the check.

### L-059 · 2026-12-11 · change · History tests run on Atlas Local (R-050, History slice)

- **What:** every History test that ran on `HistoryTestDoubles` now runs on Atlas Local, or in the Docker-free fast loop when it makes no server call. This
  includes the History telemetry tests. Deleted: `HistoryTestDoubles.cs`, `HistoryTestDoublesTests.cs`, `FailingCollectionProxy.cs`, the
  `InterceptingCollectionProxy` and `TransactionTestInfrastructure.cs`. Added or changed: `FaultInjector` gained `OnCallCompleted`, argument-aware hooks and
  `ReplaceResult<T>`; `LostCommitReply` moved to `Infrastructure/` and re-wraps derived collections (an approved second wrapper, composes with
  `FaultInjector`); `CommandRecorder` and `RecordingClients` moved to `Infrastructure/`; `HistoryRealServerTestBase` and `LargeHistory`.
- **Real server vs double (tests now assert the real behavior):** a duplicate-key race first yields a `WriteConflict` and a driver re-run of the transaction;
  on a real standalone the driver itself throws `NotSupportedException` (the "client" shape), and the code-20 "server" shape is injected; a `FailAfter` insert
  aborts the transaction, so a retry starts clean. Two standalone-server tests skip under `MONGODB_URI`, citing R-057.
- **New tests:** index validation and provisioning failure mapping, the TTL-index check, counter repair after a racing clear, an abort that fails during
  cancellation, stored version field types.
- **Verified:** full suite on `net8.0`, `net10.0`, `net11.0` and `IngestionSamples.Tests` (also from a clean export); Docker-free loop; `net472` compile
  (0 warnings); the History category ten times under full CPU load; mutation checks per task; per-task reviews and three whole-slice reviews.
  **Not verified:** as L-051, and the weekly real-Atlas job's duration with the whole History suite (R-055).
- **Gap accepted (extends L-051):** the Windows `net472` job runs `Category!=Integration` without Docker, so the moved tests no longer run on .NET
  Framework in CI; see L-062 for what was won back.

### L-060 · 2026-12-14 · change · Session store follow-ups after an external review of R-059 (R-061; erratum to L-058)

- **Source:** four independent reviews (two lenses: missing coverage and unexpected behavior changes; two models) of L-058 and L-059.
- **Erratum to L-058:** (1) it said Get's narrowing stops a `TimeoutException` from a custom deserializer being wrapped. In fact any exception from the agent's
  `DeserializeSessionAsync`, including any `MongoException`, now escapes `GetAsync` unwrapped (was `MongoDBRetrievalException`), and the telemetry
  `error_category` of that Load failure is `unknown` (was `retrieval`). Decision (user): keep it. A failure in user code is not a retrieval failure, and it matches
  the write paths, where `ToRecordAsync` already ran outside the try. Now pinned by tests. (2) "as the Checkpoint store's read helper does" held for the exception
  mapping only: the follow-up reads used the collection's read preference, while the Checkpoint store forces primary (R-061, fixed here).
- **Change:** the four follow-up reads (`FindExistingForPersistAsync` only) read from the primary, as the Checkpoint store does. `GetAsync` and `ListAsync` are
  unchanged. A follow-up read still uses the collection's read concern, as in the Checkpoint store. The follow-up reads' telemetry `error_category` is
  `persistence` (was `unknown`), now pinned.
- **Tests (the behavior pins passed at once and were mutation-checked; the primary-read tests failed first):** deserializer failures of four exception types escape
  unwrapped with the same instance; telemetry classification for the deserializer failure and each follow-up read; caller cancellation and the store's own
  deadline during each follow-up read (a mutant that swallowed the cancellation, or passed no token, survived the earlier tests); the read preference on the wire.
- **Verified:** full suite on `net8.0`, `net10.0`, `net11.0`; Docker-free loop; `net472` compile. **Not verified:** as L-051.

### L-061 · 2026-12-14 · change · History index methods map a driver `TimeoutException` (R-060); deadline and cancellation tests

- **Fix:** History `EnsureIndexesAsync` and `ValidateIndexesAsync` now catch `MongoException or TimeoutException`, as the Session store does since L-057
  (`MongoDBPersistenceException` and `MongoDBRetrievalException`, inner exception kept). Test first, Docker-free over `LazyCollection`; it failed with the raw
  `TimeoutException`.
- **Tests:** the deadline and the caller's cancellation reach each History server call that a hang can hold: the load (`RetrievalTimeout`), the save's pre-check read,
  the duplicate-key follow-up read, the counter repair read and upsert, the batched clear's find and delete. A mutant that passed no token at any of these sites, or
  dropped `RetrievalTimeout`, survived the earlier suite. The index calls can't be held (`FaultInjector` doesn't wrap `collection.Indexes`): a Docker-free test shows the
  caller's token reaches them.
- **Finding, no change:** the index methods of all three stores apply no deadline of their own. The option documentation applies the timeouts to save, clear, load
  (History) and create, set, delete (Session store) only, so this is a design property, not a defect. The calls inside the save's and clear's transactions (the counter
  update, the insert, the transaction-support check, the in-transaction deletes) have no hold-based test yet.
- **Verified:** as L-060, plus 17 mutants killed.

### L-062 · 2026-12-14 · change · Docker-free History coverage restored in part

- **Why:** after L-059 the Docker-free loop, and with it the Windows `net472` job, ran about a fifth of the History tests, and provider line coverage there
  fell from about 1,090 of 1,182 lines to roughly 430 to 505 (two reviewers measured it).
- **Restored (tests only):** the Unauthorized-session test now uses a disposed client, because the call log no longer noticed a session started before the scope
  check (a mutant proved it); request-shape tests for the load find and the save's pre-check (filter, sort, limit, `MaxAge`, the `_id` hashing), with the scope
  discriminator checked against the Python contract fixture, which is the `net472` check of the hashing polyfills; the retry-state shape validation; the four
  database and client constructors; case-sensitive session ids and tenant trimming; the failed-agent-run paths. Fast-loop provider coverage went to 611 of 1,182
  lines and 120 of 278 branches.
- **Not restored:** everything that needs a server (save and clear transactions, retries, duplicate handling, repair, index checks) stays Integration. The `net472`
  runtime behavior of all of it is unverified until a Windows run.
- **Left open (ranked list kept by the reviewers, not taken):** duplicate-identity checks ignoring `framework_version` and `message_id`; the concurrent-clear
  branch of the batched delete; the clear telemetry `Empty` outcome; index key direction not validated; request-shape details (the batched delete's projection,
  ordered inserts, failed-attempt reuse order); `MongoDBTransactionSupport.IsUnsupported` edge cases; `MongoDBChatHistoryInFlightCancelTests` accepts "committed"
  and never asserts that a cancellation happened; R-049.
- **Verified:** as L-060.


### L-063 · 2026-12-14 · decision · Memory tests run on the real server; `FaultInjector` wraps search indexes (R-050, third slice)

- **Decision:** every Memory test that ran on `MemoryCollectionProxy`/`MemoryCollectionState` (provider, index manager, telemetry, deadline) runs on Atlas Local, or in the
  Docker-free loop when it makes no server call. The user chose, for the index manager's scripted states, to widen `FaultInjector` rather than keep a search-index double.
  Spec `docs/superpowers/specs/2026-12-14-memory-real-server-tests-design.md`, plan `.../plans/2026-12-14-memory-real-server-tests.md` (both untracked).
- **Rulings taken while carrying it out:** `ReplaceResult`/`ReplaceResultFromCall` on `SearchIndexes.ListAsync` may fabricate listings the server can't produce on demand
  (FAILED, long BUILDING, and an empty "not yet listed" or "vanished" listing for races); it never fakes a success, and each use carries a comment. This is wider than the spec's
  FAILED/BUILDING wording. Memory's fake-client doubles were deleted too: the plan assumed RAG used them, but RAG has its own copies.
- **`net472` runtime gap:** accepted again for the moved tests (as L-051); `scripts/run-net472-tests.ps1` is the mitigation.

### L-064 · 2026-12-14 · change · Memory tests moved onto Atlas Local; the Memory doubles are deleted (R-050)

- **Tooling:** `FaultInjector` wraps `collection.SearchIndexes` (rule names `SearchIndexes.<Method>`, same rule kinds) and gains `ReplaceResultFromCall`; its overlap rule rejects only
  real overlaps. New `Memory/MemoryRealServerTestBase` (bounded helpers for an index that is still building and a search that lags a store; a control-document form for "returns
  nothing"), `ObservedClock` (a `FakeTimeProvider` that records timer due times, so a test advances the clock only once the code is sitting in its delay), `ExceptionChain`,
  `ServerErrors.CommandFailed(code, codeName, message)`.
- **Moved:** the provider behavior, contract and integration tests, the index manager tests (real indexes for create, ensure, drop, mismatch and races; injected listings for FAILED,
  BUILDING, privilege errors and hangs), ownership and readiness, the Memory telemetry and deadline tests. Constructor, lifecycle and ownership tests use real lazy clients and run
  without Docker. Deleted: `MemoryCollectionProxy`, `MemoryCollectionState`, Memory's search-index manager proxy, the fake database and delete-result doubles, `MemoryIndexFixtures`
  and Memory's `FakeMongoClient*`. `RecordingEmbeddingGenerator` and `ListCursor<T>` stay in `Memory/MemoryTestDoubles.cs` (RAG has its own copies).
- **Added by the move:** a Review Focus set (two scopes never cross through search, list, delete and clear-session; an empty result is genuinely empty; request shapes on the wire),
  a deadline test where the embedding step hangs, and a coverage pass. Provider line coverage with Docker went from about 86% to 100%, the index manager from about 97% to 99%.
  Docker-free (what the Windows `net472` job runs) the provider went from about 82% to 78% and the index manager from about 92% to 56%: create, ensure, update, get and wait need a
  real listing, and a stand-in for one would be a new double. Accepted by the user.
- **Flake loop:** ten runs of the real-server Memory categories, about 21 s each; the only failure was the concurrent-`Ensure` test, fixed in L-066.
- **Not verified:** `net472` at runtime, Windows CI for this slice, the weekly real-Atlas job (now runs the whole Memory suite; never timed).

### L-065 · 2026-12-14 · decision · Atlas Local can't run a vector index update; the gap is accepted and filed (R-063)

- **Finding:** Atlas Local rejects `updateSearchIndex` for vector search indexes (`"mappings" is required`), so a successful update can't be produced there.
- **Decision (user):** the two update tests assert the manager's request and the server's rejection; `EnsureThrowsMismatchWhenTheIndexStillDoesNotMatchAfterUpdating` is not migrated, so
  `Ensure`'s re-inspection after a successful update is untested; filed as R-063. The weekly real-Atlas job's `integration-index-management` run is expected to fail on the two update tests until
  R-063 is done.

### L-066 · 2026-12-15 · change · Search index create recognises Atlas Local's "duplicate index names" error (R-062)

- **Why:** the real server showed what the double hid: when several `Ensure` calls create the same index at once, the loser's `createSearchIndexes` fails with
  `duplicate index names for the same collection` (not code 68, no "already exists"). `MongoDBSearchIndexes.IsAlreadyExists` missed it, so `Ensure` threw `MongoDBPersistenceException`
  instead of being idempotent (4 of 10 runs of the concurrent test). The shared helper means the RAG index manager had the same problem.
- **Change:** `IsAlreadyExists` also matches `duplicate index names`; a unit case pins the message shape and the concurrent test now passes. The idempotent `Ensure` re-inspects after an
  already-exists failure, and `Create*` still reports `MongoDBIndexAlreadyExistsException`, so the wider match hides nothing there. The user decided to fix it.
- **Verified:** concurrent test 10 of 10; full suite on `net8.0`, `net10.0`, `net11.0`.

### L-067 · 2026-12-15 · decision · A search against a missing vector index stays empty; an opt-in diagnosis is added (R-064)

- **Finding:** on Atlas Local `$vectorSearch` against a missing or still-building index returns nothing, with no error. That is the server's behavior, and ADR 0006 keeps the runtime
  providers from provisioning, so the provider can't make it an error without an extra call.
- **Decision (user, from three options):** an opt-in `MongoDBMemoryProviderOptions.DiagnoseEmptySearch` (default off). When a search returns nothing, the provider lists the index once
  (read-only, allowed by ADR 0006) and logs a warning if it is missing, not yet queryable or failed. Log only: no new telemetry tag (that would change the allowlist, ADR 0017); the
  warning does not name the index; once per provider instance per distinct problem; an inspection that fails never changes the result. Memory only; RAG has the same blind spot and
  gets the same option in its R-050 slice. Not chosen: documenting only, or validating once per provider instance on the first search (it would add a startup call and fail searches
  that race an index build).

### L-068 · 2026-12-15 · change · `DiagnoseEmptySearch` for the Memory provider (R-064)

- **Change:** the option, the diagnosis in the search path inside the retrieval deadline and on the same token, the `PublicAPI.Unshipped.txt` entry, a `CHANGELOG.md` line and a
  paragraph in the Memory development page. It does not check an index's type or definition (`ValidateVectorSearchIndexAsync` does).
- **Tests:** on Atlas Local and with injected faults: missing, not queryable, failed and stale-but-queryable indexes, one warning per distinct problem and a warning again after a healthy
  search or a different problem, hits make no list call, the default makes none either, a privilege error or timeout during the inspection is swallowed at debug level, and
  cancellation or the deadline during it wins. Eight mutants each fail an intended test.
- **Reviewed:** one independent review and one scoped re-review; the findings (cancellation in the swallow path, the reset on hits, a wording that overstated "not yet queryable") were fixed.
- **Verified:** full suite on `net8.0`, `net10.0`, `net11.0` and `IngestionSamples.Tests`, the Docker-free loop with Docker unreachable, `net472` compile, Release build of the library.

### L-069 · 2026-12-15 · decision · Use `latest` day to day; CI tests the earlier MongoDB versions and `preview` (R-065)

- **Decision (user):** local runs use the `latest` Atlas Local image, and CI also runs the earlier versions we support and `preview`. L-015's date-stamped pin (MongoDB 8.3.2) was only what
  `latest` resolved to on 2026-12-02, kept for reproducibility; no requirement picked 8.3 (`$rankFusion` needs 8 or later). `latest` is now 9.0.9, and undated tags are rebuilt in place, so a CI
  matrix needs dated tags or a digest.
- **Not done yet:** how the image is chosen and the CI matrix are tracked as R-065. The test image constant is unchanged until a trial of the 9.0 image has been read.

### L-070 · 2026-12-15 · decision · Trial of Atlas Local 9.0.9 (R-065); the pin stays for now

- **Trial (throwaway copy, repo untouched):** the suite ran against `9.0.9-20261214T150340Z` (`latest`; mongot 1.80.0). No provider change was needed, and a handful of tests failed because
  each asserts an 8.3.2 behavior that changed.
- **`$rerank` is still rejected** (code 40324 "Unrecognized pipeline stage name"), in every form tried (the provider's pipeline, other models, after `$search`, after `$rankFusion`). Atlas Local 9.x does
  not help the rerank tests: they stay as they are, and the doc statement that `$rerank` is unavailable on Atlas Local still holds.
- **Changed on 9.0.9:** a vector index `updateSearchIndex` succeeds (R-063's real coverage can come from the 9.x leg of R-065); a search against a PENDING index returns nothing instead of failing;
  a dropped index keeps answering for about a second; the `dynamic: { typeSet }` object form is a FAILED index; an updated search index is BUILDING but queryable for a few seconds; the server
  version is 9, so the below-9 rerank gate test fails. **Held:** duplicate create, malformed-mapping rejection, `$rankFusion`, time to queryable.
- **Decision:** the test image constant is not changed in the RAG slice. Moving it, and making the version-dependent tests aware of the server version, is R-065.
- **`preview`:** on 2026-12-15 it is the same build as `latest` (mongod 9.0.9, mongot 1.80.0, same source revision; the binaries are byte-identical and only an `image-type` file differs), and the suite gives the same
  result. It is the only prerelease tag on Docker Hub, so a CI leg for it adds nothing until `preview` moves ahead of `latest`.

### L-071 · 2026-12-15 · decision · Rerank tests: replacement-free on the real server, the rerank double may serve the canned-score tests, a real-Atlas smoke test is tracked (R-065)

- **What the rerank tests are worth:** they pin our pipeline wiring, the version gate, the mapping of a server rejection and the mapping of results. Every Atlas Local image (8.3.2, 9.0.9, `preview`) rejects `$rerank`
  (L-070), so none of them shows the feature works; only a real Atlas deployment with Native Reranking can.
- **Decisions (user, "go with your choices"):** (1) the real-server rerank tests that replaced `buildInfo` with 9.0.0 run without the replacement on a 9.x server (the real version passes the gate and the real 40324 rejection
  is reached); on older servers they branch or skip with a note citing R-065; that removes the `ReplaceResult` use outside the allowed list. (2) `RAG/RerankDoubles.cs` may also serve the tests that need a score the pipeline
  produces and the server cannot return (the score-mapping tests), not only the rerank tests: approved. (3) A smoke test against a real Atlas deployment with Native Reranking, skipped unless `MONGODB_URI` points
  at one, is tracked in R-065. (4) Not done: Docker-free coverage of tenant-filter placement through an extended double. (5) The below-9 gate test replaces `buildInfo` with an 8.x version (an allowed use), because `latest`
  reports 9.x.

### L-072 · 2026-12-15 · change · The tests run on the `latest` Atlas Local image and pull a newer one when it exists (L-069, L-070, L-071, R-065)

- **Change:** `MongoTestEnvironment` defaults to `mongodb/mongodb-atlas-local:latest`; `ATLAS_LOCAL_IMAGE` (a full image reference) selects another. An undated tag is pulled on each container start (a registry check; layers
  download only when the digest changed), a dated tag or digest only when missing. If the check fails (offline, rate limit) before the container exists and a local image is present, the run continues with it and says so;
  otherwise it fails with the "MongoDB is not available" message and the image name. The fixture prints the image and the server version once per process. This supersedes L-015's date-stamped pin and L-070's
  "the pin stays for now".
- **Tests:** a `TestServerVersion` helper reads the version from `buildInfo` once per process, and the tests that assert version-specific Atlas Local behavior choose their expectation from it (vector `updateSearchIndex`
  rejected on 8.3.2 and accepted on 9.0.9, so R-063's success path is now pinned on 9.x; a search on a PENDING index; a dropped index that keeps answering for about a second; the `dynamic.typeSet` form; BUILDING but
  queryable after an update). The below-9 rerank gate test replaces `buildInfo` with an 8.x version (an allowed use). The real-server rerank tests no longer replace `buildInfo` with 9.0.0 (L-071): on a 9.x server they reach
  the real `$rerank` rejection (code 40324), on 8.x they assert the version gate. Memory's post-update re-inspection is pinned too.
- **Verified:** the suite passes on `latest` (9.0.9) on `net8.0`, `net10.0` and `net11.0` and on the previous 8.3.2 build, `net472` compiles with no warnings, and the Docker-free loop passes with Docker really blocked
  (a macOS `sandbox-exec` profile, in `dotnet/AGENTS.md`). The earlier "Docker unreachable" runs used `DOCKER_HOST` pointed at a missing socket, which Testcontainers ignores by falling back to the default socket, so
  they proved less than they said; the unit-only loop starts no container (no Docker events) and passes under the real block.
- **Not done:** the CI version matrix and a dated-tag guard for pull requests (R-065); longer waits for a real Atlas rebuild (the 30 s bounds fit Atlas Local, unverified on Atlas); a digest in the log line.

### L-073 · 2026-12-15 · change · RAG tests run on Atlas Local; the RAG test doubles are removed except the `$rerank` one (R-050, R-063, R-065)

- **Change:** the RAG provider, index manager, search-index and Hybrid validation, context provider, security, contract and telemetry tests run on Atlas Local (`RAGRealServerTestBase`, `RAGSearchHelpers`, documents seeded
  before the index is created), or in the Docker-free loop when they make no server call (lifecycle, offline and option tests over `LazyCollection`). `FaultInjector` also wraps `collection.Database` (for `buildInfo`).
  `RAGTestDoubles.cs` is now `RAGTestSupport.cs` (the embedding stand-in and cursor helpers). `EndToEnd/InMemoryHistoryInteropTests.cs`, the last user of the old collection double, moved to the real server. The two
  existing integration files, which also support operator-provisioned deployments, are untouched.
- **Decisions (user):** the one remaining double, `RAG/RerankDoubles.cs`, is a canned-aggregate proxy for `$rerank` (rejected by every Atlas Local image, L-070) and also serves the score-mapping tests that need a score the
  pipeline produces and the server cannot return (L-071); the Docker-free coverage lost to the migration is reported and not restored (fast loop, rounded: provider about 89% to 58% of lines, index manager about 89% to 25%,
  context provider 100% to 37%; the full loop rose to about 98% to 100%), tracked as R-069; `ReplaceResult` may also substitute an old or unparsable server version (`Database.RunCommandAsync`) and an index definition the
  server refuses to hold (a malformed shape rejected at create), each use commented.
- **Rulings:** the vector "still stale after an update" case became an Atlas-Local-only rejection test while Atlas Local 8.3.2 was the image, and is covered on 9.x since (L-072); the real-server Hybrid rerank tests do not
  guard the rerank mapping (R-066).
- **Reviews:** per-task spec and quality reviews, five independent whole-slice reviews (fidelity, concurrency and infrastructure, docs/CI/API, missing coverage, unexpected behavior changes) and scoped re-reviews of each fix
  round. They found the embedding-phase cancellation and deadline paths unpinned (tests added), exact scores unpinned (exact-score tests added), the concurrency tests not forcing overlap (barrier added) and docs claims that
  were false (fixed); every new pin was mutation-checked. Follow-ups: R-065 to R-070.
- **Verified:** full suite on `net8.0`, `net10.0`, `net11.0` and `IngestionSamples.Tests` on `latest` (9.0.9) and, for the changed classes, on 8.3.2; `net472` compile; the Docker-free loop with Docker really blocked. **Not
  verified:** `net472` at runtime, Windows CI, the weekly real-Atlas job (the R-063 success branch and the 30 s index bounds have never run on real Atlas), `$rerank` on a real deployment.

### L-074 · 2026-12-15 · change · `DiagnoseEmptySearch` for the RAG provider (R-064, L-067, L-068)

- **Change:** `MongoDBRAGProviderOptions.DiagnoseEmptySearch` (default off, so no extra call), mirroring Memory's (L-068): when a search returns nothing the provider lists the index or indexes its mode queries (the vector
  index for `VectorAnn` and `VectorEnn`, the search index for `FullText`, both for `HybridRrf`, vector first) once, inside the retrieval deadline, and warns if one is missing, not yet queryable or failed. Each index kind keeps its
  own last problem, so a warning repeats only when that kind's problem changes or returns after a healthy search; the warning names the kind ("vector search index", "search index"), never the index; an inspection that fails
  is a debug log with the exception type and server code and never changes the result; cancellation and the deadline win. For HybridRrf the capability pre-check already throws for a missing or not-ready index, so the
  diagnosis covers an index that regresses inside that check's 30 s cache window. `PublicAPI.Unshipped.txt`, `CHANGELOG.md` and the RAG development pages are updated.
- **Tests:** every Memory test ported plus per-mode, per-kind and Hybrid-ordering cases; the review fix wave added `VectorAnn`, a failed inspection leaving the remembered problem alone, a failed vector inspection not
  skipping the search-index inspection, and the options default and `Copy()`. Each pin fails under its mutation. On Atlas Local 8.3.2 a search against a PENDING index fails instead of returning nothing, so the "not yet
  queryable" warning is exercised there through a replaced listing.
- **Reviewed:** a task review, a scoped re-review, and the whole-slice reviews (L-073); the findings (the HybridRrf docs claim, the unpinned branches) were fixed.

### L-075 · 2026-12-15 · change · CI runs a pinned Atlas Local image; a scheduled workflow covers `latest`, 8.3.x and `preview` (R-065 stage 1, L-069, L-072)

- **Change:** `dotnet/atlas-local-image.txt` holds one dated image reference. `evergreen/atlas-local-image.sh` (sourced) exports it as `ATLAS_LOCAL_IMAGE` unless a value is already set, and rejects an undated tag or a malformed line;
  `run-tests.sh` (integration suite) and `run-smoke-tests.sh` source it, and the GitHub build and Agent Framework compatibility workflows export it before the tests. `dotnet-atlas-local-matrix.yml` runs the integration
  tests weekly and on dispatch against `latest`, `8.3.2-20260608T114107Z` and `preview` (`net11.0` only) and logs the image digest and `mongod --version`. Local runs and the code default stay on `latest` (L-069).
- **Why:** CI used whatever `latest` was that day, so it could turn red with no change of ours (L-070), and the 8.x branches of the version-aware tests ran nowhere. A red scheduled leg now says the moving image changed; the
  pin moves only on purpose.
- **Tests:** a shell test for the helper (`evergreen/atlas-local-image.tests.sh`, mutation-checked); the integration suite ran locally on the pinned image, on `preview` and on 8.3.2; the smoke script ran with the pin.
- **Not verified:** the Evergreen YAML path, any GitHub Actions run (the matrix workflow's first run, runner Docker behavior and timing), the `latest` leg locally. `preview` reports the same server version as `latest` today, so
  that leg adds build coverage, not version coverage. **Open in R-065:** an 8.0 leg (unverified there), the real-Atlas native-rerank smoke test, the R-063 success branch on real Atlas.

### L-076 · 2026-12-16 · change · A fake-clock polling test no longer measures virtual time after the call returns (R-072)

- **Change:** `BoundedExponentialPollingTests.RunAsync_bounds_a_hung_attempt_by_the_remaining_overall_deadline` took the fake clock reading after `BoundedExponentialPolling.RunAsync` returned and required 50 to 52 s; under load the
  stepper in `FakeClockExtensions.RunAsync` ran several steps ahead during the loop's thread-pool continuation (56 s on Evergreen for #77 and #79, which stopped those runs in the unit phase). The test now records the virtual time inside
  the attempt token's cancellation callback (exact: it runs inside `Advance`), asserts exactly one attempt and a minimum elapsed time. No production change.
- **Verified:** the old test failed 2 of 60 runs under CPU load, the new one passed 60, then the whole class 150 more; a mutation that doubles the per-attempt deadline fails it; the Docker-free loop on `net11.0` passes.
  Not verified: Evergreen. **Not addressed:** #78's Evergreen stall (several tests timing out at 30 s together during the parallel integration phase), cause unknown.

### L-077 · 2026-12-16 · change · Real-server tests share a database per class; `[FreshDatabase]` opts out (R-073)

- **Change:** test project only. `RealDatabase.ForTestAsync` and `ForSharedTestAsync` give the tests of a class one lazily created database (static registry keyed by the test class type); before each test every non-system collection is emptied
  with a `delete` carrying `maxTimeMS` (a client-side cancel left the delete running on the server) and indexes are kept; the test that changed the collection, index, search-index or collection-option structure fails at its dispose (or, when its view
  was never disposed, at the next open, naming the earlier test). `[FreshDatabase("reason")]` on a method or class gives today's per-test database. `AF_TEST_ORDER=reverse|shuffle:<seed>` reorders the tests of a class to expose order
  dependence; `AF_TEST_RESET_TIMEOUT_SECONDS` raises the reset deadline. With `MONGODB_URI` the class databases are dropped when the assembly fixture is disposed; with our own container nothing is dropped. History, Persistence and the index-free
  Memory and RAG tests use it; the 112 `[FreshDatabase]` marks cover the structural, stranded-transaction, TTL, search-index and missing-collection tests. A fake-clock test measured virtual time after the call returned (R-072, L-076).
- **Why:** per-test databases cost catalog work that stretches into seconds in a CPU-limited container shared by parallel classes (R-073).
- **Verified:** per area, the converted classes pass in default, reverse and two shuffled orders (`net11.0`; reverse and one shuffle on `net8.0` and `net10.0`); the whole suite on all three frameworks; the Docker-free loop with Docker blocked; `net472` compile; the harness
  numbers in R-073; mutations (no reset, no drift check, dispose that drops) each fail tests; the drift check made a no-op shows no hidden dependence in reverse or shuffled order. **Not verified:** `net472` at runtime, Evergreen, real Atlas, whole-suite repeats under CPU load.
  **Honest result:** modest (about 11% faster at 1 CPU, none at 0.5 CPU, fewer and shorter drops); the rest of the cost is RAG and Memory search work (Tier 3, open in R-073).
- **Rulings:** the baseline of a class's first shared test is not enforced (mitigated by order runs); Memory and RAG search tests stay fresh; the large-seed History resets are accepted (measured, 10x deadline margin).
\n
### L-078 · 2026-12-17 · change · CI runs the integration tests on net11.0 only (R-074)

- **Change:** `dotnet-build.yml` and `evergreen/run-tests.sh` pass `--framework net11.0` for the integration phase; the unit phase is unchanged (every framework). `dotnet-atlas-local-matrix.yml` gets `net10.0` and `net8.0` legs. `run-smoke-tests.sh` is unchanged (it tests
  the packed package on every framework of the test project). `dotnet/AGENTS.md` and `evergreen/README.md` say so.
- **Why:** after the shared test databases (R-073), #77 to #80 still failed with one to three 30 s or 60 s timeouts per integration run on different tests: three frameworks at once mean three test processes and three Atlas Local containers on a 4 vCPU host.
- **Not verified:** that it stops the timeouts (CI is the only proof); Evergreen's failing tests were not read.

### L-079 · 2026-12-17 · change · Atlas Local starts before any test timeout and mongot is warmed (R-074)

- **Change:** `AtlasLocalFixture.InitializeAsync` starts the container when `AF_TEST_PREWARM_ATLAS` is `1` or `true` (bounded at 5 minutes; the CI integration phases set it: GitHub build, Evergreen `run-tests.sh`, the smoke script, the weekly matrix and the compatibility run); every start of
  our own container then creates a throwaway vector search index and waits until it is queryable (`AF_TEST_WARMUP_ATLAS=0` skips it). Tests: pure theories for both switches and an integration test that the warm-up ran. `AGENTS.md` says so.
- **Why:** the cold start counted against the first tests' 30 s and 60 s timeouts (R-074); the EF Core provider acquires its server in a fixture and warms the search service the same way.
- **Reproduced and fixed locally:** with an image not yet pulled, `DeadlineClockTests` failed with 30 s timeouts without the switch and passed with it (start of about 3 minutes before the first test). `tmpfs` data directories were measured and not adopted (no gain here).
- **Not verified:** CI (the only proof); a Linux runner's disk behavior with `tmpfs`.

### L-080 · 2026-12-17 · decision · All merged .NET code comes from us; theshanbhag's open .NET PRs are assessed, then taken or recorded, then closed

- **Decision (owners, 2026-12-17):** for now every merged .NET change comes from this stack. Their open .NET PRs (#58, #59, #62) were read against our code, the worklog, the review items and the ADRs. What is worth taking is taken at the right time as our own commits with a `Co-authored-by` trailer; the rest is recorded as review items; the PR is then closed with a note saying so. Nobody is contacted or commented on before that.
- **#62 (ABX-122, ABX-104):** the oversized-document check is taken, rewritten for our transactional exact-bytes save, widened to Session and Checkpoint (R-049, L-081). Public `MaxDocumentBytes` and `MaxContentLength` dropped; the recalled-memory text prefix folds into R-030; the Memory write hook, content listing and origin deletion are R-075, R-076; a store that catches only `MongoException` is R-077.
- **#59 (ABX-113, ABX-125, ABX-116):** mostly already covered by #50, #51 and #60 (RAG as one `User` message, History storing only external messages, the `$type: string` partial-index problem with the opposite and better fix, L-043). Taken: Session `ListAsync` filtered on the scope discriminator (L-082), Memory ignoring `_rag_generated` and an accurate `MapResult` comment (L-084). Dropped: stripping unsupported `AdditionalProperties` (silent data loss, against exact bytes), `memory-recall:{id}` rewriting (breaks verbatim `MessageId`), the History index change (needs an index migration and is worse). Source attribution visible to the model is R-078.
- **#58 (Atlas automated embedding):** take later with rework; conditions and the ADR 0006 finding are in R-079.
- **Decisions taken with it (user, 2026-12-17):** `MaxDocumentBytes` is an internal constant; the existing `MongoDBPersistenceException` is reused; no size check before the model call; the legacy-reservation cleanup on clear is dropped (L-083); #58 is closed with a pointer once its review item exists.
- **Credit:** `Co-authored-by: Venkatesh Shanbhag <91714892+theshanbhag@users.noreply.github.com>` on every commit that takes their code, tests' intent or design.

### L-081 · 2026-12-17 · change · Oversized History, Session and Checkpoint documents raise MongoDBPersistenceException (R-049; upstream #62, ABX-122)

- **Change:** `Internal/BsonDocumentLimits` measures each document exactly as it will be stored (the candidate with an empty payload, plus the fixed-width tail, plus the payload length: no second 16 MiB serialization). History checks right after the candidates are built, before any server call, and takes the existing non-retryable path (the attempt and its fallback ids are dropped, the sequence counter is never touched); Session `CreateAsync` and `SetAsync` check the document that will be stored; Checkpoint checks before the converge read and the transaction. Each write has a backstop that maps a driver `FormatException` (create, History insert, Checkpoint insert) or the server's 10334 refusal (Session set) to the same exception, but only when a full re-measurement shows the document really is over the limit. The message names the size and the limit, never the content. No public API change.
- **Observed (driver 3.14.1, Atlas Local 9.0.9; 8.3.2 checked for the error code):** the driver throws `FormatException` for an insert over `maxBsonObjectSize`; exactly 16,777,216 bytes is accepted, one more is rejected; a transaction holding one 16 MiB document commits. `Session.SetAsync` never gets a `FormatException`: the update is sent whatever its size and the server refuses it in three bands (resulting document over the limit, 10334; command over 32 MiB + 64 KiB, 10334; above the 48,000,000-byte message limit the connection is closed and the driver retries once, which is safe because `findAndModify` is a retryable write). A document the pre-check admits cannot produce an over-large command. This corrects the assessment's prediction.
- **Behaviour changes:** an oversized set with a stale `expectedVersion` now returns the size error (was `MongoDBConcurrencyException`); an oversized checkpoint whose id already exists with different content now returns the size error (was a conflict); telemetry classifies the failure as Persistence (was Unknown for the raw `FormatException`).
- **Tests (real server):** the boundary pinned with `$bsonSize` of the stored document for History, Session create and set, and Checkpoint; an escape-heavy case (emoji); no server call at all on rejection (`FaultInjector` and `CommandRecorder`); no retry-state entry and no counter movement; the exact-size helper's own tests. A `FaultInjector.OnCall` hook alters an insert's argument to force a measurement slip and exercise the History, Session create and Checkpoint backstops: the user approved this use (it fakes no success; `dotnet/AGENTS.md` says so). The Session set backstop is unreachable by construction (it re-measures what the pre-check admitted); its guard is pinned by a test where the server refuses a stored field the store does not write.
- **Not done:** a public `MaxDocumentBytes` option, a pre-check before the model call (it would serialize every request message twice per turn), a distinct exception type. Credit: upstream #62.

### L-082 · 2026-12-17 · change · Session ListAsync uses the scope index; explain tests for the Session and Checkpoint queries (upstream #59, ABX-116)

- **Change:** `MongoDBAgentSessionStore.ListAsync` adds `scope_discriminator == canonical discriminator` to its filter (the four dimension equalities stay as a guard). Before, for a first page of 4 of the user's 6 sessions among 186 documents: `SORT`, `COLLSCAN` examining all 186; after: `LIMIT`, `FETCH`, `IXSCAN` on `session_scope_lookup` examining 5. Every .NET writer stores the discriminator and it is a hash input of `_id`, so nothing `GetAsync` can reach is hidden. Python's session store hashes three dimensions (no `user_id`) into its own `scope_discriminator` and `_id`: a Python-written session was never reachable by .NET `GetAsync` and is, since this change, no longer listed by .NET `ListAsync` either (the physical payloads are not interoperable: `dotnet-session-store.md`).
- **Tests:** a list explain test on a collection holding many other tenants' and users' sessions; a behaviour test pinning order, paging, limit, isolation and expiry; explain tests for the other Session queries (get, set, delete) and the Checkpoint queries (latest, list, retrieve index, load, delete), all of which already used an index. Both Atlas Local images (latest and 8.3.2) pass. Credit: upstream #59.

### L-083 · 2026-12-17 · change · History clear no longer deletes legacy reservation documents (decision 4; precedent L-042(3))

- **Change:** the `DeleteMany({scope, _kind: "reservation"})` in the clear transaction had no usable index (every History index is partial on `_kind: "message"`), so every clear scanned the whole collection inside its transaction (`COLLSCAN`, 90 documents examined for a 6-document session; 10,090 against 10,006 on the batched path), and our index-use test only explained the message delete. It is removed, which drops the reservation step of L-038's and L-044's clear. Leftover reservations from pre-L-038 builds (no TTL) now stay: every read and index ignores them, the cost is storage, and the package was never released with them. Python's reservations carry a TTL and its own clear removes them. `RetryAttemptState.Token` (L-042(4)) was kept pending a separate decision: dropped in L-085.
- **Tests:** `EveryCommandAClearSendsUsesTheSessionIndexes` explains every command of both clear paths (5 and 10,005 messages; no `COLLSCAN`, documents examined at most the session's own) and fails if a scanning delete is put back; eight existing tests no longer expect the reservation delete and two now assert that reservation documents remain. Found by the upstream #59 assessment.

### L-084 · 2026-12-17 · change · Memory ignores RAG-generated messages on a direct store; MapResult comment corrected (upstream #59)

- **Change:** `MongoDBMemoryProvider` treats a message tagged by `MongoDBRAGContextProvider` (`_rag_generated`) like its other provider-attributed messages, so retrieved chunks passed by a direct `StoreAsync` caller are not stored (MAF's lifecycle path already stores only external messages). The comment on `MongoDBRAGProvider.MapResult` now says what the code does: it removes the internal score aliases from the fetched document itself (each driver result is a fresh document; the only test that searches twice over one double has no results). Real-server test red before and green after; an assertion in `HistoryKeepsMemoryAndRagContextOutOfTheTranscript` guards that Memory never stores the retrieved chunk. Credit: upstream #59.

### L-085 · 2026-12-18 · change · The write-only `Token` is dropped from the History retry state (supersedes L-042(4); R-080)

- **Decision (user, 2026-12-18):** the pending-attempt state no longer carries a `Token`. It was written only so the pre-L-038 reservation-based build could read the state after a rollback (L-042(4)); that build was never released and the same precedent as L-042(3) and L-083 applies, so rolling back to it is not supported. State written by an earlier pre-release build, which holds a `token`, still loads (System.Text.Json ignores the member); the state version and `StateKeys` are unchanged. `RetryAttemptState` is private, so there is no public API change.
- **Tests:** `APersistedRetryStateHasNoToken` (red before: the serialized state contained `"token"`; a mutation that writes it again turns it red) and the two existing load tests (state without a token, state written by the previous build with one). History category, Docker-free loop and the `net472` compile pass.

### L-086 · 2026-12-18 · change · History identifies a message by its id and content; schema 4 (R-054)

- **Decision (user, 2026-12-18):** option B. The framework's history is an append-only list in which one `MessageId` can recur with different content (tool-approval request, then the function call), so `stable_message_id` is `"<MessageId>#<hex SHA-256 of the payload bytes>"` for a message with a framework id, always derived (no read-then-decide). Rejected: replacing in place (diverges from the framework's list, drops the request from replay) and keeping the rejection with a documented workaround. Revises ADR 0008 (.NET section). Python unchanged.
- **Change:** `SchemaVersion` 3 to 4; schema 3 rows fail the existing incompatible-payload check. An identical retry is still a no-op; the same id with different content in one batch saves both, the same id with identical content in one batch is still rejected before any server call; a genuinely partial batch is still rejected. Messages without an id keep random retry-stable ids. No public API change beyond the constant's value.
- **Limitations:** (1) the same id and content emitted again after other content (A, B, A) cannot be told from a retry: a batch of only already-stored messages is skipped, but a batch that also holds new messages (the normal per-run save) fails as partly stored and the run throws; a client replaying an identical response can hit it. (2) A retry whose serialized bytes differ (serializer version across a mixed fleet, Agent Framework or Microsoft.Extensions.AI upgrade) derives different identities: all differing appends the batch again with no error, some differing fails as partly stored. The earlier doc claim of a duplicate-identity conflict for mixed fleets no longer holds.
- **Assumption, confirmed by the user (2026-12-18):** no schema 3 History data exists outside tests (schema 3 arrived in #51, 0.1.0-preview.1 is unreleased).
- **Tests (real server):** end-to-end approval flow with default and per-service-call persistence and a third run replaying cleanly; provider-level identity cases; the derivation reduced to the id alone turns them red.

### L-087 · 2026-12-18 · change · Checkpoint save ends its server transaction when cancelled or timed out (R-053 part 1)

- **Change:** The Checkpoint save (`SaveCheckpointAsync` and `CreateCheckpointAsync`) now does what History's save does (L-041, L-043, L-044): it stops before the commit when the token is cancelled, aborts the transaction with a short deadline of its own, and on a cancellation marks the session dirty and sends `killSessions` as a backstop. The abort, mark-dirty and kill helpers moved from the History provider into the internal `MongoDBTransactionSupport`, so both stores share one copy; History behaves as before. As in History, a cancel or timeout can reach the caller up to about 5 s later on a stalled link (the user's L-044 ruling applies; confirmed 2026-12-18).
- **Tests (real server):** `MongoDBCheckpointStoreCancelStrandingTests`: a save cancelled, timed out, or cancelled after its insert, on a client with its own server-session pool, then a save to the same session from another such client succeeds promptly and takes the next sequence; the cancel cases also on a Stable API strict client (`killSessions` rejected).
- **Mutation checks:** removing the callback abort fails only the two strict-API cases (on other clients the kill rescues the transaction); removing the kill alone fails nothing (the abort covers it; the kill is the backstop for a command still in flight); removing both fails every case; removing the throw before commit fails only the strict-API after-insert case; all four were re-run in the final review and held. So the strict-API cases are the ones that pin the abort.
- **Not verified:** real Atlas tiers (M0/Flex), as for History.

### L-088 · 2026-12-18 · change · History identifies a message without an id by a reserved position (R-028)

- **Decision (user, 2026-12-18):** a message with no `MessageId` (the common case: the framework assigns none to user or assistant messages in any persistence mode, shown by a spike over `InMemoryChatHistoryProvider`) is identified by a position reserved in the session's retry state, not by content alone (which would drop a genuine repeat such as "ok" twice as a retry) and not by the database sequence (which exists only after commit, so a retry after a lost reply would see it advanced). The direct `SaveMessagesAsync` keeps in-process-only retry safety, as before. A stored version 2 retry state is rejected with the existing migration guidance (the package is unreleased).
- **Change:** `stable_message_id` of an id-less message is `~pos:<lineage>:<position>`. The retry state (`mongodb_history_pending_batches`, version 3) gains a random `Lineage` and a counter `Next`, created the first time an id-less message is saved; a session that only saves messages with ids carries no extra state. When an attempt for a batch with id-less messages begins it reserves `[Next, Next + batch length)` under the retry lock and saves the state before any server call; the attempt keeps its `Base` (replacing the GUID map), and a failed retryable attempt keeps it for the retry. Two identical batches in flight reserve different ranges; a retry after another batch committed reuses its own range; a fresh state has a new lineage, so it cannot collide with older rows. Row shape and `SchemaVersion` (4) are unchanged; rows written earlier keep their GUID ids. A message with an id keeps `<MessageId>#<hash>`.
- **First design rejected (revised before implementation):** a cursor advanced after commit and seeded from the server. It would have dropped the second of two identical batches in flight and re-derived different ids for a retry after another batch committed.
- **Limitations:** (a) two processes restoring the same session state and saving the same content derive the same ids, so one message is stored; (b) a process with no persisted session state starts a new lineage, so a replayed batch duplicates (the narrow remainder, and the direct API across processes); (c) the position is a per-lineage counter, not the database sequence; (d) a batch retried from a restored bag older than the failed attempt, when a different batch reserved a later range in between, derives that range's ids, so same-content batches can collapse. The restored state must also already carry the lineage: a state persisted before the session's first id-less save starts a new lineage (limitation b).
- **Stale or forked state (final review, user ruling 2026-12-18):** a first version failed a save from a restored older or forked session state carrying different content (the position collided with committed rows: "incompatible stored data", or "partly stored" for a longer batch), so a re-run with a different model answer wedged every later turn if the app persisted state only after a successful run. Now a save whose `~pos:` rows hold different content, or are only partly stored, treats the state as stale: it starts a new lineage, re-reserves and saves once more (a second collision throws). Each retry attempt carries its own lineage so other attempts in the bag keep their ids. Identical content still converges with no rotation; conflicts on messages with an id keep their errors. Cost: a same-content prefix of the re-run batch is appended again, and a shorter batch whose messages match the stored rows at its positions is treated as already stored (limitations (a), (d)).
- **Test change:** `IncompatibleDuplicateKeyRaceFailsAndLeavesOnlyTheCursor` used a message without an id, so under the rotation it stores; it became `AnIncompatibleDuplicateKeyRaceOnAPositionIdentityStartsANewLineageAndStores` and `AnIncompatibleDuplicateKeyRaceOnAMessageIdFails` keeps the old failure covered.
- **Tests (real server):** retry from a restored older bag after a lost commit reply; retry after a different batch committed; repeated text in one session stored each time; concurrent identical batches; a fresh bag on a session holding the same text; mixed batch ordinals; a rejected oversized batch burns its range; per-run and per-service-call agent runs. Existing retry tests were moved to the position mechanism and the ones that asserted only "the state is gone" now assert the failed attempt and its base. Mutation checks (random id, advance only on success, fixed lineage, no rotation, rotating on message-id conflicts too, every attempt switching lineage) turn the new tests red.
- **Not verified:** `net472` at runtime; real Atlas; restoring a session across real processes (the tests restore a serialized bag in one process). The Begin-time state save (the first id-less save on a bag creates the lineage) is protected only by review and the existing in-flight tests: no test can interleave two threads inside it.
- **Open:** R-031 (Memory has no persisted position; needs its own design).

### L-089 · 2026-12-19 · decision · Memory keeps GUID ids for messages without an id; documented and pinned, no code change (R-031)

- **Decision (user, 2026-12-19):** keep the design: a Memory message with a `MessageId` has the stable id `hash(scope, MessageId)`; one without gets a GUID held in the session `StateBag` (`mongodb_memory_pending_batches`), saved before the insert and reused for the retry of the same batch. No production change.
- **Why History's design (L-088) was not copied:** Memory already persists its retry ids before the insert, so a retry from a restored bag after a failure or lost reply reuses them (the gap R-028 closed for History did not exist here). A position counter would add a permanent counter to every bag, and Memory's duplicate-key handler never compares content, so a stale or forked bag would silently drop different memories that land on the same position; History needed read-back comparison and lineage rotation to avoid that.
- **Rejected:** content-derived id (`hash(scope, role, text)`): idempotent in any process but deduplicates genuine repeats ("ok" in separate runs), a repeat no longer refreshes `expires_at`, `created_at` stays the first time; the same with the scope's session id in the hash (dedupes within a session only, same retention effect); a History-style lineage and position (above).
- **Limits (documented in the Memory guide, "Retry identity"):** a retry duplicates a memory without a `MessageId` when no state for the attempt survives (session not saved after the attempt began, a fresh session, the direct `StoreAsync` through another provider instance or process); identical text in separate successful runs creates separate memories, except that after a lost reply (fail-open) a later run with identical text in the same session reuses the failed slot and merges into one memory. The guarantee covers replaying an identical batch: with `PersistenceFailFast` an app that re-runs gets a new model answer, so a new batch, and the user message is stored again.
- **Change:** five real-server tests in `MongoDBMemoryBehaviorTests` (lost reply after commit then retry from a restored bag stores once; the fresh-session and direct-API cases duplicate; a message with an id is not duplicated from a new provider; identical id-less text in separate runs stores twice and leaves no state), and the guide section. Mutation checks turn them red (random retry ids, content-derived ids, `MessageId` ignored).
- **Not verified:** `net472` at runtime; real Atlas.

### L-090 · 2026-12-22 · change · Checkpoint listing projects the payload out (R-033)

- **Change:** the two finds behind `RetrieveIndexAsync` and `ListCheckpointsAsync` (`FindCheckpointPageAsync`) and the max-sequence lookup (`FindMaxSequenceAsync`) now carry an inclusion projection, so a listing no longer downloads up to a page of full checkpoint payloads to return ids. The page find projects the summary fields and the schema marker; the max-sequence find projects `sequence` only. An inclusion list, so a field added to the document later is not downloaded until a caller asks for it. No behaviour or public API change.
- **Tests (real server):** a recording client over 200 KB payloads checks that every listing find has a projection without `checkpoint` and with `sequence`, that the page finds carry the summary fields and schema marker, that the max-sequence find projects `sequence` only, and that ids, order, parents, expiry and continuation tokens are unchanged across pages. The incompatible-schema listing case was already covered by `ListLatestAndIndexReadsReportAnIncompatibleSchemaAsAMappingException`, which now runs against the projected queries.
- **Mutation checks:** removing the projection fails the new test only; dropping `parent_checkpoint_id`, `schema_version` or `created_at` fails existing tests as well; dropping `expires_at` fails only the new test (on its `ExpiresAt` value assertion and the wire-shape check).
- **Not done:** a covered query is not possible, and `GetLatestCheckpointAsync`, `LoadCheckpointAsync` and `RetrieveCheckpointAsync` still read the payload. The effect is shown by the wire shape of the commands, not by a timing measurement; no speed-up is claimed.

### L-091 · 2026-12-22 · change · Session store hides a logically expired session and replaces it on Create (R-018)

- **Decision (user, 2026-12-22):** hide everywhere, replace on Create (over "hide on Get only", "document only" and "skip"). A session whose `expires_at` has passed but which the TTL index has not yet reaped is treated as absent.
- **Change:** `GetAsync` returns null for it; `ListAsync` already did, and now judges expiry with the store's injectable clock (it used `DateTime.UtcNow`); `expires_at == now` counts as expired everywhere. `CreateAsync` over an expired document replaces it with one conditional `replaceOne` that matches the document it read (its version) and requires it to be still expired, and writes the expired document's version plus one. A versioned `SetAsync` on an expired session fails as "no session exists" and never revives it. A bounded loop (three attempts) handles the TTL index or another creator changing the document between the read and the replace, then one fresh read decides; running out of attempts reports lost races, not "different content". The schema check runs before the expiry check, so an incompatible document is reported the same everywhere.
- **Review rulings (2026-12-22):** the first implementation also made `DeleteAsync` hide expired sessions and the unconditional `SetAsync` replace them with a restart at version 1. Review probes showed that a stale holder of the old version could then overwrite or delete the new session (a version ABA), that erasure stopped working without a TTL index, and that the unconditional upsert gained a reaper race. Rulings: version tokens are opaque, so the replace continues the version instead of restarting it; `DeleteAsync` and the unconditional `SetAsync` are unchanged (Delete physically removes an expired document).
- **Limits (documented in the Session store guide):** expiry is judged by each process's own clock, so a process whose clock runs ahead replaces a session another process still sees as live; Create or Set with a past `expiresAt` returns a record that the next read hides; a retry of a Create made after the original session expired makes a new session instead of converging; a racing-creator winner is unique only when the new document is not itself already expired.
- **Tests (real server):** Get, List and boundary agreement; Create over an expired session (fresh content, continued version, new expiry); stale Set and Delete against the replaced session fail; concurrent creators over one expired session have one winner; a reaper deletion between the read and the replace; exhausted attempts; incompatible-schema consistency; Delete of an expired session still removes it. One existing test, `CreateWithDefaultExpirationRetryAfterExistingExpiryHasPassedConflicts`, asserted the old conflict and became `...ReplacesTheExpiredSession`.
- **Mutation checks:** removing the version term from the replace filter, the continued version, the insert retry, the expiry guard on Get, the expiry guard on versioned Set, and the post-loop re-read each turn the matching tests red.
- **Not verified:** `net472` at runtime; real Atlas.

### L-092 · 2026-12-23 · decision · Customer support reference app; its needs can set library priorities

- **Decision (user, 2026-12-23):** build a customer support app on MAF as our own work, MongoDB first and Postgres with pgvector second behind one store interface. Library work continues in parallel, and what the app needs from the library can be prioritized.
- **Change:** `dotnet/samples/CustomerSupport`: the agent, the refund workflow, the store interface, the MongoDB store and its tests. It has its own solution and adds its app-only package versions in its own `Directory.Packages.props`, so the library's dependency policy does not move. No UI yet.
- **Tests (real server):** hybrid help search, customers kept apart, one refund per order, a large refund approved or rejected after a restart, two managers at once, recovery of a refund whose process stopped, a conversation and a pending tool approval continued after a restart, memory recalled in a new conversation. The chat model and the embedder are scripted. Removing the ownership filter, the unique index, the memory user scope, the insert-only seed and the refund confirmation each turns its test red.
- **Library findings:** R-081 (new); notes on R-015 and R-037. R-045 applies as well: the app wraps our session store because it is not an `AgentSessionStore`.
- **Not verified:** a real model; real Atlas.

### L-093 · 2026-12-23 · change · Customer support app: web UI and Aspire host

- **Change:** a Blazor UI (chat with streamed replies, refund confirmation, refund approvals, help centre) and an Aspire 17 AppHost that starts Atlas Local in a persistent container. Any OpenAI-compatible endpoint works for the models; the default is LM Studio. Article titles are now in the full-text index. `YamlDotNet` is pinned over the version Aspire brings in (GHSA-r5w3-c3gf-w53h).
- **Checked in a browser** with a scripted stand-in for the model server: a cited answer, a conversation reopened after a restart, a refund confirmation that survives a reload, and a large refund approved after a restart of the whole app.
- **Library findings:** R-082 (new), and what R-030 does to a real request (note there).
- **Not verified:** a real chat or embedding model; `dotnet run` on the AppHost past Aspire's certificate prompt (the built host was run directly over HTTP); real Atlas.

### L-094 · 2026-12-23 · change · Ensuring a search index creates a missing collection (R-081)

- **Change:** the Memory and RAG Ensure methods create the collection when the server rejects the index because it does not exist (code 26), then try once more. Not tried up front: a provisioner that may manage search indexes but not create collections would start to fail. Create-only, update and validate are unchanged. The customer support app's own workaround is gone.
- **Tests (real server):** Memory provider, Memory manager and RAG (vector, search, hybrid) on a missing collection, concurrent callers, an existing collection never re-created, a refused `createCollection`, create-only unchanged. Always creating the collection, and not accepting "already exists", each turns a test red; the second only in the unit test, because a current server accepts re-creating an identical collection.
- **Not verified:** the error code on real Atlas (the message is matched as well).

### L-095 · 2026-12-23 · decision · Recalled memories are one labelled user message, without the current conversation (R-030)

- **Decision (user, 2026-12-23):** the framework hook gives the model one user message that starts with `ContextPrompt` and lists each memory with its date, original role and author, as the framework's own `ChatHistoryMemoryProvider` does with its results. Rejected: keeping the roles and only leaving out the current conversation, because an old assistant reply could still be the last message.
- **Current conversation:** the session of the storage scope, excluded inside `$vectorSearch`, so it does not use up results. A memory without a session still matches. New option `IncludeCurrentSession` (default false). A search scope that names a session is searched as given.
- **Also changed:** `ContextPrompt` is no longer sent as agent instructions; memory ids moved from the message to its text parts, and the source message id is carried as a property instead of being reused; `SearchAsync` fills `CreatedAt` and is otherwise unchanged.
- **Tests (real server):** the message shape, identity properties, stored line breaks, no re-storing, the current session in and out, a search limited to one session, the direct API. Removing the exclusion, ignoring a session in the search scope, and removing the marker each turns its test red.
- **Sample:** `MemoryAndRAG` seeded its memory in the session it then ran as, which is now left out. It seeds an earlier session, waits until that memory is searchable, and checks only recalled memories (its check counted the input, so it could not fail). Run against Atlas Local.
- **Not done:** a score threshold.

### L-096 · 2026-12-23 · fix · An unreachable server no longer fails an agent run in Memory and RAG (R-077)

- **Change:** the driver's `TimeoutException` (no server could be selected) is translated like a `MongoException` when Memory searches, stores, lists or deletes and when RAG searches. For a Hybrid or reranking search that includes the capability check that runs first, and a connection lost during that check; the public `Validate*` methods are unchanged. This is what ADR 0010 already says.
- **Memory store:** a document over 16 MiB is refused before the write, as in the other stores (R-049); any failure ends the retry attempt, so the next one reuses its ids. An exception that is neither a driver failure nor a timeout keeps its type and still reaches the caller.
- **Tests:** a real client with nothing listening, for every search mode and the Memory hooks; the size limit; ids kept after any failure; a connection lost during the index listing on a real server. All red before the change. Ending the attempt only for driver failures, and not translating the capability check, each turns its tests red.
- **Left open:** index management (R-083).

### L-097 · 2026-12-23 · decision · Index setup that can't reach the server throws MongoDBConnectionException (R-083)

- **Decision (user, 2026-12-23):** a new public exception, instead of the driver's `TimeoutException` or a mapped capability, retrieval or persistence error. An outage says nothing about the index or the deployment.
- **Change:** `MongoDBSearchIndexes` recognises a failed server selection, a lost connection and a paused connection pool before any caller's own mapping, so every Memory and RAG index method behaves the same; the RAG version check does too. A search still reports an outage as `MongoDBRetrievalException` (L-096), always with the driver's exception as the inner exception.
- **Tests:** every index method over a real client with nothing listening, and each driver call failing both ways. All red before the change.

### L-098 · 2026-12-23 · fix · Tests no longer time out waiting for search indexes on a machine with many CPUs (R-084)

- **Cause (measured):** one test per logical CPU against one search service that builds two indexes at a time. On 64 CPUs the full suite failed even when the machine was nearly idle.
- **Change:** at most 16 tests at once per process (fewer on a machine with fewer CPUs, so CI's 4-CPU hosts are unchanged); the search service builds 16 indexes at once; the container starts before the first test whenever a run includes an integration test, without `AF_TEST_PREWARM_ATLAS`; `ObservedClock` shows a timer only once it is registered. No timeout was raised and no test is retried or skipped.
- **Which change did what (full suite, two frameworks at once, three runs each):** faster builds with 64 tests at once still failed every time; 16 tests at once with the default builds failed once, from the clock bug; both together never failed and had the shortest index waits.
- **Not adopted:** a shorter change-stream wait in the search service (no clear gain), several containers per process, one shared index per class (R-073) and other timeouts: not needed.
- **Verified:** repeated full runs on every framework at once, and pairs of `net11.0` runs, without a failure. The machine was less busy than in the runs that failed, so heavy load from other work is not covered by this. CI has not run it yet.

### L-099 · 2026-12-23 · fix · The support app links the articles a real model cites (R-085 opened)

- **Seen:** the first run with a real model (gpt-oss-20b on llama.cpp). It cited `【wheel-warranty】`, the article's id in its own kind of bracket, so the answer had no link.
- **Change:** `search_help` gives the model only an article's title and text, so there is no id or URL to cite, and the app accepts both kinds of bracket.
- **Worked as designed:** recall in a new conversation (R-030), the refund confirmation, and a refund approved after the app was restarted.
- **Found:** a recalled old answer replaced a fresh search. Recorded as R-085, not hidden in the app.

### L-100 · 2026-12-23 · feat · An app can choose which messages Memory searches for and stores (R-085)

- **Decision (user, 2026-12-23):** expose the base class's message filters as options, and let the support app remember only what the customer says.
- **Change:** `SearchInputMessageFilter`, `StorageInputRequestMessageFilter` and `StorageInputResponseMessageFilter` on `MongoDBMemoryProviderOptions`, with the names, type and defaults of `ChatHistoryMemoryProviderOptions`. Unset, nothing changes.
- **Noted:** a filter replaces the framework's default, so it also sees messages from chat history and other providers. Recalled memories are still never stored again.
- **Verified with a real model:** the same question in two conversations. The second recalled how the customer rides, searched the help centre again and linked the article.
- **Trade-off in the app:** it no longer remembers what the assistant told a customer. Answers stored before this change stay until they expire.

### L-101 · 2026-12-23 · note · What the support app asks of the library

- Notes from the app added to R-034, R-035, R-052, R-075 and R-076; R-086 opened. No code changed.

### L-102 · 2026-12-24 · feat · One provider serves every conversation: identity comes from the session (R-015, R-037)

- **Decision (user, 2026-12-24):** the application sets a `MongoDBSessionIdentity` on the session and every provider reads it; the old options are replaced; the Session Store lists newest first; `MongoDBMemoryProvider.State` takes the storage scope first, like Agent Framework's own. [ADR 0019](decisions/0019-take-identity-from-the-session.md).
- **Change:** History, Memory and the Session Store lose their session, user and tenant options. History has a user in its scope, and Memory a tenant. The state factory moved from Memory's constructors to its options.
- **Checked first:** `$vectorSearch` can filter on a missing field (`$exists: false`) on Atlas Local 9.0.9 and 8.3.11, so Memory without a tenant does not search other tenants' memories.
- **App:** one history provider, one memory provider and one session store for all customers, instead of three per conversation.
- **Memory without an agent id** reads only memories stored without one, for the same reason as the tenant. `MongoDBMemoryScope` now trims like the identity, so clearing a user reaches what the hooks stored.
- **Not done:** checkpoints, and agents hosted in workflows or used as tools without a session, whose sessions the framework creates.
- **Found on the way:** `tests/PackageSmokeTest/nuget.config` was not valid XML (`--` in a comment), so the package smoke test could not restore. Fixed.
- **Existing databases:** `EnsureIndexesAsync` adds the Session Store's new index. Memory's index needs `MongoDBMemoryIndexManager.EnsureIndexAsync` (MongoDB 9.x) or to be dropped and created again: `EnsureVectorSearchIndexAsync` rejects the old one. Conversations saved under the old scopes are not found.

### L-103 · 2026-12-24 · fix · Several users can store memories directly at the same time (R-087)

- **Bug:** concurrent `StoreAsync` calls on one provider, with messages that have no id, failed with "retry state is invalid".
- **Fix:** the fallback ids are chosen under the lock that guards the retry state. The ids themselves are made as before.
- R-088 opened: failed direct saves that are never retried stay in memory.

### L-104 · 2026-12-24 · decision · Stored messages, sessions and checkpoints are readable documents (R-052)

- **User decision:** a document for all three stores, checked at each save, with JSON text for what a document cannot give back exactly. ADR 0020; ADR 0008's Binary payload is superseded for .NET.
- **Checked first:** documents with `$type`, `$ref`, dotted and empty names insert, update and read back exactly on MongoDB 7.0, 8.3 and 9.0.
- **Numbers:** fractions are `Decimal128`, not double, so they keep their digits. Doubles are never used: a review found that .NET Framework spells some small ones differently, so what one runtime stored would have read back changed on another.
- **Not content:** whitespace and the choice of escapes. Everything else must match, or the payload is stored as text.
- **Size limit:** a payload that fits only as text is stored as text. Text with many emoji now takes less room.
- **Versions:** History 5, sessions 2, checkpoints 2. Data from earlier builds is rejected; nothing has been released.

### L-105 · 2026-12-24 · decision · Agents get RAG through the framework's TextSearchProvider (R-035, R-068, R-078, R-034)

- **User decision:** use `TextSearchProvider`, delete `MongoDBRAGContextProvider`, and pass on only `http` and `https` URLs. ADR 0021; ADR 0010 revised for .NET RAG.
- **Checked first, with a scripted model:** both OpenAI clients send a message's text only, so our citations never reached the model. A follow-up was searched for on its own; `MaxRecentMessages` could not reach earlier turns. The framework's default format can be imitated by a passage.
- **Change:** `CreateTextSearchProvider`, with a line of JSON per passage and the last three user messages in the search text. The package now references `Microsoft.Agents.AI` directly; it already came with Workflows.
- **Memory:** it recognised retrieved chunks by the deleted class's marker, and now by the framework's source type, so it ignores what any context provider adds.
- **Accepted cost:** in an agent, a wrong option or index is only logged, by the framework and with the whole exception, which can name servers.
- **From the review:** a stored URL could end the Markdown link a model puts it in and start a `javascript:` one, so parentheses and spaces are percent-encoded. We write the JSON strings ourselves, because `System.Text.Json` escapes emoji and unusual spaces.
- **Support app:** its own search tool is gone.

### L-106 · 2026-12-24 · decision · The session store is the framework's AgentSessionStore (R-045, R-042)

- **User decision:** when two requests save the same session, the second fails. The framework's own stores let the last one win. ADR 0022.
- **Change:** `MongoDBAgentSessionStore` derives from `AgentSessionStore` and keeps its own methods. The host's isolation key is the user; an unknown agent or partition is refused; `MapSessionKey` replaces those rules. The internal codec interface, made for this day, was not needed and is gone.
- **Conversation id:** the OpenAI Responses host saves every response's session under a new id. Resetting the id on load would have emptied Chat History after each turn, so the contract's load keeps the stored one for the same user and tenant.
- **From the review:** comparing versions was not enough. A deleted and restarted session has the old version again, so an old request could overwrite it, and a save whose reply was lost blocked every later one. Each save now writes a random `save_id`, and that is compared. R-089 opened for the store's own methods.
- **Checked** behind the real AG-UI and Responses hosts of 1.28 and 1.29: users with the same thread id stay apart, and chains keep their history. Of two AG-UI requests at once, the loser's connection is dropped after its answer.
- **Not supported:** Foundry hosting, which creates sessions itself and so runs them without an identity.
- **Support app:** uses the contract; its own version handling is gone.
- **R-042 closed:** the framework's methods take the agent on every call as well.

### L-107 · 2026-12-24 · decision · Memory reaches only what a scope names, expires, and recalls less noise (ABX-110, ABX-109, ABX-116, ABX-141, ABX-142, R-086, R-088)

- **User decision:** a scope without a user matches only memories stored without one, and reaching everyone's is explicit, as `AnyUser`, `AnyAgent` and `AnyTenant`. ADR 0019 revised.
- **Bug:** nothing created a TTL index for Memory, so `Retention` never deleted anything. `EnsureIndexesAsync` does, and `ValidateIndexesAsync` checks. All four stores now share one implementation (`RegularIndexes`), which compares an existing index with the definition it would create.
- **System messages** are neither stored nor recalled: they are instructions, and recalled ones would come back as something that was said.
- **Candidates:** 20 for each result, as MongoDB recommends, in Memory and RAG. Hybrid's two input limits keep the old default.
- **Recall:** `MinScore`, and the score on each entry. There is no default, because the scale depends on the embedding model: in a small trial with the app's model, related and unrelated messages overlapped.
- **Failed direct saves:** Memory and History keep the ids of the 1,000 most recent ones. An older one that is retried can be stored twice.
- **Support app:** creates the indexes, recalls only from 0.77, and lists under an answer what was remembered with its score. Checked with real models: a question about chains recalled the cassette and not the address, and another customer got neither.
- R-090 opened: a search service that is still starting is reported as an unsupported deployment.
- **Existing databases:** call `EnsureIndexesAsync`. Memories stored with a user are no longer found by a scope without one.

### L-108 · 2026-12-25 · fix · Bugs found by the deep review that need no new API (R-091 to R-098, R-067)

- **History:** a shortened conversation no longer starts with a tool result or a confirmation that belongs to a message before it.
- **Memory:** an embedding timeout and unreadable stored memories no longer fail the run, expired memories are not recalled, and warnings name the cause.
- **RAG:** the same for an embedding timeout and unreadable documents, ids of any type but null, and the last 4,000 characters of a long text are searched for.
- **Index managers (behavior change):** `Ensure*` never changes an existing index. ADR 0006 has a .NET note, and so does ADR 0010 on what counts as operational.
- **Hybrid:** searches go on while an index is rebuilt. Atlas Local really refused them before the change.
- **Session and Checkpoint stores:** filters carry the shard key. Not run on a sharded cluster.
- **Tests:** those that expected `Ensure*` to update, and a cancellation nobody asked for to end the run, now expect the opposite.
- **Left for later:** the refused resend and the ids that depend on a JSON setting, because fixing them changes stored formats.

### L-109 · 2026-12-25 · fix · The support app's bugs from the deep review (R-100; R-099 opened)

- **Conversation:** all confirmations of one answer are answered in one turn, and a missing answer is an error. The session is loaded for each turn. A message is refused while a confirmation is pending, because the framework would take it for a refusal.
- **Two windows at once:** both turns are kept and the page says so. The first saved session stays, unless the later turn asked for a confirmation (R-099).
- **Refunds:** new status `Approved`. The decision is stored before paying, and only the caller whose decision was stored pays. Once a minute the app finishes refunds that got stuck. The unique index has a new name because its filter changed; the old one in existing databases is harmless.
- **Agent:** the order tools say what happened to a refund, and so does the answer to a second request.
- **Embedding model:** its name and dimensions are stored. A change embeds articles and memories again and rebuilds the vector indexes.
- **Pages:** guards against double events, a Stop button, errors shown instead of a dead page, a reset button. Leaving the page stops the turn; nothing of a stopped turn is stored, but a refund it already requested stays.
- **Tests:** bUnit for the pages. It brings in `Microsoft.Extensions.Validation` 10.0.13, so the app pins 10.0.16 (GHSA-rqwp-67g9-2w53). `CUSTOMER_SUPPORT_TESTS_URI` runs the tests on a server that is already running.
- **Not done:** deleting `ISupportStore`, a fixed database port, and the conversation list's limit of 50. They are not bugs, or belong to later steps.

### L-110 · 2026-12-25 · change · Agent Framework 1.29 is the oldest supported version, and the net8.0 target is gone

- **Why together:** Agent Framework 1.29 has no net8.0 or net9.0 build, and on .NET 8 serializing a `ChatMessage` fails with it. Pull requests now test what new users install, not 1.28.
- **Targets:** `net11.0`, `net10.0`, `net472`. .NET 8 and 9 are out of support.
- **Floors:** Agent Framework 1.29.0 and what it requires: `Microsoft.Extensions.AI.Abstractions` 11.0.1, `Microsoft.Extensions.Logging.Abstractions` and, on `net472`, `System.Diagnostics.DiagnosticSource` 11.0.0. `System.Text.Json` and `Microsoft.Bcl.AsyncInterfaces` are at 11.0.1, because 11.0.0 is vulnerable (GHSA-jhxf-6qff-p2jg, GHSA-mr7c-36pq-2g89).
- **`System.Text.Json` is referenced on `net472` only.** On `net10.0` NuGet leaves the package out only up to the runtime's own version, so a reference to 11.x would put it into every `net10.0` app. The framework does not do that either.
- **Sessions:** the hosts of 1.29 say which agent a session belongs to, so agents that share a store by mistake get an error instead of each other's sessions (ADR 0022).
- **CI:** no .NET 8 runtime, the weekly matrix covers `net10.0`, and the package smoke test runs on `net10.0`.
- **Compatibility runs:** GitHub runs scheduled workflows from the default branch only, so the weekly run does not test this stack. Until it is merged, run `dotnet/scripts/verify-agent-framework-compatibility.ps1` by hand after each Agent Framework release.

### L-111 · 2026-12-25 · decision · Stored ids and versions have one rule, and nothing is kept in the session (R-028, R-031, R-088)

- **ADR 0023.** ADR 0008 and 0018 revised. This is the format to release with.
- **Ids:** a hash of length-prefixed values. The old ones went through `ToJson`, which a global driver setting changes, or put `|` between values, so a session id could imitate another tenant's scope in Memory.
- **History (schema version 6):** a message with an id is stored once, one without is always new. Agent Framework 1.29 hands a batch over once and never again after a failure, so the retry state protected nothing. It is gone, and with it the "partly stored" error that broke a conversation when a client sent a turn again.
- **Memory:** a message without an id is identified by scope, role, author and text. This reverses L-089, which feared losing repeats and their retention: a repeat now moves the expiry on, and one memory is enough for a search.
- **Versions:** a document of another version is not read, but it can be deleted, cleared and replaced. `framework_version` is gone; nothing ever raised it.
- **Session store:** `SetAsync` without an expected version tries again when it loses the race to insert. And of two requests that start the same session, the second save now fails also when both sessions are equal, as L-106 promises. The retry state used to make them differ; the support app's test for two windows found it.
- **Tests:** one stored document of each kind as a file, written, read and continued. A separate program computed the same ids. The files showed that History's counter was an Int32 while every other sequence is an Int64; now it is one too.
- **Not done:** Memory still has no `schema_version`. R-101 opened.

### L-112 · 2026-12-25 · decision · Memories have a schema version (ADR 0023)

- **User decision:** Memory gets a `schema_version` before the first release, like the other stores. It starts at 1. The user also accepted the behaviours of L-111.
- **Another version:** a search leaves such a memory out with a warning, because an agent can go on without it. Only when nothing else was found does a direct search throw. Lists show it and deletes delete it.
- **No version:** memories from earlier builds have none. They are read as version 1, because the rest of the document is the same.
- **`VectorFieldName`** can't be `schema_version`.
- The package README still said that History's version is 5. It is 6.

### L-113 · 2026-12-25 · decision · One constructor for each type, consistent options, and nothing to dispose (R-021, R-025, R-040)

- **ADR 0024** supersedes ADR 0005 for .NET. First part of step 6 of the plan; one setup call, dependency injection and a smaller API follow in their own branches.
- **Constructors:** 52 became 7, each from an `IMongoDatabase`. No type is disposable: disposing a `MongoClient` closes no connections, so owning one had no effect. Checked with driver 3.14.1 on Atlas Local: two clients with the same settings shared their connections, which were all still open 15 seconds after both were disposed, and a third client used them.
- **Options:** classes with setters, copied when the provider is created. The collection name and the number of dimensions are options.
- **Renamed:** `DefaultExpiration` to `Retention`, `TopK` to `MaxResults`, Memory's `IndexName` to `VectorIndexName`, History's `StoreInput...Filter` to `StorageInput...Filter`. `Similarity` is an enum.
- **Signing key gone:** a checkpoint page token only says where a page ended.
- **Tests:** the ones about owned clients are deleted with the code they tested. The public constructors have their own. New ones reject a page token of another format version or with more bytes. The test helpers that read every page now fail when a page brings nothing new: with a token whose position was ignored, they ran for ever.
- **Left for step 7:** an `ApplicationId` for checkpoints. It changes their ids, and so may the user in their scope (M8), so both are decided together.

### L-114 · 2026-12-26 · fix · A session list test no longer fails when two sessions are saved in one millisecond

- `SessionListUsesTheScopeIndexAndExaminesOnlyTheListedSessions` failed once in CI (#108). It saved its sessions on the real clock and allowed the second page to examine one session more than it lists: the one the first page ended with. A page's range starts at that session's `updated_at`, so another session of the same millisecond is examined too. The query is right.
- The test now gives each session its own time. Two sessions with the same time gave exactly the failure from CI.

### L-115 · 2026-12-26 · change · One setup and one validation call (History, Memory, Sessions, Checkpoints)

- Part 2 of step 6. The user chose: an existing index is never changed (the error says to change it, or drop it and set up again); a store that was never set up says so at first use; RAG gets a search analyzer.
- `IMongoDBIndexSetup`: `EnsureIndexesAsync(options)` creates what is missing and by default waits for search indexes (5 minutes, with progress); `ValidateIndexesAsync` changes nothing. `MongoDBIndexSetup` runs several at once. Memory's call includes its vector index; `EnsureVectorSearchIndexAsync` and `ValidateVectorSearchIndexAsync` are internal. Ensure returns no index names.
- R-090 is resolved: a search service that is still starting is waited for, and otherwise reported as not reachable yet.

### L-116 · 2026-12-26 · change · RAG sets up its own indexes, with a similarity and a search analyzer

- `MongoDBRAGProvider` implements `IMongoDBIndexSetup` from its options, in every search mode. The vector modes had no validation at all.
- New options `Similarity` and `SearchAnalyzer` (R-082). Unset, setup creates the server's defaults (cosine) and validation accepts any.
- The separate Search, Hybrid and rerank validation methods are internal. Validation checks the server version for `$rerank`, not whether Native Reranking is switched on.

### L-117 · 2026-12-26 · change · A store that was never set up says so at its first use

- History, Sessions, Checkpoints and Memory look once per instance for their ordinary indexes, by name, and throw `MongoDBIndexMissingException` naming `EnsureIndexesAsync`. Without them nothing is unique and nothing expires. An identity that may not list indexes is let through.
- Arguments are validated first. An agent run fails too, although Memory fails open.
- Only the public constructors check. The internal ones, which only tests use, take collections that stand in for MongoDB; setting up in every fixture was the alternative, for about 455 tests.
- An application now needs `listIndexes` at run time for the check to work.

### L-118 · 2026-12-26 · change · `DiagnoseEmptySearch` is on by default (Memory and RAG)

- A missing search index gives empty results, not an error, so it only warns. Chosen by the user; supersedes the default of L-068 and L-074.
- Cost: one `$listSearchIndexes` for each empty search (two for hybrid), also when the index is healthy, for example for a user with no memories yet.

### L-119 · 2026-12-26 · change · The index managers and their types are internal

- `MongoDBMemoryIndexManager`, `MongoDBRAGIndexManager`, the two index definitions, `MongoDBIndexInfo`, `MongoDBIndexComparison`, `MongoDBIndexStatus` and `MongoDBIndexAlreadyExistsException` (only the create-only methods threw it). `IMongoDBIndexSetup` is the public way to set up and validate. The managers are now used only by tests.
- Samples, the support app and the package smoke test use `IMongoDBIndexSetup`. Samples that drop the index they made use the driver. `MemoryAndRAG` now sets up its own Memory collection, and `MemoryQuickstart` sets up before it stores: both would have failed at their first call (L-117).

### L-120 · 2026-12-26 · fix · A rejected `$rerank` in hybrid search is no longer reported as `$rankFusion`

- Found by running the `RAGReranking` sample. With reranking on, the server's "unrecognized stage" code (40324) matched the `$rankFusion` case first, whichever stage it named. A rejection that names `rerank` is now the reranking error. Older than this branch.

### L-121 · 2026-12-26 · change · Documentation for index setup (ADR 0025)

- ADR 0025 supersedes ADR 0016 for .NET. README, changelog, least-privilege, threat model and development guides describe `IMongoDBIndexSetup`; the dated RAG slices keep their history, with a note that the methods they name are internal.

### L-122 · 2026-12-26 · change · The session store refuses a host's key that names no user

- A key without an `isolation` partition, read without `MapSessionKey`, is a `MongoDBConfigurationException` unless `AllowSessionsWithoutUser` is set. Everyone who gave the same session id shared the session. Agent Framework 1.29 can send such keys although isolation is configured (microsoft/agent-framework#10681, open). Calls with a `MongoDBSessionIdentity` are unchanged.

### L-123 · 2026-12-26 · change · Registration in a service collection (R-039, ADR 0026)

- `AddMongoDBAgentFramework` in the main package, with `Add*` for each component, by type or keyed. The name is the default `AgentId` for History and Sessions, not for Memory, where an `AgentId` narrows recall.
- Startup setup or validation is opt-in. Validating by default, as the review proposed, would make every application need MongoDB and ready indexes in order to start.
- New dependencies: DI and Hosting abstractions and Options, floor 11.0.0. Only the DI abstractions already came with Agent Framework.
- The support app registers through it. Its tests build the store from the services.

### L-124 · 2026-12-26 · change · RAG is "retriever", and six public exception types (ADR 0027)

- `MongoDBRAGProvider` is `MongoDBRetriever`, with `MongoDBRetrieverOptions`, `MongoDBSearchResult`, `MongoDBSearchFilter` and `AddRetriever`. The exception base is `MongoDBAgentFrameworkException`.
- An unreachable server or passed deadline is `MongoDBUnavailableException` for every operation; telemetry category `unavailable` or `timeout`. Bad arguments are `ArgumentException`; a run without an identity is `InvalidOperationException`. Other former types are internal.
- Chosen by the user, who did not want anything marked experimental.

### L-125 · 2026-12-26 · change · Memory has one `ClearAsync`, and pages like the other stores

- `ClearAsync(scope)` replaces `ClearSessionAsync` and `ClearUserAsync`: a scope with a session clears that session alone, otherwise it needs a user and an application or agent. Unlike `ClearUserAsync`, a session in the scope is no longer ignored.
- `ListAsync(limit, continuationToken)`; the page has `ContinuationToken`.

### L-126 · 2026-12-26 · change · The checkpoint store is the framework's contract (ADR 0028)

- `SaveCheckpointAsync`, `LoadCheckpointAsync`, `GetLatestCheckpointAsync`, `ListCheckpointsAsync`, `DeleteCheckpointAsync` and their three result types are gone; `DeleteCheckpointsAsync(sessionId)` is new. With them go caller-chosen IDs, converge-or-conflict retries and listing tokens.
- A save no longer reads before its transaction, so on a standalone server the capability error now comes from the server's reply.
- The session's sequence counter is kept by a delete: a save racing it could otherwise restart numbering and make an older checkpoint the latest.

### L-127 · 2026-12-26 · change · Memory is a `MessageAIContextProvider`

- `AIAgentBuilder.UseAIContextProviders` takes it, so it works on any agent.

### L-128 · 2026-12-26 · change · Memory's result types are not positional records

### L-129 · 2026-12-26 · change · Telemetry conventions

- Completed and cancelled operations log at Debug. `MongoDBAgentFrameworkTelemetry` publishes the source and meter names. Tags are `mongodb.agentframework.*` (the prefix the histogram already had) and `error.type`.
- Not changed, though the review also named them: the histogram is in milliseconds, and cancellation sets an error span status. Log field names and event IDs are as before.

### L-130 · 2026-12-26 · change · Searches stop after five seconds by default

- `RetrievalTimeout` of Memory and the retriever defaults to 5 s; `null` removes it. History and the stores are unchanged.


### L-131 · 2026-12-27 · change · The internal index managers are deleted (ADR 0025)

- `MongoDBMemoryIndexManager`, `MongoDBRetrieverIndexManager`, `MongoDBIndexInfo`, `MongoDBIndexAlreadyExistsException` (with the `index_already_exists` error category) and the helpers only they used (create-only, update, drop, list all) are gone. Nothing but tests used them (L-119).
- Their tests of what a user can still reach now go through `IMongoDBIndexSetup` (`SearchIndexSetupFaultTests`, `SearchIndexSetupTelemetryTests`, `UnreachableServerTests`), each checked by breaking the code it covers. Tests of create, update, drop, list and get went with those operations.
- One difference from the managers: without waiting, a new index that the listing does not show yet is not an error.

### L-132 · 2026-12-27 · decision · Step 7 and what it leaves alone

Taken with the user. Those that change code are not built yet.

- One search-index listing for each empty search is accepted (L-118); time it on real Atlas.
- Memory stores only what the user said by default; an app opts into replies with `StorageInputResponseMessageFilter = m => m`.
- An identity that was only deserialized is refused unless the app opts in. Test a workflow resumed from a checkpoint.
- Checkpoints get an optional per-caller view that adds tenant and user to the scope; the plain store stays.
- One minute is the default deadline of every read and write that has none (History, Sessions, Checkpoints, Memory writes). Memory and RAG search stay at 5 s.
- The session conflict setting waits for the two-request trial. No minimum length for stored memories.
- R-089 is fixed: the session `Version` includes the save ID.
- The package stays one package (R-011).

### L-133 · 2026-12-27 · change · Memory stores only what the user said

- A null `StorageInputResponseMessageFilter` stores no reply; `static messages => messages` stores them all (L-132). The other two filters and `StoreAsync` are unchanged.

### L-134 · 2026-12-27 · change · A restored identity is not acted on (ADR 0029)

- Chat History and Memory refuse an identity that was only read back with a session; `SetMongoDBIdentity` or the Session Store's load is needed, or the new `TrustStoredIdentity` option.
- A hosted workflow resumed from a checkpoint works with a `DelegatingAIAgent` that sets the identity on create and on restore, or with the option. Without either the run fails.

### L-135 · 2026-12-27 · change · A checkpoint view per user (ADR 0030)

- `MongoDBCheckpointStore.ForUser(userId, tenantId)`: a view whose documents carry `user_id` and whose ids include the user. The store's own documents and ids are unchanged, and it cannot see a view's.
- The support app's refund workflow keeps using the plain store.

### L-136 · 2026-12-27 · change · Every read and write has a deadline

- `RetrievalTimeout` and `PersistenceTimeout` of History, the Session Store and the Checkpoint Store, and Memory's `PersistenceTimeout`, default to 1 minute; `null` removes them.
- A History clear is under the same deadline. A very large one can pass it, and running it again finishes it.

### L-137 · 2026-12-27 · fix · An old session version cannot match a new session (R-089)

- `Version` is the version number and the save id, `3.<id>`. `expectedVersion` compares both. A bare number, the old form, is an `ArgumentException`; nothing has been released.

### L-138 · 2026-12-27 · change · Step 9: measurements

- A twelve-turn test with History, Memory and RAG and the pairs (ABX-113). `docs/development/dotnet-evidence.md` has the numbers for workflow session size, cost per turn, load, overlapping requests and the support app.
- Found: R-102 to R-105. The README now says to give a hosted workflow a checkpoint store, and the review document's index diagram no longer shows the deleted managers. No code changed.

### L-139 · 2026-12-27 · change · A session save that changes nothing is not a conflict (R-102)

- `SaveSessionAsync` succeeds, writing nothing, when the stored session holds what it would write. Chosen by the user over a setting and over last-save-wins. `SetAsync` and `CreateAsync` are unchanged.
- Checked first through a real AG-UI host: with History and Memory in MongoDB, two overlapping runs serialize identical sessions.
- Accepted with it: a change both runs made in the same way (a counter each increased by one) is stored once.
- Two equal new sessions no longer conflict either; a test asserted that they did.

### L-140 · 2026-12-27 · change · Search results leave the vector field out (R-104)

- Every search mode, reranked ones included, ends with `$unset` of `VectorFieldName`, so `RawDocument` no longer holds it. Chosen by the user; no option to include it.
- It stays when `MetadataFieldNames` or another field option reads it or something inside it: asking for a field wins.

### L-141 · 2026-12-27 · fix · The support app's memory step asks a question that recalls (R-105)

- The README asks "What chain fits my bike?" (0.794 with the default embedding model; unrelated memories scored up to 0.737). `MinMemoryScore` stays 0.77. Chosen by the user.

### L-142 · 2026-12-27 · fix · The support app notices a second window from the History (L-139)

- A save that changes nothing now succeeds, so the app no longer learns of another window from a conflict. After a turn it looks in the History for a user message that is neither this turn's nor there before it. Its two two-window tests failed until then.

### L-143 · 2026-12-27 · fix · The package links name the repository that exists

- The project, repository and release-notes URLs, the readme and the changelog pointed at `mongodb/mongo-maf-provider`, which answers 404. The repository is `mongodb/ms-agent-framework-mongodb`; this supersedes the name in L-009. The package id and the Evergreen project keep theirs.
- `PackageLinkTests` fails on a link to another repository or to a file that is not there.

### L-144 · 2026-12-27 · change · An unserializable History message names its part (ABX-113)

- The error names the additional property, function argument, function result or content that the serializer refuses, never its value, as decided on 2026-12-24. Nothing is stripped by the package: the stored JSON is the serializer's.
- The framework's serializer itself leaves out `RawRepresentation`, a function call's or result's `Exception`, and the fields and non-public members of an app's own object. The History guide says so.
- The Session Store is unchanged: a state value that cannot be serialized fails in the framework, and `AgentSessionStateBag` does not list its keys. Memory stores text only.

### L-145 · 2026-12-27 · change · The review list says which items are finished

- Finished items without a mark were checked against the code and the worklog and marked. Left unmarked because they are open or no decision about them is recorded: R-016, R-022, R-023, R-024, R-036, R-038, R-041, R-055, R-069, R-070, R-071, R-073, R-076, R-079, R-099.

### L-146 · 2026-12-27 · change · Planted instructions: the threat model says what Memory does, and a real model was tried (ABX-99)

- The threat model has a row for planted text kept as a memory, and the README says to require approval for tools that act.
- With the support app's local model, planted text in a memory or a passage made the model call a refund tool that needed no approval, despite the sentence that tells it not to follow such text. Numbers are in `docs/development/dotnet-evidence.md`. No behaviour changed.

### L-147 · 2026-12-27 · decision · History skips approval requests nobody can answer (R-099)

- Chosen over only documenting it and reporting it to the framework, and over letting the approval's save win a conflict. The framework is to be told too; nothing is posted until the text is agreed.

### L-148 · 2026-12-27 · change · A lost session save no longer ends a conversation that asked for approval (R-099, ADR 0031)

- History records the waiting calls under its own key in the session, rather than reading the framework's state, and leaves out of a run's history a call that nothing answers and the session does not hold. No option: it reads `DisableApprovalResponseBinding` and `RequirePerServiceCallChatHistoryPersistence` from the agent.
- Found while building it: saved per service call, the stored message is the bare tool call, so that mode needed the same rule. And an answer that came too late was stored, which made the request look answered; it is no longer stored.
- Only function calls count: a hosted MCP tool's request takes its answer without the session, and a first version dropped it.
- The provider now declares a session state key, so the test that asserted it declares none says so.
- The support app lists a confirmation only when the session remembers it, and its web page asks the app instead of reading the transcript itself.
- Not tried: a hosted model service. That it refuses a tool call with no result is what such services document.

### L-149 · 2026-12-27 · change · The deep review of 2026-12-24 is rechecked (R-106 to R-117)

- Its bugs are fixed or decided. What is still open and had no number is now R-106 to R-117.
- One suspicion was tried and is wrong: a `NotEqual` or `NotIn` filter on a field that is not indexed for filtering does not let documents through. Atlas Local refuses the search (`needs to be indexed as token`), for a static mapping without the field and for a dynamic one.

### L-150 · 2026-12-27 · fix · Memory lists a document it cannot read, and names a StateFactory that returns nothing (R-109)

### L-151 · 2026-12-27 · fix · The support app's recovery leaves a just-approved refund alone (R-110)

### L-152 · 2026-12-27 · change · Two windows answering one confirmation at once, tried (R-117)

- One refund and a paired History, but the same call id twice. Not changed: that needs a decision.

### L-153 · 2026-12-27 · fix · Stale and wrong documentation (R-114)

### L-154 · 2026-12-27 · decision · The eight questions of the recheck

The user took every recommendation.

1. Reranking sees `max(50, 10 x MaxResults)` results, at most 1,000, unless `RerankCandidateCount` says otherwise (R-106).
2. The checkpoint store gets an optional `ApplicationId`; without it, ids do not change (R-107).
3. History's sequence counters expire with the messages (R-108).
4. History does not store a call it recorded as awaiting approval when it already holds that call's result (R-117).
5. Recall leaves out a memory with the same role and text as a better one (R-116).
6. Hybrid search checks only that its indexes exist, are queryable and index the filter fields (R-112).
7. Filters accept a `Guid` and refuse a `decimal` and an `In` of mixed types (R-113).
8. `DeleteByIdAsync` returns `bool`, checkpoint fields are named as History's, and a failure is logged once. The rest of R-115 is declined.

### L-155 · 2026-12-27 · change · Reranking sees more than will be returned (R-106)

### L-156 · 2026-12-27 · change · The checkpoint store takes an ApplicationId (R-107)

### L-157 · 2026-12-27 · change · The small API questions (R-115)

### L-158 · 2026-12-27 · change · Recall gives a run the same words once (R-116)

### L-159 · 2026-12-27 · change · What a filter value may be (R-113)

### L-160 · 2026-12-27 · change · Hybrid search checks only what a search needs (R-112)

### L-161 · 2026-12-27 · change · History's sequence counters expire with the messages (R-108)

### L-162 · 2026-12-27 · change · A call answered in two windows is stored once (R-117)

### L-163 · 2026-12-27 · change · Per-user checkpoints in a hosted workflow are a README recipe (R-103)

- A hosted workflow binds its checkpoint manager to a session when it creates or restores it, so a `DelegatingAIAgent` can give each the current user's `ForUser` view. No new public API.
- A test runs the wrapper the README shows: two users, a resume from a new wrapper, another user restoring the session (`KeyNotFoundException`), and runs without a session.
- Already true without it: each hosted session has its own random checkpoint session id. The view adds separation in the stored data, which deleting one user's data will need.

### L-164 · 2026-12-27 · change · `ValidateIndexesAsync` asks the server whether it accepts `$rankFusion` (R-065)

- Atlas Local 8.0.40 passes the version check and the index checks and then refuses every Hybrid search: `$rankFusion` is behind a server feature flag that is off there.
- A Hybrid validation now runs a one-document `$rankFusion` query and throws `MongoDBCapabilityException` if the server refuses it. It needs no right a search does not.
- The probe is in the public method only; a search already reports the refusal itself.
- MongoDB's documentation says 8.0 and later. Atlas on 8.0 is not checked here.

### L-165 · 2026-12-27 · change · CI's weekly matrix runs MongoDB 8.0 (R-065)

- An 8.0.40 leg. Tests that need Hybrid search skip on a server without `$rankFusion`; one size-limit test no longer asserts 9.x's wording.
- The integration suite passed locally on 8.0.40. The workflow itself has not run.

### L-166 · 2026-12-27 · decision · A run is reported through an ambient scope (ADR 0032)

- Chosen over a callback on each provider's options and over documenting where the scores already are.

### L-167 · 2026-12-27 · change · `MongoDBRunReport` lists what Memory recalled and RAG retrieved (ADR 0032)

- Each search has its query and results; the automatic Memory recall lists what reached the model. A failed search is not listed.
- Tool calls come from the response and written documents from command monitoring, so neither is in the report.
- The support app still reads `_memory_score` from the sent messages; it changes with the sample apps.

### L-168 · 2026-12-27 · change · RAG filters each search by its request (R-036, ADR 0033)

- `TenantFieldName` (with `TrustStoredIdentity`, as ADR 0029 asks), `FilterFactory`, `FilterFieldNames`, a `SearchAsync`
  overload with a session and a filter, and `MinScore` (refused for HybridRrf without reranking).
- A per-request filter over a field that is not declared is refused before anything is sent.
- Index setup maps a declared field as every filterable type, because its values' type is not known then.

### L-169 · 2026-12-27 · change · An excluding filter holds in full-text search whatever the index maps (R-118)

- A `$match` after `$search` when a filter has a `NotEqual` or `NotIn`, in FullText and in Hybrid's text input.
- Predates this work: `MandatoryFilter` had the same hole.

### L-170 · 2026-12-27 · change · A retriever adds chunks and deletes a source's chunks (ADR 0034)

- `AddChunksAsync` and `DeleteSourceAsync`, both within the tenant and `MandatoryFilter`. A chunk has a required
  `SourceId` (`SourceIdFieldName`, default `source.id`): a source's name is a title, which can change or be shared.
- Splitting stays the application's.

### L-171 · 2026-12-27 · decision · No default and no recommended number for `MinScore`

- nomic-embed-text v1.5 over 20 help articles: off-topic top scores ≤ 0.75, right articles ≥ 0.80, related but
  unanswered questions 0.73 to 0.85. With the model's prefixes every range moved up.
- The README says it can drop off-topic messages and cannot say whether an answer is there.
- Full-text and rerank scores are not measured (rerank needs real Atlas).

### L-172 · 2026-12-27 · change · What an independent review of L-168 to L-170 found (R-119)

- Every full-text filter is also a `$match` after `$search`, not only an excluding one (changes L-169).
- `AddChunksAsync` refuses a chunk that `MandatoryFilter` would not find. It was written with metadata that put it outside,
  or into another's data. The check is in the library, and a test compares it with `$match` on the server.
- Writes and deletes compare with the simple collation.
- Documented, not changed: ids are unique across tenants; a custom `IdFieldName` needs a unique index; a `FullText`
  retriever writes no vector; validation cannot tell which type a declared field's values have.

### L-173 · 2026-12-28 · decision · Showing and deleting a user's data, the block 7 API (R-075, R-076, ADR 0035)

- Memory lists text and message ids (`MongoDBMemoryMetadata` is `MongoDBMemoryEntry`, its page `MongoDBMemoryPage`),
  deletes by message id and creation time, and can skip long messages. History clears a user's sessions; a user's view of
  the Checkpoint Store deletes all its checkpoints. Agreed with the user on 2026-12-28.
- No reshape hook, against the plan: the framework's storage filters already reshape. Also agreed.

### L-174 · 2026-12-28 · change · The API of L-173

- A time bound is rounded up to a millisecond, which is what a stored time has, so it divides as given.
- Deleting by message id needs as narrow a scope as `ClearAsync`: message ids are the application's and can repeat.
- A user's sessions are cleared one at a time, in order of their id, each under `PersistenceTimeout`.
- Deleting a user's checkpoints deletes the counters too, which name the user. New index `checkpoint_user_lookup`.

### L-175 · 2026-12-28 · change · A storage filter is not given what context providers added (R-120)

A test of reshaping through the filter found that a filter which rebuilds messages made recalled text a memory.

### L-176 · 2026-12-28 · change · Exact names in a case-insensitive collection, partly (R-121)

Memory's list and deletes and the Checkpoint Store's deletes pass the simple collation. The other reads are open.

### L-177 · 2026-12-28 · change · What an independent review of L-173 to L-176 found

- A clear now deletes a batch outside the transaction only when more than a batch remains. A session of a whole number of
  batches could be emptied and then fail to delete its counter, which `ClearUserMessagesAsync` cannot find again.
- Documented: replies need the response filter; a checkpoint collection set up by an earlier build needs setup again.

### L-178 · 2026-12-28 · change · Large attachments are refused early, or kept apart (ADR 0036, ABX-122)

- `Attachments` on History (`MongoDBGridFSAttachments`, or a `MongoDBAttachmentStore` of the application's own),
  `MaxInlineAttachmentBytes`, `DeleteUnreferencedAttachmentsAsync`, and two builder methods. Design of 2026-12-24.
- Without a store, a run whose request files do not fit a document fails before the model call, after the application's
  storage filter.
- Changed from the design: files have random keys per save, not a key from message and content, so that a failed save
  cannot delete the file of another save of the same message.
- Added to the design: setup covers the GridFS indexes; a missing file becomes a text note; a list operation on the store,
  which the clean-up needs.
- Sessions and checkpoints: not done, to be decided.

### L-179 · 2026-12-28 · change · What an independent review of L-178 found

- A numeric `$type` beside a file made the session unloadable, and a repeated JSON name lost a value.
- Keys were prefixed with a hash of the collection's name: a renamed collection's files, or another deployment's, could be
  deleted. The prefix is now a random value in the collection. Unfinished uploads are removed only after a day.
- A clear left the files of a message saved while it ran, and could never finish with a slow store.
- A store's own cancellation (an HTTP timeout) passed for the caller's. Files in tool results of a request were not counted.

### L-180 · 2026-12-28 · decision · A forwarding attachment store that can fail, for tests

Approved by the user. `AttachmentFaultInjector` forwards to a real GridFS store and can fail, hang, hook or break off a
call. History's handling of a failing, stalling or slow store is now tested; no defect was found.

### L-181 · 2026-12-28 · decision · A collection with a collation is refused (R-121)

- The user's choice for a case-insensitive collection: refuse it. History, Memory, the Session Store and the Checkpoint
  Store do, at setup, at validation and at first use, with `MongoDBConfigurationException`.
- Widened to every collation: on the server, strength 3 to 5 also take two different names for one (an invisible
  character, `1` and `01` with numeric ordering, two spellings of an accent).
- The check reads the `_id_` index in the listing that the first-use check already makes, so it costs no request there. An
  identity that may not list indexes is not checked, so the exact comparisons of L-176 stay.
- The retriever's collection is the application's, and its writes and deletes already compare exactly: not refused.

### L-182 · 2026-12-28 · decision · Sessions and checkpoints keep large files apart too (ADR 0036, ABX-122)

- The user's decision: now, not after a measurement. Same two options as History, `DeleteUnreferencedAttachmentsAsync` on both
  stores, and `StoreAttachmentsInGridFS()` covers all three.
- Every save has files of its own. Sharing equal files between checkpoints was considered and dropped: a clean-up could then
  delete a file that a save is about to reuse.
- A checkpoint that lost a file is refused, where a message or session gets a note.
- `AttachmentFiles` holds what the three components share. History's own behaviour is unchanged.
- Measured: three agents in sequence and one 2 MB photo give checkpoints of 10.7 MiB (5.3 MiB with one agent), so a photo of
  about 3 MB was over the limit. Equal files within a document now share a key.

### L-183 · 2026-12-28 · change · What an independent review of L-180 to L-182 found

- With a write concern of 1, a failover could undo a session's replacement after the old session's files were deleted.
  Session writes wait for a majority when files are kept.
- A file deleted while it was being read failed the load, where a missing one made it read the session or checkpoint again.
- Deleting the replaced session's files could use up the save's deadline before its result was made.

### L-184 · 2026-12-28 · decision · MongoDB makes the embeddings when asked (ADR 0037, ABX-107, R-079)

- Approved by the user: an opt-in `AutoEmbedModel` on Memory and the retriever, and `VoyageStandIn`, a new double for the paid
  service. Upstream's version (their #58) is not used.
- Changed from the approved design: setup waits for READY, and does not take a search that answers for ready. The design rested
  on an index that stayed BUILDING for 55 s. It does become READY, 3 to 5 s or about 61 s after it was created, and while it is
  BUILDING a search finds only part of the documents.
- Changed from the approved design: no preview image and no CI job of its own. `latest` (9.0.9) and the pinned image embed too
  once they have a key and an endpoint, so these are ordinary integration tests.
- Tried: a deleted document's embedding leaves MongoDB's internal database at once, and dropping the index drops them all.

### L-185 · 2026-12-28 · change · `AutoEmbedModel`

- The vector index definition has a model or a number of dimensions. Its comparison names the model, and an index that leaves
  dimensions or similarity to the model differs from options that set them.
- A model that the server refuses is a `MongoDBCapabilityException` with the model's name.
- Memory's constructor takes a null embedding generator, and `AddMemory` asks for one only without a model.

### L-186 · 2026-12-28 · change · The support app shows what a turn did

- `samples/BehindTheScenes`: a recorder and a Razor panel that the planned sample apps share. Memories and passages come from
  `MongoDBRunReport`, tool calls from the response, documents from the driver's command events.
- Writes are listed once the server replied: nothing for a duplicate, an update that changed nothing, or an aborted
  transaction. A find-and-modify counts what it matched.
- The recording starts in the page, not in `SupportConversation`: an async iterator loses an ambient value at its first `yield`.
- The app no longer reads `_memory_score` from the messages sent to the model (follows L-167), and `ISupportStore` lost
  `AsRecalledMemory`.

### L-187 · 2026-12-28 · change · What an independent review of L-186 found

- After an unordered insert with duplicates, the panel showed a duplicate and hid the inserted document. Memory inserts that way.
- "Nothing remembered" was also shown when Memory was not searched, or its search failed. An upsert's insert was an update.
- Updates are shown with their filter, and emoji as they are. No way was found for one user's data to reach another's panel.

### L-188 · 2026-12-28 · change · The support app renders answers as Markdown

- With Markdig, a dependency of the sample only (agreed with the user). HTML stays text; images, and links that do not go to the
  help centre, are removed: a planted instruction could use them to send a customer's words elsewhere.

### L-189 · 2026-12-28 · decision · The support app is MongoDB only

- The user's decision: `ISupportStore` goes and no Postgres store will be built here, so that readers see the library's own API.
  Done in the next change to the app.

### L-190 · 2026-12-28 · change · A test of the support app that could hang

- `ATurnCanBeStopped` hung now and then: the scripted model completed a task whose waiter, the test, then ran inside the model
  and blocked the turn it waited for. The waiter now runs on its own. The app was not at fault.

### L-191 · 2026-12-28 · change · The support app uses the library's own types

- `ISupportStore` and the `CustomerSupport.MongoDB` project are gone (L-189). The agent, the refund workflow and the pages take the
  library's providers and stores; `Core/CustomerSupportServices.cs` has all of their configuration.
- `Shop` keeps orders and refunds with the driver alone. `DatabaseSetup` creates indexes, embeds again for a new model, and resets.
- No change in behaviour intended. A reset still deletes refunds before their paused workflows.

### L-192 · 2026-12-28 · change · Customers of the support app see and delete their data

- A "Your data" page lists a customer's memories, forgets one, and deletes everything the agent keeps about them. The customer
  chosen in the chat is now kept for the browser window.
- The user's decision: nothing is deleted while a refund is unfinished, because its paused workflow would go and nobody could
  decide it.
- Refund checkpoints are saved through `ForUser`. A refund that was waiting before this change can no longer be decided; reset the
  demo data.
- `ListAsync` returns memories in the order of their ids, so the app reads them all and sorts them by date.

### L-193 · 2026-12-28 · fix · Review of the support app's "Your data" page (L-191, L-192)

- A refund requested while its customer's data was being deleted lost its paused workflow, and nobody could decide it any more. The
  manager's decision now starts the workflow again when it is gone, and the deletion takes the checkpoints first.
- The rule of L-192 stays: nothing is deleted while a refund is unfinished.
- A change of customer that fails no longer leaves the other customer's conversation open under the new name.
- The page names the customer whose data it is about to delete. L-192 was wrong to say that the choice is kept for the browser window:
  a reload goes back to the first customer.
- A test covers deleting more conversations than one page of the session list.

### L-194 · 2026-12-28 · change · The support app shows refund decisions live

- `RefundFeed` follows the refunds with one change stream per process and tells the open pages whose refunds changed. The chat lists
  the customer's refunds and says when a manager decided one; the approvals page gains and loses rows by itself.
- An event carries no state: a page reads the refunds again. A missed or repeated event does no harm, and every page reads again when
  the stream is opened anew.
- A deleted refund is reported for everyone, because its event does not say whose it was.
- The notice is not stored in the conversation. The model sees the state of a refund through the order tools.

### L-195 · 2026-12-28 · fix · Review of the support app's live refunds (L-194)

- A refund that another manager decides keeps its row on the approvals page, without buttons, until the manager's own next decision.
  Before, the rows below moved up, and a click could approve the wrong refund.
- L-194 was wrong that a missed event does no harm: when the read after the last event failed, the page stayed outdated. `Refresher`
  now reads one at a time and tries again until a read succeeds. Both pages use it, also for their first read of the refunds.
- A manager's decision is announced when it is new since the page's last read, also when the page never showed the refund as waiting.
- New tests cover a feed that fails, a page that is closed, and a read that ends after the customer was changed.

### L-196 · 2026-12-29 · change · Memory stores what the user just said (R-122)

- Found by a review of the whole stack. The default was the caller's own messages, of any role. Now it is the user's messages after
  the last reply before them. Assistant messages that end the input, such as the start of a reply, do not hide the question.
- A user message with an `AuthorName` is left out, and the log says so. Agent Framework gives one agent's reply to the next in a
  workflow as a user message, and the name is all that tells it from the user's. Storing another agent's text as the user's is
  the worse mistake: it can be planted, and it comes back in later conversations.
- A tool call, or a request to approve one, does not end the user's turn when a named reply follows it, as in a workflow. Otherwise it
  does: it may be all there is of an earlier reply, and reading on would bring a deleted memory back.
- An agent without a `Name`, or a transcript with unnamed replies given to a workflow, can't be told from the user: documented.
- A transcript that is imported needs `StoreAsync`, or a filter. The search text is unchanged.

### L-197 · 2026-12-29 · fix · The session list shows sessions of any version (R-123)

- It used to throw, on purpose. But the list is how an application finds a user's sessions to delete them, and it reads only
  fields that every version has.

### L-198 · 2026-12-29 · change · A source can be replaced, and two processes can add the same chunks (R-124, R-125)

- `ReplaceSourceAsync` embeds, then deletes the source's other chunks and stores the new ones in one transaction. Chosen over
  writing first and deleting what is left, without a transaction: two replicas with different versions of a document would then
  mix them or delete each other's chunks. A replacement with no chunks is refused.
- The server writes nothing for a chunk that is replaced by itself, so two replacements that share unchanged chunks did not
  conflict and could mix. Each now marks the source's first stored chunk, in its transaction. It finds the chunk and then updates it by
  `_id`: a sharded 7.0 cluster refused a `findAndModify` by source (`ShardKeyNotFound`), and took this (tried by hand).
- Known limits: a change stream shows the mark, and a strict validator has to allow it. A chunk that `AddChunksAsync` inserts before the
  first one, between the starts of two replacements, can let both keep their new chunks.
- `AddChunksAsync` sends chunks that another call inserted at the same moment again, up to three times in all. An id that is
  really taken is refused as before. Its writes are no longer in order, so more of the others are stored when one is refused.

### L-199 · 2026-12-29 · fix · The support app: changed workflows and nested answers (R-126, R-127)

- When a refund's checkpoint no longer fits the workflow, or is gone, the manager's decision is applied without the workflow. L-193
  started the workflow again. That could pay a refund the manager had just rejected, if the automatic limit had been raised.
- An answer that Markdig refuses is shown as plain text.

### L-200 · 2026-12-29 · fix · Two more ways that old content came back (R-128, R-129)

- Memory, in a workflow that is sent a whole transcript: a named reply after the user's words is of this turn, and one before them is of
  an earlier turn, so there the search now ends. A tool call before the user's words ends it too. The answer to an approval request
  does not count as the user's words here, because it comes in the middle of a turn.
- `ReplaceSourceAsync` reads with `snapshot` instead of `local`. Tried by hand on sharded clusters with 9.0.8 and 7.0.45, with the
  read on one shard held up: with `local` both of two replacements won every time, with `snapshot` one does.
- The price: an agent that first gets control in a later turn, by a handoff or in a group chat, no longer stores the turns before it.
  They look the same as a transcript, and losing a memory is better than bringing a deleted one back. Documented: give Memory to
  every agent that the user talks to.
- Left: the user's first words are also missed after an autonomous handoff's prompt, after text sent along with an approval, and after an
  approval when the agent before gave no named reply. Reading on past an approval's answer would store the question of an ordinary
  resumed run again.
- Left: user messages that a workflow adds itself (control returned, autonomous handoff, Magentic manager) are stored as the user's.
- Left: `snapshot` may miss a chunk that another process added a moment before through another `mongos`. Not tried.

### L-201 · 2026-12-29 · decision · Memory goes around a workflow, not on its agents (R-130)

- Agent Framework gives the agents of a workflow messages of its own with the user's role: when a handoff returns control, in autonomous
  handoffs, and the instruction of a Magentic manager, which a model writes. They have no author name and no other mark, so Memory
  on such an agent stores them as the user's words. A Magentic participant gets nothing else from "the user".
- Around the workflow, with `UseAIContextProviders`, Memory stores the user's words only, in each of these and in a sequential one, and
  every turn of a handoff (the price of L-200 is not paid there). The agents that see the user's message see what is recalled.
- Not chosen: to recognise the two fixed texts. An application can change one, the framework the other, and the Magentic one, which
  matters most, has no fixed text.
- A test shows that the messages have no mark. If it fails, the framework may have added one, and this can be decided again.

### L-202 · 2026-12-29 · change · A help centre with sections (R-131, R-132)

- The support app had six short articles, embedded once and never again. It now has 35 in Markdown files, written for it, with
  overlaps on purpose (warranty and crash damage, 11- and 12-speed chains) and part numbers that are mostly in one place only.
- Each section is a passage, stored with `ReplaceSourceAsync`. A version on every passage, a hash of the article's passages and the
  model, tells at each start which articles to store again. It is on the passages, not in a document of its own, so it cannot disagree.
  An article counts as stored when all its passages are there and have that version. What is gone is deleted last.
- A passage's text starts with the titles of its article and section. Chosen over a new "text to embed" on `MongoDBChunk`: MongoDB
  embeds one stored field when it makes the embeddings, and the text search and the model need the title too.
- The text index has the English analyzer, and no longer searches the source's name, which would count the title twice. With the
  standard one and the name, "How do I fit FHB-X?" found another section first. A changed index needs a new name. The old one, `help_text`, stays in a
  database that has it, where the app's earlier version may still use it.
- Open, for a run with a real embedding model: a hybrid search ranks a passage that both searches find anywhere near the top over one
  that only the text search finds, though first. With the stand-in embedder this hides a part number at times. Weights are not
  set, because a stand-in says nothing about what a model finds.

### L-203 · 2026-12-29 · change · CI builds and tests the support app

- The app has its own solution, so no workflow built it and a library change could break it unseen. It is now a job of
  `dotnet-build.yml`, beside the others, with the same triggers. Not on Evergreen, which builds the package.
- Tried before the first run on GitHub: the job's commands in a Linux container with 4 processors, on a clean checkout.

### L-204 · 2026-12-29 · fix · Four ways to lose data, mix tenants or stop a conversation (R-133 to R-136)

- The filter that is applied to what a full-text search found (R-118) used the collection's own collation. With one that ignores case,
  and an index that does too, tenant `Acme` got the chunks of `acme`. A text search with a filter now asks for the simple
  collation. A collection with a collation is not refused, as the stores do (R-121): the application owns the collection of its
  chunks. The price, only on such a collection: MongoDB 8.0 then looks each result up by a scan, as it cannot use the index on `_id`
  (20,000 chunks: 0.03 s without, 0.18 s with; a vector search for 100 took 2.7 s, so those do not ask). 9.0 does not. A filter
  no longer finds a value in other capitals there, as a vector search never did.
- The driver runs a transaction again when the answer to a commit allows it, though the commit may have been made. Chat History then
  found its own messages stored, took them for another save's and deleted the files. Now it leaves the files, and
  `DeleteUnreferencedAttachmentsAsync` removes any that nothing names. The Checkpoint Store also reported a failure; it now looks
  whether the checkpoint is there. A clear that ran again left the files of messages saved meanwhile; it now deletes them, but
  still counts only what the last run deleted.
- A data content whose file is gone becomes a note, and so does any other file in it. Before, the other file made the message
  unreadable, and with it the conversation.
- Half of a character in a message, its id, its author, a chunk's text or a search is replaced with U+FFFD, as the framework's own
  serializer does. MongoDB cannot store it, and the driver's exception went through Memory to the run. The ids of stored documents
  do not change by this. Names of users, tenants and sessions are not repaired: two that differ could become one.

### L-205 · 2026-12-29 · fix · Files in their own database, deadlines everywhere, and checkpoints that outlast sessions (R-137 to R-139)

- `StoreAttachmentsInGridFS()` applied to every component in the service collection. It is now for those added to the same builder,
  before or after. A component that two builders add is the first one's, so its files go to that one's database whichever builder
  turned them on.
- Memory's deletes and its list have `PersistenceTimeout`, one minute. `RetrievalTimeout` is five seconds because an agent's turn
  waits for a search, and nobody's turn waits for a list. One over all users has no index for its order and can take longer.
- `MongoDBRetrieverOptions.PersistenceTimeout` is new, one minute. It is for each batch that is embedded (100) or stored (1,000), not
  for the whole call as in Memory: an application loads documents of any size, and a minute for all would fail loads that work. The
  Checkpoint Store's deletes with files count the same way. A replacement is stored as one step, since it is one transaction.
- `DeleteUnreferencedAttachmentsAsync` still has none, as its documentation says, nor has index setup but for its wait for search
  indexes. The README now says so.
- A hosted workflow resumes from its session's latest checkpoint and needs no other (tested). `Retention` therefore has to be
  longer than the session's. Documented, and the `KeyNotFoundException` says that a checkpoint may have expired.
- Not chosen: to keep the latest checkpoint of a session for good. Retention is also how an application promises to delete data.

### L-206 · 2026-12-31 · fix · The rest of the state review (R-140 to R-144)

- A run with a file that JSON cannot hold (over about 125,000,000 bytes) is refused before the model is called, with or without
  `Attachments`. The limit is that of `System.Text.Json` for one string; a file just under it was stored and read back.
- The text search provider logs to the retriever's logger factory unless it is given another. A search that fails leaves the
  agent to answer without passages, so silence there hides a missing index.
- Setup waits for a search index that is being deleted and then creates it; without waiting it fails with `NotReady`. Not chosen:
  to go on as if it were created, because then nothing would be there afterwards. Validation calls it missing.
- A hybrid search uses a `FAILED` index that is queryable, as it does one that is rebuilding. `ValidateIndexesAsync` and setup still
  report it. For both, the filter fields are looked for in the version that answers, which `statusDetail.mainIndex` has;
  `latestDefinition` is the one that failed or is being built.
- A review found that, and that the text search provider then also logs each search at `Information`. That is documented: the
  provider is the framework's, and an application sets the level by its category.
- A run report does not survive a `yield`. Documented; whether it gets API for that is open.
- Left: Memory after an agent that ends without a reply (R-144), and that every save of a session stores its files again
  (ADR 0036). A conditional save could keep the files of the session it replaces, but only sessions that hold files gain by it, and
  they are few once Chat History keeps the conversation.
- The README shows how an agent gets Chat History, the support app's says where to run its commands, and
  `SessionPersistenceQuickstart` can be run again.

### L-207 · 2026-12-31 · decision · Public API settled before a release

- `MongoDBMemoryScope` is made with named properties, as the spec shows it. With a constructor of five optional strings
  `new("my-app", "user-1")` stored memories under an agent `user-1`. A contradiction (`UserId` with `AnyUser`) still fails where it
  is written. A scope that names no application, agent or user fails at its first use, before anything is embedded or sent.
- `MongoDBRunReport.Follow` reads a stream with the report open, for iterators, where .NET drops it at each `yield`.
- `DeleteUnreferencedAttachmentsAsync` returns `long`, as the other deletes of many documents do. `StoreAsync` stays `int`: its messages are in memory.
- The constructor of `MongoDBSearchResult` is internal. A public one with optional parameters cannot get another without breaking
  compiled code. The price: an application cannot make one for its own tests.
- Not changed: `ClearAsync` with only a user stays refused. The same user name in two applications can be two people.

### L-208 · 2026-12-31 · change · Tidying (R-016, R-022 to R-024, R-069 to R-071, R-073)

- One copy each of the deadline helper (was five), the diagnosis of an empty search (was two) and the pipelines with and without
  reranking (were six methods, now three). `TrackAsync` lost a parameter it ignored, and internal methods their null checks.
- The wait for an index attempt uses `WaitAsync` instead of a race with an endless delay, and disposes its token sources.
- `ValidateSearchIndexAsync` is gone: only tests called it, and half of them tested its cache. The others now call `ValidateIndexesAsync`.
- The retriever's pipeline is built by a method that calls nothing, so unit tests see where the filters go in every mode. Before,
  a tenant filter lost from the text half of a hybrid search was noticed only by tests that need Docker.
- What a run does when MongoDB fails stays different for each part (R-016), and the README says how and why.
- Not done: Chat History and sessions parse a large payload several times for each save. It costs time only for large messages, and
  nobody has measured that it matters.

### L-209 · 2026-12-31 · change · Samples that run on an empty database, with a real agent, in CI

- The 12 samples that the spec names use `ChatClientAgent` and a model behind any OpenAI-compatible API. Stand-in agents and
  three-dimensional embeddings are gone. Each adds its own data, makes its own indexes and can be run again.
- One set of environment variables with defaults, in `samples/SampleSettings.cs`, and one `.env.example`. Before, seven samples
  asked for collections and indexes that nobody had made.
- `SampleProgramTests` runs each program unchanged in a process of its own, twice, on real MongoDB. Only the models are scripted, over
  HTTP (`ModelStandIn`). It does not show that a real model answers well, which was tried by hand.
- Samples add text before they make the index, and setup waits until the index has it. Only the three that write after that poll.
- Data stays after a run, to look at. The README says how to remove it. The two samples about deletion delete theirs.
- `IndexManagementQuickstart` and `RAGReranking` are gone, as planned: the README has index setup and reranking. A runnable sample of
  reranking waits for the workshop manual app and a real Atlas cluster.
- `GeneratedIndexProvisioner` and `SampleCleanupOrchestration` are gone from `IngestionSamples`: no sample used them any more.
- Two reviews. Text search with the standard analyzer found nothing for "return a helmet" or "brake repair", and the scripted
  searches hid it, because they used the words of the texts: the samples now set `lucene.english`. A plan that does not fit no longer
  ends `StructuredMetadataRetrieval`. `run-sample.ps1` lost its settings after the first run in a session.
- `MongoChunkStore` has an `EnsureIndexesAsync`: without it each ingested document read the whole collection.
- All 12 were run several times with real models (gpt-oss-20b and nomic-embed-text-v1.5 in llama.cpp). It changed two of them:
  `OnDemandRetrievalTool` often searched for the greeting too, so its instructions say when to search. `ParentDocumentRAGQuickstart`
  often answered without the exception that it is about, so the question names a race bike.

### L-210 · 2026-12-31 · fix · The support app with a real model (L-202)

- Run with gpt-oss-20b and nomic-embed-text-v1.5 in llama.cpp: conversations, a refund across a restart, memory, and the web app in a
  browser with two processes. Two things changed.
- The help search fuses the best 5 of each search, not 100. There are 116 passages, so with 100 a passage that shared only a common
  word with the question counted in both searches. Of 32 questions in other words than the article's, half of them written after the first
  measurement, the right section was among the five results for 21 before and 29 now, as with vectors alone. All 28 questions with a part
  number and all 12 ordinary ones find theirs, before and after.
- `TextWeight` stays 1. L-202 expected that a higher one might be needed for part numbers: it made questions in other words worse.
  The library's default limit stays: this is about a collection hardly larger than the limit.
- When a customer cancels a refund, the model is told so. It read only "rejected", and told the customer that the shop could not do it.
- A citation gets a space before its link. gpt-oss writes 【…】 right behind a word, and the link then ran into the text.
