# Changelog

All notable changes to the `MongoDB.AgentFramework` NuGet package are
documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this package
uses [Semantic Versioning](https://semver.org/) independently from the
Python `agent-framework-mongodb` distribution (see
[compatibility and migration](../docs/spec/compatibility-migration.md)).

No version listed below has been published to NuGet.org, and no `dotnet-v*`
git tag has been created. Releases are published by Evergreen when a
`dotnet-v<version>` tag is pushed; see [evergreen/README.md](evergreen/README.md).

## [Unreleased]

### Added

- Documented the expected `InvalidOperationException` ("Only ConversationId or ChatHistoryProvider may be used")
  raised by MAF's `ChatClientAgent` when a service-managed-history chat client (the OpenAI/Azure OpenAI Responses
  client with stored output, OpenAI Conversations, Foundry agents) is combined with `MongoDBChatHistoryProvider`,
  with the three resolutions (disable stored output, drop the provider, or set
  `ChatClientAgentOptions.ThrowOnChatHistoryProviderConflict = false`). See the
  [.NET Chat History developer guide](../docs/development/history/dotnet-history.md).

- Native reranking for `MongoDBRAGProvider`: `MongoDBRAGProviderOptions.EnableReranking`,
  `RerankModel` (default `rerank-2.5`), and `RerankCandidateCount` append MongoDB's native `$rerank` stage
  (Atlas Native Reranking, GA on MongoDB Atlas with MongoDB 9.0+; requires Native Reranking enabled in Project
  Settings) after VectorAnn, FullText, and HybridRrf retrieval. `MongoDBRAGResult.RerankScore` surfaces the
  rerank score, and `ScoreDetails` carries `{ retrievalScore, rerankScore, rerankModel }`.
  `ValidateRerankCapabilityAsync` fails fast with a clear capability error on unsupported deployments (server
  older than 9.0, self-managed/Atlas Local, or the feature disabled), as does a recognized server rejection of
  `$rerank` at retrieval time. VectorEnn is excluded (exact search cannot over-fetch a rerank candidate pool).
  See the `RAGReranking` sample for a side-by-side quality comparison.

- `net11.0` and `net472` (.NET Framework 4.7.2 and later) targets.

### Changed

- Target frameworks are now `net11.0`, `net10.0`, `net8.0` and `net472`; the
  `net9.0` target is dropped (.NET 9 is out of support). Apps on .NET 9 use
  the `net8.0` build.
- The assembly is now strong-named with the MongoDB C# driver's checked-in key
  (`MongoDB.Driver.snk`), giving it public key token `94992a530f44e321` — the
  same identity as `MongoDB.Driver`. The key must never change once published:
  that changes the assembly identity and breaks compiled consumers.
- Dependencies are now minimums with no upper bound: Microsoft Agent Framework
  (`Microsoft.Agents.AI.Abstractions`, `Microsoft.Agents.AI.Workflows`) 1.28.0,
  `Microsoft.Extensions.AI.Abstractions` 10.11.0,
  `Microsoft.Extensions.Logging.Abstractions` 10.0.13 and `MongoDB.Driver`
  3.14.1. Previously Agent Framework was capped below 1.17.0.

### Removed

- The runtime Agent Framework assembly-version check in
  `MongoDBAgentSessionStore` and `MongoDBCheckpointStore` constructors; they no
  longer throw `MongoDBConfigurationException` for Agent Framework 1.17 or later.

## [0.1.0-preview.1]

Pre-1.0 preview. This is **not** a first stable release and does not
establish a public API compatibility baseline in the SemVer sense -- see
[PublicAPI baseline (pre-1.0)](../docs/development/release/dotnet-packaging-release.md#publicapi-baseline-pre-10).

### Added

- `MongoDBMemoryProvider` (`AIContextProvider`) and `MongoDBMemoryIndexManager`
  for scoped semantic conversation recall over MongoDB Vector Search.
- `MongoDBChatHistoryProvider` (`ChatHistoryProvider`) for lossless, ordered
  exact chat-history replay.
- `MongoDBRAGProvider` (VectorAnn/ENN, FullText, HybridRrf), typed
  `MongoDBRAGFilter`, `MongoDBRAGContextProvider`, and
  `MongoDBRAGIndexManager` for read-only authoritative knowledge retrieval.
- `MongoDBAgentSessionStore` -- a compatibility-blocked facade over
  `AIAgent.SerializeSessionAsync`/`DeserializeSessionAsync` pending a public
  upstream session-hosting persistence contract. See
  [Session Store](../dotnet/README.md#session-store).
- `MongoDBCheckpointStore` -- a real `JsonCheckpointStore` implementation for
  resumable Agent Framework workflow checkpoint state and lineage.
- Finalized NuGet package metadata: authors, license (MIT), project/
  repository URLs, tags, release notes, README embedding, symbol packages
  (`.snupkg`), and SourceLink (`Microsoft.SourceLink.GitHub`).
- Deterministic package builds.
- A pre-1.0 Roslyn PublicAPI analyzer baseline
  (`PublicAPI.Shipped.txt`/`PublicAPI.Unshipped.txt`).
- Evergreen packaging and release (`dotnet/evergreen/`), modelled on
  `mongo-mevd-provider`: Windows and Ubuntu test variants, an
  Authenticode-signed (Garasign) package on every commit, and on a
  `dotnet-v*` tag smoke tests against the packed package, NuGet push and
  SSDLC reports. A minimal GitHub Actions pull-request build
  (`dotnet-build.yml`), plus `dotnet-integration.yml` (weekly real-Atlas
  integration tests), `dotnet-security.yml` and
  `dotnet-agent-framework-compatibility.yml`.

### Known limitations

- Session Store cannot yet implement a real framework interface (no public
  upstream contract exists); the package cannot claim a 1.0 release while
  this remains true.
- Five sample scenarios from `docs/spec/samples.md`
  (`OnDemandRetrievalTool`, `WorkflowRetrieval`, `MemoryAndRAG`,
  `StructuredMetadataRetrieval`, standalone `MongoDBDocumentLoader`) are not
  yet implemented; see the
  [.NET samples inventory](../docs/development/release/dotnet-samples-inventory.md).

[Unreleased]: https://github.com/mongo/ms-agent-framework-mongodb/compare/dotnet-v0.1.0-preview.1...HEAD
[0.1.0-preview.1]: https://github.com/mongo/ms-agent-framework-mongodb/releases/tag/dotnet-v0.1.0-preview.1
