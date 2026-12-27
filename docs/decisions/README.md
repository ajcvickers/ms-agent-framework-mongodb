# Architectural Decision Records (ADRs)

An Architectural Decision (AD) is a justified software design choice that addresses a functional or non-functional requirement that is architecturally significant. An Architectural Decision Record (ADR) captures a single AD and its rationale.

For more information [see](https://adr.github.io/)

## Decision Index

All decisions remain proposed until their listed deciders approve them in a pull request. For the Python package, the
canonical [implementation specifications](../spec/README.md) define the work that may begin now; proposed ADRs record
rationale but do not override those specifications. For the .NET package, the specs are reference only
([README-dotnet.md](../spec/README-dotnet.md)); .NET behaviour is defined by the code and its tests, the ADRs below
that still hold, and [worklog.md](../worklog.md). An ADR marked "revised for .NET" still stands for Python unless it
says otherwise.

| ADR | Decision | Status |
| --- | --- | --- |
| [0001](0001-use-one-external-cross-language-repository.md) | Use one external cross-language repository | Proposed |
| [0002](0002-separate-memory-history-rag-and-persistence.md) | Separate Memory, Chat History, RAG, and persistence | Proposed |
| [0003](0003-integrate-through-public-agent-framework-contracts.md) | Integrate through public Agent Framework contracts | Proposed |
| [0004](0004-publish-independent-language-packages.md) | Publish independent language packages | Proposed |
| [0005](0005-fix-resource-ownership-at-construction.md) | Fix resource ownership at construction | Proposed (superseded for .NET by 0024; stands for Python) |
| [0006](0006-make-index-provisioning-explicit.md) | Make index provisioning explicit | Proposed |
| [0007](0007-use-typed-filters-and-native-search-pipelines.md) | Use typed filters and native search pipelines | Proposed |
| [0008](0008-store-versioned-exact-history-with-atomic-ordering.md) | Store versioned exact history with atomic ordering | Proposed (revised for .NET by R-032, L-037, ADR 0020 and ADR 0023; stands for Python) |
| [0009](0009-enforce-behavioral-not-physical-parity.md) | Enforce behavioral rather than physical parity | Proposed |
| [0010](0010-fail-open-only-at-agent-adapter-boundaries.md) | Fail open only at agent adapter boundaries | Proposed (revised for .NET RAG by ADR 0021) |
| [0011](0011-release-features-through-staged-quality-gates.md) | Release features through staged quality gates | Proposed (superseded for .NET by the Evergreen pipeline, L-019; stands for Python) |
| [0012](0012-include-session-and-checkpoint-stores.md) | Include Session Store and Workflow Checkpoint Store | Proposed (revised for .NET by 0022 and D4, L-022; stands for Python) |
| [0013](0013-establish-project-and-publishing-governance.md) | Establish project and publishing governance | Proposed (superseded for .NET by the Evergreen pipeline, L-019; still proposed for Python) |
| [0014](0014-publish-only-tested-compatibility-ranges.md) | Publish only tested compatibility ranges | Proposed (revised for .NET by D3, L-021; stands for Python) |
| [0015](0015-default-memory-persistence-to-fail-open.md) | Default Memory persistence to fail open | Proposed |
| [0016](0016-keep-index-facades-in-runtime-packages.md) | Keep explicit index facades in runtime packages | Proposed (superseded for .NET by 0025; stands for Python) |
| [0017](0017-use-standard-telemetry-without-unapproved-markers.md) | Use standard telemetry without unapproved markers | Proposed |
| [0018](0018-version-gate-persistence-contracts.md) | Version-gate persistence contracts | Proposed (revised for .NET by 0022, 0023 and D4, L-022; stands for Python) |
| [0019](0019-take-identity-from-the-session.md) | Take identity from the session | Proposed (.NET only) |
| [0020](0020-store-payloads-as-readable-documents.md) | Store payloads as readable documents | Proposed (.NET only) |
| [0021](0021-give-agents-rag-through-text-search-provider.md) | Give agents RAG through the framework's TextSearchProvider | Proposed (.NET only) |
| [0022](0022-be-the-frameworks-session-store.md) | Be the framework's session store | Proposed (.NET only) |
| [0023](0023-give-stored-ids-and-versions-one-rule.md) | Give stored ids and versions one rule | Proposed (.NET only) |
| [0024](0024-create-everything-from-a-database-and-own-nothing.md) | Create everything from a database, and own nothing | Proposed (.NET only) |
| [0025](0025-set-up-indexes-through-the-components.md) | Set up indexes through the components that use them | Proposed (.NET only) |
| [0026](0026-register-components-in-a-service-collection.md) | Register the components in a service collection | Proposed (.NET only) |
| [0027](0027-six-public-exceptions.md) | Six public exception types | Proposed (.NET only) |
| [0028](0028-the-checkpoint-store-is-the-frameworks-contract.md) | The checkpoint store is the framework's contract | Proposed (.NET only) |
| [0029](0029-act-only-on-an-identity-the-application-set.md) | Act only on an identity the application set | Proposed (.NET only) |
| [0030](0030-give-a-checkpoint-store-a-view-per-user.md) | Give a checkpoint store a view per user | Proposed (.NET only) |
| [0031](0031-leave-out-tool-calls-that-can-no-longer-be-answered.md) | Leave out tool calls that can no longer be answered | Proposed (.NET only) |
| [0032](0032-report-what-a-run-recalled-through-an-ambient-scope.md) | Report what a run recalled through an ambient scope | Proposed (.NET only) |

External release prerequisites are tracked in the [resolved implementation decisions](../spec/project/scope.md#resolved-implementation-decisions) and Foundation gate.

## How are we using ADRs to track technical decisions?

1. Copy `docs/decisions/adr-template.md` to `docs/decisions/NNNN-title-with-dashes.md`, where NNNN indicates the next number in sequence.
    1. Check existing pull requests to make sure you use the correct sequence number.
    2. Use `docs/decisions/adr-short-template.md` only for a narrow decision with no material alternatives to compare.
2. Edit NNNN-title-with-dashes.md.
    1. Status must initially be `proposed`.
    2. The list of `deciders` must include the GitHub IDs of the people who will sign off on the decision.
    3. The relevant EM and architect must be listed as deciders or informed of all decisions.
    4. You should list the names or github ids of all partners who were consulted as part of the decision.
    5. Keep the list of `deciders` short. You can also list people who were `consulted` or `informed` about the decision.
3. For each option, list the good, neutral, and bad aspects of each considered alternative.
    1. Detailed investigations can be included in the `More Information` section inline or as links to external documents.
4. Share your PR with the deciders and other interested parties.
   1. Deciders must be listed as required reviewers.
   2. The status must be updated to `accepted` once a decision is agreed and the date must also be updated.
   3. Approval of the decision is captured using PR approval.
5. Decisions can be superseded by a new ADR. Record any negative outcomes in the original ADR.
