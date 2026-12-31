# .NET samples inventory

This document maps [`docs/spec/samples.md`](../../spec/samples.md)'s required
and recommended sample scenarios to what exists today under `dotnet/samples/`
and `dotnet/tests/IngestionSamples.Tests/`. It exists so packaging and CI work in
[.NET packaging and release engineering](dotnet-packaging-release.md) has an
explicit, reviewable record of sample coverage rather than an implicit claim.

## Required scenarios (samples.md, "complete runnable quickstarts")

| Scenario | Status | Sample project |
| --- | --- | --- |
| .NET Memory | Present | `samples/MemoryQuickstart/` |
| .NET Chat History | Present | `samples/HistoryQuickstart/` |
| .NET RAG | Present | `samples/RAGQuickstart/` |
| .NET Session Store | Present | `samples/SessionPersistenceQuickstart/` |
| .NET Workflow Checkpoint Store | Present | `samples/WorkflowCheckpointResumeQuickstart/` |

All five required .NET quickstarts exist, build in Release
(`dotnet build --configuration Release`; the samples are in
`MongoDB.AgentFramework.slnx`, so every solution build in `dotnet-build.yml` and
Evergreen builds them), and are individually
documented (prerequisites, settings, indexes, expected output, cleanup) in
[the samples README](../../../dotnet/samples/README.md).

## Equivalent-scenario samples ("where the framework capabilities exist")

| Scenario | Status | Sample project / notes |
| --- | --- | --- |
| `ParentDocumentRAG` | Present | `samples/ParentDocumentRAGQuickstart/` + `samples/IngestionSamples/ParentDocumentIngestionPipeline.cs`, `ParentDocumentRetriever.cs` |
| `IncrementalIngestion` | Present | `samples/IncrementalIngestionQuickstart/` + `samples/IngestionSamples/IncrementalIngestionPipeline.cs`, `IngestionDiffing.cs`, `SourceManifestReconciler.cs` |
| `OnDemandRetrievalTool` | Present | `samples/OnDemandRetrievalTool/` |
| `WorkflowRetrieval` | Present | `samples/WorkflowRetrieval/` |
| `MemoryAndRAG` | Present | `samples/MemoryAndRAG/` |
| `StructuredMetadataRetrieval` | Present | `samples/StructuredMetadataRetrieval/` |
| `MongoDBDocumentLoader` | Present | `samples/MongoDBDocumentLoader/` |

`samples/CustomerSupport/` is a reference app with a solution and tests of its own. The job "Support app" of
`dotnet-build.yml` builds and tests it; Evergreen does not.

Index setup is in [Index Management](../../../dotnet/README.md#index-management). There is no sample of reranking, which needs a
real Atlas cluster.

`IngestionSamples.Tests` runs the 12 samples of the tables above as a user does, in a process of its own: on a database that does not exist, and
again on what the first run left. MongoDB is real, and the models are answers from a script (`ModelStandIn`). How good a real
model's answers are is not tested.
