# Code review feedback

Running record of review feedback on the .NET code in this repository. Items are added as each area is reviewed.

- **Baseline:** `main` at `7ca92cd` (review started 2026-11-30).
- **Companion doc:** [overview-agent-framework-and-integration.md](overview-agent-framework-and-integration.md).

## Conventions

Each item has an ID (`R-001`, `R-002`, ...), never reused or renumbered, so items can be cited elsewhere.

**Severity:** `blocker` (incorrect behaviour, data loss, security) · `major` (design or API problem worth changing
before release) · `minor` (local quality issue) · `nit` (style, naming, wording) · `question` (needs an answer, not
necessarily a change)

Item template:

```markdown
### R-NNN: Short title

**Severity:** minor

Optional: a line or two, only if the title isn't enough.
```

## Summary

| ID | Title | Severity |
| --- | --- | --- |
| [R-001](#r-001-support-net-11) | Support .NET 11 | major |
| [R-002](#r-002-remove-nuget-package-boundaries---not-idiomatic-to-net) | Remove NuGet package boundaries - not idiomatic to .NET | major |
| [R-003](#r-003-target-net-framework-and-net-standard-20) | Target .NET Framework and .NET Standard 2.0 | major |
| [R-004](#r-004-strong-name-the-assembly) | Strong-name the assembly | major |
| [R-005](#r-005-test-on-every-shipped-tfm) | Test on every shipped TFM | minor |
| [R-006](#r-006-use-directorybuildprops-and-central-package-management) | Use Directory.Build.props and central package management | minor |
| [R-007](#r-007-add-globaljson) | Add global.json | minor |
| [R-008](#r-008-use-the-net-readme-as-the-package-readme) | Use the .NET README as the package readme | minor |
| [R-009](#r-009-fix-package-metadata) | Fix package metadata | minor |
| [R-010](#r-010-release-tooling-is-far-beyond-normal) | Release tooling is far beyond normal | question |
| [R-011](#r-011-should-the-package-be-split) | Should the package be split? | question |
| [R-012](#r-012-remove-the-redundant-maf-reference-from-tests) | Remove the redundant MAF reference from tests | nit |
| [R-013](#r-013-remove-sdk-defaults-and-long-csproj-comments) | Remove SDK defaults and long csproj comments | nit |
| [R-014](#r-014-move-to-xunit-v3) | Move to xUnit v3 | nit |
| [R-015](#r-015-chat-history-ignores-agentsession) | Chat History ignores AgentSession | major |
| [R-016](#r-016-failure-handling-differs-across-providers) | Failure handling differs across providers | question |
| [R-017](#r-017-memory-provider-has-an-index-creation-method) | Memory provider has an index-creation method | minor |
| [R-018](#r-018-session-getasync-returns-expired-sessions) | Session GetAsync returns expired sessions | minor |
| [R-019](#r-019-checkpoint-store-requires-transactions) | Checkpoint store requires transactions | question |
| [R-020](#r-020-enforce-configureawaitfalse-with-ca2007) | Enforce ConfigureAwait(false) with CA2007 | minor |
| [R-021](#r-021-implement-idisposable-not-only-iasyncdisposable) | Implement IDisposable, not only IAsyncDisposable | minor |
| [R-022](#r-022-simplify-the-index-polling-loop) | Simplify the index polling loop | minor |
| [R-023](#r-023-share-the-withdeadlineasync-helper) | Share the WithDeadlineAsync helper | nit |
| [R-024](#r-024-trackasync-ignores-its-cancellationtoken) | TrackAsync ignores its CancellationToken | nit |
| [R-025](#r-025-one-mongoclient-per-provider-instance) | One MongoClient per provider instance | major |
| [R-026](#r-026-rag-injects-results-as-tool-role-messages) | RAG injects results as Tool-role messages | blocker |
| [R-027](#r-027-chat-history-stores-injected-context) | Chat History stores injected context | major |
| [R-028](#r-028-chat-history-idempotency-only-works-in-one-process) | Chat History idempotency only works in one process | major |
| [R-029](#r-029-chat-history-stores-messages-lossily) | Chat History stores messages lossily | major |
| [R-030](#r-030-memory-recall-replays-original-roles) | Memory recall replays original roles | major |
| [R-031](#r-031-memory-ids-are-random) | Memory ids are random | minor |
| [R-032](#r-032-chat-history-save-has-too-many-round-trips) | Chat History save has too many round trips | major |
| [R-033](#r-033-checkpoint-listing-downloads-full-payloads) | Checkpoint listing downloads full payloads | major |
| [R-034](#r-034-memory-and-rag-queries-join-all-messages) | Memory and RAG queries join all messages | major |
| [R-035](#r-035-use-textsearchprovider-for-rag) | Use TextSearchProvider for RAG | major |
| [R-036](#r-036-rag-filters-cannot-change-per-request) | RAG filters cannot change per request | major |
| [R-037](#r-037-unify-scope-and-take-identity-from-the-session) | Unify scope and take identity from the session | major |
| [R-038](#r-038-memory-stores-raw-messages-not-facts) | Memory stores raw messages, not facts | question |
| [R-039](#r-039-add-di-support) | Add DI support | major |
| [R-040](#r-040-too-many-constructors) | Too many constructors | major |
| [R-041](#r-041-no-customization-seams) | No customization seams | minor |
| [R-042](#r-042-session-store-needs-an-aiagent-on-every-call) | Session store needs an AIAgent on every call | minor |
| [R-043](#r-043-runtime-version-check-targets-the-wrong-assembly) | Runtime version check targets the wrong assembly | minor |
| [R-044](#r-044-no-sample-or-test-runs-a-real-agent) | No sample or test runs a real agent | major |
| [R-045](#r-045-derive-the-session-store-from-agentsessionstore) | Derive the session store from AgentSessionStore | major |
| [R-046](#r-046-package-cannot-be-used-with-current-maf) | Package cannot be used with current MAF | blocker |
| [R-047](#r-047-chat-history-crashes-when-the-rag-provider-is-on-the-same-agent) | Chat History crashes when the RAG provider is on the same agent | blocker |
| [R-048](#r-048-concurrent-first-writers-to-a-new-chat-history-session-fail) | Concurrent first writers to a new Chat History session fail | major |
| [R-049](#r-049-oversized-chat-history-message-throws-a-raw-formatexception) | Oversized Chat History message throws a raw FormatException | minor |
| [R-050](#r-050-hand-written-test-doubles-hide-server-behavior) | Hand-written test doubles hide server behavior | major |
| [R-051](#r-051-checkpoint-store-misses-the-client-side-standalone-error) | Checkpoint store misses the client-side standalone error | minor |
| [R-052](#r-052-stored-payloads-are-not-human-readable) | Stored Chat History, session and checkpoint payloads are not human-readable | question |
| [R-053](#r-053-checkpoint-store-transactions-strand-on-cancellation-and-fail-on-some-client-read-concerns) | Checkpoint store transactions strand on cancellation and fail on some client read concerns | major |
| [R-054](#r-054-tool-approval-with-the-default-per-run-history-persistence-breaks-the-session) | Tool approval with the default per-run history persistence breaks the session | major |
| [R-055](#r-055-the-history-cancellation-tests-have-not-run-on-real-atlas) | The History cancellation tests have not run on real Atlas | minor |
| [R-056](#r-056-wall-clock-deadline-tests-are-flaky) | Wall-clock deadline tests are flaky | minor |
| [R-057](#r-057-standalone-server-capability-tests-cant-run-against-an-external-deployment) | Standalone-server capability tests can't run against an external deployment | minor |
| [R-058](#r-058-session-store-catches-let-a-raw-driver-timeoutexception-escape) | Session store catches let a raw driver TimeoutException escape | minor |
| [R-059](#r-059-session-store-follow-up-reads-let-raw-driver-exceptions-escape) | Session store follow-up reads let raw driver exceptions escape | minor |
| [R-060](#r-060-history-index-methods-let-a-raw-driver-timeoutexception-escape) | History index methods let a raw driver TimeoutException escape | minor |
| [R-061](#r-061-session-store-follow-up-reads-ignore-the-primary-read-preference) | Session store follow-up reads ignore the primary read preference | minor |
| [R-062](#r-062-search-index-create-misses-atlas-locals-duplicate-index-names-error) | Search index create misses Atlas Local's "duplicate index names" error | minor |
| [R-063](#r-063-the-memory-index-update-path-is-only-tested-against-atlas-locals-rejection) | The Memory index update path is only tested against Atlas Local's rejection | minor |
| [R-064](#r-064-search-against-a-missing-vector-index-returns-nothing-without-a-diagnostic) | Search against a missing vector index returns nothing without a diagnostic | minor |
| [R-065](#r-065-ci-runs-the-integration-tests-on-one-mongodb-version-only) | CI runs the integration tests on one MongoDB version only | minor |
| [R-066](#r-066-a-hybridrrf-rerank-rejection-is-reported-as-a-rankfusion-rejection) | A HybridRrf `$rerank` rejection is reported as a `$rankFusion` rejection | minor |
| [R-067](#r-067-a-stale-but-queryable-index-is-not-ready-for-the-hybrid-check-and-healthy-for-the-diagnosis) | A STALE but queryable index is not ready for the Hybrid check and healthy for the diagnosis | question |
| [R-068](#r-068-rag-citation-urls-have-no-scheme-allow-list) | RAG citation URLs have no scheme allow-list | minor |
| [R-069](#r-069-the-rag-security-wiring-has-no-docker-free-test) | The RAG security wiring has no Docker-free test | minor |
| [R-070](#r-070-real-server-test-robustness-follow-ups) | Real-server test robustness follow-ups | minor |
| [R-071](#r-071-a-history-batched-clear-test-timed-out-on-the-github-runner) | A History batched-clear test timed out on the GitHub runner | question |
| [R-072](#r-072-a-fake-clock-test-measured-virtual-time-after-the-call-returned-and-flaked-on-evergreen) | A fake-clock test measured virtual time after the call returned and flaked on Evergreen | minor |
| [R-073](#r-073-the-real-server-tests-create-and-drop-a-database-per-test-and-contend-on-the-shared-container) | The real-server tests create and drop a database per test and contend on the shared container | minor |
| [R-074](#r-074-ci-integration-tests-fail-when-the-atlas-local-container-starts-inside-the-first-tests-timeouts) | CI integration tests fail when the Atlas Local container starts inside the first tests' timeouts | minor |
| [R-075](#r-075-memory-has-no-hook-to-skip-or-reshape-what-it-stores) | Memory has no hook to skip or reshape what it stores | minor |
| [R-076](#r-076-memory-cannot-list-content-or-delete-by-source-message-or-time-window) | Memory cannot list content or delete by source message or time window | minor |
| [R-077](#r-077-memorys-store-catches-only-mongoexception) | Memory's store catches only MongoException | minor |
| [R-078](#r-078-the-model-sees-neither-a-rag-sources-name-nor-its-url) | The model sees neither a RAG source's name nor its URL | minor |
| [R-079](#r-079-atlas-automated-embedding-upstream-58-is-not-adopted-yet) | Atlas automated embedding (upstream #58) is not adopted yet | question |
| [R-080](#r-080-every-history-clear-scanned-the-collection-for-legacy-reservations) | Every History clear scanned the collection for legacy reservations | minor |
| [R-081](#r-081-ensuring-a-search-index-fails-when-the-collection-does-not-exist) | Ensuring a search index fails when the collection does not exist | major |
| [R-082](#r-082-the-search-index-definition-cannot-choose-an-analyzer) | The Search index definition cannot choose an analyzer | minor |
| [R-083](#r-083-index-management-reports-an-unreachable-server-as-a-raw-timeoutexception) | Index management reports an unreachable server as a raw TimeoutException | minor |
| [R-084](#r-084-the-tests-time-out-waiting-for-search-indexes-on-a-machine-with-many-cpus) | The tests time out waiting for search indexes on a machine with many CPUs | major |
| [R-085](#r-085-an-app-cannot-choose-which-messages-memory-stores) | An app cannot choose which messages Memory stores | major |
| [R-086](#r-086-recalled-memories-have-no-score-and-no-minimum-score) | Recalled memories have no score and no minimum score | minor |
| [R-087](#r-087-concurrent-direct-memory-saves-fail) | Concurrent direct Memory saves fail | major |
| [R-088](#r-088-abandoned-direct-saves-stay-in-memory) | Abandoned direct saves stay in memory | minor |
| [R-089](#r-089-an-old-session-version-matches-after-a-delete) | An old session version matches after a delete | minor |
| [R-090](#r-090-index-setup-blames-the-deployment-while-the-search-service-is-starting) | Index setup blames the deployment while the search service is starting | minor |
| [R-091](#r-091-a-shortened-conversation-can-start-with-a-tool-result) | A shortened conversation can start with a tool result | major |
| [R-092](#r-092-an-embedding-timeout-ends-the-agent-run) | An embedding timeout ends the agent run | major |
| [R-093](#r-093-one-unreadable-document-fails-every-search-that-finds-it) | One unreadable document fails every search that finds it | major |
| [R-094](#r-094-memory-failures-are-logged-without-a-cause) | Memory failures are logged without a cause | minor |
| [R-095](#r-095-expired-memories-are-recalled-until-the-ttl-index-deletes-them) | Expired memories are recalled until the TTL index deletes them | minor |
| [R-096](#r-096-ensure-replaces-an-index-that-differs) | Ensure replaces an index that differs | major |
| [R-097](#r-097-a-very-long-message-switches-rag-off-for-several-turns) | A very long message switches RAG off for several turns | minor |
| [R-098](#r-098-session-and-checkpoint-filters-leave-out-the-shard-key) | Session and checkpoint filters leave out the shard key | minor |
| [R-099](#r-099-a-confirmation-is-lost-for-good-when-its-session-is-not-saved) | A confirmation is lost for good when its session is not saved | major |
| [R-100](#r-100-the-support-app-does-not-survive-failures-two-windows-or-a-new-embedding-model) | The support app does not survive failures, two windows or a new embedding model | major |
| [R-101](#r-101-a-history-index-repeats-what-the-id-guarantees) | A History index repeats what the id guarantees | minor |
| [R-102](#r-102-a-session-conflict-reaches-a-hosted-client-after-the-answer) | A session conflict reaches a hosted client after the answer | major |
| [R-103](#r-103-a-hosted-workflows-session-outgrows-the-document-limit) | A hosted workflow's session outgrows the document limit | major |
| [R-104](#r-104-a-rag-search-downloads-the-stored-vectors) | A RAG search downloads the stored vectors | minor |
| [R-105](#r-105-the-support-apps-memory-walk-through-recalls-nothing) | The support app's memory walk-through recalls nothing | minor |
| [R-106](#r-106-reranking-by-default-only-reorders-the-same-results) | Reranking by default only reorders the same results | major |
| [R-107](#r-107-checkpoints-are-not-kept-apart-by-application) | Checkpoints are not kept apart by application | major |
| [R-108](#r-108-historys-sequence-counters-outlive-the-retention) | History's sequence counters outlive the retention | minor |
| [R-109](#r-109-listing-memories-fails-on-a-document-the-provider-did-not-write) | Listing memories fails on a document the provider did not write | minor |
| [R-110](#r-110-the-support-app-can-take-a-newly-approved-refund-for-a-stuck-one) | The support app can take a newly approved refund for a stuck one | minor |
| [R-111](#r-111-rerank-and-hybrid-failures-are-handled-loosely) | Rerank and hybrid failures are handled loosely | minor |
| [R-112](#r-112-hybrid-compares-index-definitions-before-every-search) | Hybrid compares index definitions before every search | minor |
| [R-113](#r-113-some-filter-values-are-refused-and-others-may-never-match) | Some filter values are refused, and others may never match | minor |
| [R-114](#r-114-parts-of-the-documentation-are-stale-or-wrong) | Parts of the documentation are stale or wrong | minor |
| [R-115](#r-115-small-api-questions-to-settle-before-release) | Small API questions to settle before release | question |
| [R-116](#r-116-recall-can-be-filled-by-the-same-words-from-different-conversations) | Recall can be filled by the same words from different conversations | minor |
| [R-117](#r-117-two-windows-answering-one-confirmation-at-once-is-not-tested) | Two windows answering one confirmation at once is not tested | question |
| [R-118](#r-118-full-text-search-excludes-nothing-over-a-field-its-index-does-not-map) | Full-text search excludes nothing over a field its index does not map | major |
| [R-119](#r-119-a-full-text-filter-compares-as-the-index-says) | A full-text filter compares as the index says | major |
| [R-120](#r-120-a-storage-filter-that-builds-new-messages-makes-recalled-text-a-memory) | A storage filter that builds new messages makes recalled text a memory | major |
| [R-121](#r-121-a-case-insensitive-collection-merges-users) | A case-insensitive collection merges users | minor |
| [R-122](#r-122-memory-remembers-what-the-user-did-not-just-say) | Memory remembers what the user did not just say | major |
| [R-123](#r-123-one-session-of-another-version-stops-the-list) | One session of another version stops the list | major |
| [R-124](#r-124-a-changed-source-cannot-be-replaced-safely) | A changed source cannot be replaced safely | major |
| [R-125](#r-125-two-processes-that-add-the-same-new-chunks-collide) | Two processes that add the same new chunks collide | major |
| [R-126](#r-126-a-refund-that-waits-does-not-survive-a-changed-workflow) | A refund that waits does not survive a changed workflow | major |
| [R-127](#r-127-a-deeply-nested-answer-breaks-the-chat-page) | A deeply nested answer breaks the chat page | minor |
| [R-128](#r-128-a-workflow-that-is-sent-a-transcript-brings-deleted-memories-back) | A workflow that is sent a transcript brings deleted memories back | major |
| [R-129](#r-129-two-replacements-of-a-source-can-both-win-on-a-sharded-cluster) | Two replacements of a source can both win on a sharded cluster | minor |
| [R-130](#r-130-memory-on-an-agent-in-a-workflow-stores-the-workflows-own-instructions-as-the-users-words) | Memory on an agent in a workflow stores the workflow's own instructions as the user's words | major |
| [R-131](#r-131-a-chunks-title-is-not-in-its-vector) | A chunk's title is not in its vector | minor |
| [R-132](#r-132-changed-help-articles-never-reach-an-existing-database) | Changed help articles never reach an existing database | minor |
| [R-133](#r-133-a-collection-that-ignores-case-can-show-a-tenant-anothers-chunks) | A collection that ignores case can show a tenant another's chunks | major |
| [R-134](#r-134-a-save-that-runs-again-after-its-commit-deletes-its-own-files) | A save that runs again after its commit deletes its own files | major |
| [R-135](#r-135-a-missing-file-can-make-a-conversation-unreadable) | A missing file can make a conversation unreadable | major |
| [R-136](#r-136-half-a-character-in-a-message-fails-the-run) | Half a character in a message fails the run | minor |
| [R-137](#r-137-one-registration-puts-anothers-files-in-its-own-database) | One registration puts another's files in its own database | major |
| [R-138](#r-138-some-reads-and-writes-have-no-deadline) | Some reads and writes have no deadline | minor |
| [R-139](#r-139-checkpoint-retention-can-end-a-conversation-for-good) | Checkpoint retention can end a conversation for good | major |
| [R-140](#r-140-a-very-large-file-is-refused-only-after-the-model-call) | A very large file is refused only after the model call | minor |
| [R-141](#r-141-a-failed-search-before-a-model-call-is-logged-nowhere) | A failed search before a model call is logged nowhere | major |
| [R-142](#r-142-a-run-report-started-in-an-iterator-misses-tool-searches) | A run report started in an iterator misses tool searches | minor |
| [R-143](#r-143-search-indexes-that-are-being-deleted-or-that-failed-and-still-answer) | Search indexes that are being deleted, or that failed and still answer | minor |
| [R-144](#r-144-memory-misses-the-users-words-after-an-agent-that-ends-without-a-reply) | Memory misses the user's words after an agent that ends without a reply | minor |

## Cross-cutting

### R-001: Support .NET 11

**Severity:** major

**Resolved (L-025, L-026), checked 2026-12-27:** `net11.0` is a target.

### R-002: Remove NuGet package boundaries - not idiomatic to .NET

**Severity:** major

NuGet allows only one version of each package in a restore graph and lets the version nearest the app win, so an
upper bound can't actually keep a newer version out. It only produces NU1608 warnings, or NU1107 errors the app can't
fix until the library ships a new version.

**Resolved (L-021), checked 2026-12-27:** the floors have no upper bounds.

### R-003: Target .NET Framework and .NET Standard 2.0

**Severity:** major

MAF and `MongoDB.Driver` both ship `net472` builds, and `docs/spec/packages.md:40` says to match MAF's TFMs.

**Resolved (L-004, L-025), checked 2026-12-27:** `net472` is a target. `netstandard2.0` is impossible with the driver.

### R-016: Failure handling differs across providers

**Severity:** question

Memory fails open by default, Chat History always throws, and RAG fails open only for retrieval, embedding and
timeout errors.

**Resolved 2026-12-31 (L-208), by documentation:** the difference is meant. A run can do without memories and passages, and not without its conversation. The README has a table.

### R-020: Enforce ConfigureAwait(false) with CA2007

**Severity:** minor

All 200 awaits use it today, but nothing stops the next one from leaving it out.

**Resolved (L-013), checked 2026-12-27:** CA2007 is an error in library code.

### R-021: Implement IDisposable, not only IAsyncDisposable

**Severity:** minor

Disposal is really synchronous (`OwnedResource` wraps `IMongoClient.Dispose()`), and a DI container disposed
synchronously throws for types that only implement `IAsyncDisposable`.

**Resolved 2026-12-25 (L-113):** nothing is disposable any more. Disposing a `MongoClient` closes no connections, so owning one had no effect.

### R-022: Simplify the index polling loop

**Severity:** minor

`BoundedExponentialPolling` races `Task.WhenAny` against `Task.Delay(Infinite)` instead of using `Task.WaitAsync`, and
never disposes its `CancellationTokenSource`s.

**Resolved 2026-12-31 (L-208).**

### R-023: Share the WithDeadlineAsync helper

**Severity:** nit

It is copied into five classes.

**Resolved 2026-12-31 (L-208).**

### R-024: TrackAsync ignores its CancellationToken

**Severity:** nit

**Resolved 2026-12-31 (L-208):** it has none any more.

### R-025: One MongoClient per provider instance

**Severity:** major

Each connection-string constructor creates its own client and connection pool. With R-015, that means one per
conversation.

**Resolved 2026-12-25 (L-113):** no constructor takes a connection string. The description was wrong about the pool: clients with the same settings share their connections.

### R-034: Memory and RAG queries join all messages

**Severity:** major

Relevance drops as conversations grow, and long ones can exceed the embedding model's token limit. No query-builder hook.

**Partly addressed 2026-12-23 (L-100):** Memory has `SearchInputMessageFilter`. RAG has nothing yet.

**RAG 2026-12-24 (L-105):** it searched only for the current message, not all of them. Now the question and the last three things the user said; `SearchInputMessageFilter` and `RecentMessageMemoryLimit` change that.

### R-037: Unify scope and take identity from the session

**Severity:** major

Four scope vocabularies across features, Memory has no tenant, and identity is fixed in options (Checkpoint `WorkflowId`,
R-015), so no type can be a shared singleton.

**From the customer support app (2026-12-23):** one conversation needs three scopes built by hand (`MongoDBChatHistoryProviderOptions`, `MongoDBMemoryScope`, `MongoDBAgentSessionStoreOptions`), and listing a customer's conversations needs a session store built for that customer.

**Resolved 2026-12-24 (L-102)** for History, Memory and the Session Store. Checkpoints keep `TenantId` and `WorkflowId` in their options: the framework passes them only a session id. Agents hosted in a workflow get sessions the application can't put an identity on.

### R-039: Add DI support

**Severity:** major

No `AddMongoDB...` extensions and no `IOptions` binding.

**Resolved 2026-12-26 (L-123, ADR 0026).**

### R-040: Too many constructors

**Severity:** major

Up to 8 per type (four connection sources times two logger variants), all permanent public API.

**Resolved 2026-12-25 (L-113):** one per type, from an `IMongoDatabase`.

### R-041: No customization seams

**Severity:** minor

Everything is sealed, the document mapping is fixed, and the session codec is internal.

### R-046: Package cannot be used with current MAF

**Severity:** blocker

MAF is at 1.28.0, but the package caps at `<1.17.0` (R-002), and the session and checkpoint stores throw at construction
for any newer version (R-043).

**Resolved (L-021, L-022), checked 2026-12-27:** no upper bound; a weekly run tests the latest Agent Framework.

## Memory

### R-030: Memory recall replays original roles

**Severity:** major

Recalled `assistant` and `system` messages are injected as-is, with no score threshold and no dedup against the current
context.

**Notes from the upstream assessment (2026-12-17, #59 B5 and #62 B9, not yet taken):** keep `created_at` in the recall projection and carry the source message id as a property (`_memory_source_message_id`) rather than reusing the original `MessageId`; render provenance (session, time) inside the R-030 recall design, not as a text prefix on the stored text; a recalled `system` or `assistant` message must not be labelled "not an instruction" while keeping its role. Decide with R-030's recall shape.

**From the customer support app (2026-12-23), seen in the requests sent to the model:** recalled messages arrive after the user's new message, with their original roles, and include turns of the current conversation that History has already replayed. For "Please refund SW-1002" the last message the model got was an old assistant reply, not the request. The app needs this first.

**Resolved 2026-12-23 (L-095):** one labelled user message, without the current conversation by default. Not done: a score threshold.

### R-031: Memory ids are random

**Severity:** minor

`CreateMemoryId` computes a content hash but stores a GUID, so retries create duplicate memories.

**Update 2026-12-18:** a message with a `MessageId` already gets a stable id; only an id-less message falls back to a GUID kept in the retry state. History's answer (L-088, a position reserved in persisted session state) does not transfer as is: Memory has no persisted position. Needs its own design.

**Resolved 2026-12-19 (L-089):** no code change. Memory already saves its fallback ids in the session state before the insert, so a retry from a restored bag after a failure or lost reply is idempotent; a message with a `MessageId` is idempotent in any process. A retry with no surviving state, or the direct API through another provider instance, still duplicates; identical text in separate runs is stored separately. Documented in the Memory guide ("Retry identity") and pinned by real-server tests. A content-derived id was rejected because it deduplicates genuine repeats and stops a repeat refreshing retention.

**Replaced 2026-12-25 (L-111):** the id is made from the scope, role, author and text after all. A repeat refreshes the retention, and one memory of a repeated statement is what a search needs.

### R-038: Memory stores raw messages, not facts

**Severity:** question

No extraction, consolidation or replacement of stale facts. The spec chooses this but gives no reason.

### R-092: An embedding timeout ends the agent run

**Severity:** major

`HttpClient` reports its own timeout as a `TaskCanceledException`. Memory and RAG rethrew every `OperationCanceledException`, and so does the framework, so a slow embedding model failed the run instead of being skipped. Reproduced.

**Resolved 2026-12-25 (L-108):** it is a cancellation only when the caller's token is cancelled, and otherwise a `MongoDBEmbeddingException`.

### R-093: One unreadable document fails every search that finds it

**Severity:** major

A memory with another role or without text, and a RAG chunk without text in the configured field, failed the whole search, and in Memory the agent run. Reproduced for Memory. A `Guid` id made every RAG document unreadable.

**Resolved 2026-12-25 (L-108):** the document is left out with a warning. If all are unreadable, the search still throws, because then the configuration is probably wrong. RAG ids of any type but null are accepted.

### R-094: Memory failures are logged without a cause

**Severity:** minor

The warning said only that retrieval or persistence failed.

**Resolved 2026-12-25 (L-108):** it names the exception types and the server's error code, but no message.

### R-095: Expired memories are recalled until the TTL index deletes them

**Severity:** minor

The TTL monitor runs once a minute, and an application may not have created the index at all.

**Resolved 2026-12-25 (L-108):** a search skips them. They still take up places among the results until they are deleted.

### R-109: Listing memories fails on a document the provider did not write

**Severity:** minor

Recall skips a document it cannot read (R-093). `ListAsync` throws `KeyNotFoundException` or `InvalidCastException` instead. A `StateFactory` that returns null ends the run with a `NullReferenceException`.

**Resolved 2026-12-27 (L-150):** `ListAsync` lists such a document with an empty role or the earliest time, so it can be deleted by its id, and the factory is named in an `InvalidOperationException`.

### R-116: Recall can be filled by the same words from different conversations

**Severity:** minor

A memory's id includes the session, so a question asked in three conversations is three memories, and they can fill all of `MaxResults`.

**Resolved 2026-12-27 (L-158):** the hook looks at four times `MaxResults`, at most 100, and keeps the closest of each role and text.

## Chat history

### R-015: Chat History ignores AgentSession

**Severity:** major

The session id comes from the provider's options, so you need one provider instance per conversation. MAF's model is
one provider per agent, keyed by the session.

**From the customer support app (2026-12-23):** the app builds a new history provider for each conversation, and has to put the customer into `SessionId` because History has no user in its scope. MAF's own `CosmosChatHistoryProvider` takes a `Func<AgentSession?, State>` instead, with conversation, tenant and user; our Memory provider already has that shape.

**Resolved 2026-12-24 (L-102):** the session carries the identity, with an optional user and tenant.

### R-027: Chat History stores injected context

**Severity:** major

`StoreChatHistoryAsync` saves every request message, including RAG and Memory context, so it becomes permanent transcript
and is replayed on every later turn.

**Resolved (L-032, #50):** the History lifecycle stores only `External` request messages by default (`StoreInputRequestMessageFilter` opts in to more), so injected context is neither stored nor replayed.

### R-028: Chat History idempotency only works in one process

**Severity:** major

Messages without a `MessageId` get random GUIDs held only in the `StateBag`. A crash mid-batch duplicates and reorders
the transcript.

**Resolved 2026-12-18 (L-088):** a message without an id is identified by a position reserved in the session's retry state (`~pos:<lineage>:<position>`), so a retry of a batch from the same or an older restored session state is idempotent. Limits: a process with no persisted session state, a state persisted before the session's first id-less save, and the direct API across processes, still duplicate a replayed batch. A restored older or forked state saving different content starts a new lineage and appends instead of failing. A crash mid-batch no longer applies (a save is one transaction, R-032).

**Replaced 2026-12-25 (L-111):** the positions and the retry state are gone, because the framework never hands a batch over twice. A message with an id is stored once, one without is always new.

### R-029: Chat History stores messages lossily

**Severity:** major
Messages go through `BsonDocument.Parse`, which the session store's own comment calls lossy for numbers.

**Resolved (L-035, L-036, #51):** each message is stored as the serializer's exact JSON bytes (schema version 3).

### R-032: Chat History save has too many round trips

**Severity:** major

About 2N+4 sequential round trips per save. Reservation documents left by a crash have no TTL.

**Resolved 2026-12-04 (L-037, L-038):** save is one transaction; reservations are gone. A clear removed any left by earlier builds; superseded 2026-12-17 (L-083): a clear no longer removes them (it scanned the whole collection), and every read and index ignores them.

### R-047: Chat History crashes when the RAG provider is on the same agent

**Severity:** blocker

`StoreChatHistoryAsync` serializes the RAG message's attached `MongoDBRAGResult` (a `BsonDocument`) with
System.Text.Json, which throws `InvalidCastException`. Found by the end-to-end tests on `dotnet-fundamentals`.

**Resolved (L-032, #50):** injected RAG context is not stored by History by default. Upstream #59's History-side stripping of unsupported `AdditionalProperties` (ABX-113) was assessed and rejected (it silently loses data and contradicts exact-bytes storage).

### R-048: Concurrent first writers to a new Chat History session fail

**Severity:** major

The sequence counter is created by an upsert whose filter includes `_kind` and the scope fields, so a concurrent duplicate-key
upsert isn't retried by the server and isn't caught. Two writers to a new session often fail with `MongoDBPersistenceException`
wrapping E11000 (4 of 25 rounds had both succeed on Atlas Local). The test double serializes `findAndModify`, so it can't show it.

**Resolved 2026-12-04 (L-037, L-038):** the counter upsert runs inside the save transaction; concurrent first writers converge on real
Atlas Local (25 rounds, distinct and identical batches).

### R-049: Oversized Chat History message throws a raw FormatException

**Severity:** minor

A message over 16 MB fails with `System.FormatException` ("larger than MaxDocumentSize"), not a `MongoDB*` exception. A message just
under the limit works. Since L-037 nothing is left behind (the save is one transaction), but the exception type is unchanged.
Since R-029 the stored size is the escaped JSON text, so escape-heavy content hits the limit sooner: emoji and other non-BMP
characters take 12 bytes instead of 4, and `"`, `\` and control characters 2 instead of 1 (1.5M emoji now fail; they saved before).
A pre-insert size check that throws a `MongoDB*` exception would fix both.

**Resolved 2026-12-17 (L-081), and widened to the Session and Checkpoint stores:** History, Session (`CreateAsync`, `SetAsync`) and Checkpoint (`SaveCheckpointAsync`)
measure the exact document that will be stored before any server call and reject one over 16 MiB (16,777,216 bytes; exactly that size is accepted) with `MongoDBPersistenceException`
(sizes are serialized document bytes; the message names the size and the limit, never the content). Observed on driver 3.14.1 and Atlas Local 9.0.9 (also 8.3.2): History insert and Session create and
Checkpoint save threw a raw `FormatException`; `Session.SetAsync` never did (the driver sends the update whatever its size) and the server refused it in three bands, all reaching callers as the generic
`MongoDBPersistenceException`: the resulting document over the limit (code 10334), the update command over 32 MiB + 64 KiB (10334), and above the 48,000,000-byte message limit the server closes the connection and the driver retries once.
Checkpoint rejects before the converge read and the transaction. Design taken from upstream #62 (ABX-122) and rewritten for our transactional, exact-bytes save. Behaviour changes: an oversized set with a stale `expectedVersion` now returns the size error (was a
concurrency error); an oversized checkpoint whose id exists with different content now returns the size error (was a conflict). Not done: a public `MaxDocumentBytes` option (internal constant), a pre-check before the model call, a distinct exception type.
One edge: an overflowing `Retention` on an idempotent re-save of an already stored batch now throws in the pre-check (needs `Retention` over about 7,970 years; unreachable in practice).

### R-052: Stored payloads are not human-readable

**Severity:** question

Chat History (since R-029, L-035), the session store and the checkpoint store each keep their payload as the serializer's exact UTF-8
JSON in BSON Binary, so `mongosh` and Compass show `BinData(0, "...")` (base64) and the payload can't be queried or indexed. The text is
recoverable (`doc.<field>.buffer.toString('utf8')`). A BSON string would also be exact for valid text and readable, but the record doesn't
say whether readability was weighed against Binary, and it is unchecked whether a string can hold every payload the serializers produce.
Revisit for all three stores together: Binary or string, a schema or format version bump for each, the serialize and deserialize code, the
duplicate and identity checks that compare bytes, and tests. Reading `message` in History is the case that prompted it.

**Resolved 2026-12-24 (L-104, ADR 0020):** all three stores keep the payload as a document that gives exactly the same JSON back, or as JSON text when a document cannot.

**From the customer support app (2026-12-23):** "open the database and look" is a natural thing to show, and every conversation is base64. A search of the stored history for a word in it found nothing.

### R-060: History index methods let a raw driver TimeoutException escape

**Severity:** minor

Found by an external review (L-060). `MongoDBChatHistoryProvider.EnsureIndexesAsync` and `ValidateIndexesAsync` caught only `MongoException`, so a driver
`System.TimeoutException` (no server could be selected) escaped raw. The Session store was fixed for the same thing in R-058; History was missed.

**Resolved 2026-12-14 (L-061):** both catch `MongoException or TimeoutException` and map to `MongoDBPersistenceException` and
`MongoDBRetrievalException`, with a Docker-free test over `LazyCollection`.

### R-091: A shortened conversation can start with a tool result

**Severity:** major

`MaxMessages`, `MaxAge` and expiry cut between any two messages, so a load can start with a tool result whose call was cut off, or with a confirmation whose request was. Reproduced. OpenAI-style model services are reported to refuse such a request (not checked here); a failed turn stores nothing, so every later turn would fail as well.

**Resolved 2026-12-25 (L-108):** such messages are left out at the start. A complete conversation is returned as stored.

### R-108: History's sequence counters outlive the retention

**Severity:** minor

With `Retention` set, messages expire and the counter of each session stays, with its user, tenant and session ids.

**Resolved 2026-12-27 (L-161):** the counter carries the latest expiry of its messages and the TTL index covers it. One that numbered messages which never expire stays.

## RAG (vector, full-text, hybrid)

### R-026: RAG injects results as Tool-role messages

**Severity:** blocker

`MongoDBRAGContextProvider.cs:141` emits `ChatRole.Tool` messages with no preceding tool call. OpenAI-style APIs reject these
or client adapters drop them, so the context never reaches the model. MAF's `TextSearchProvider` uses one `User` message.

**Resolved (L-032, #50):** one `User` message with a text part and a citation per chunk. Upstream #59's version (ABX-125) was assessed 2026-12-17 and not taken; one idea is tracked as R-078.

### R-035: Use TextSearchProvider for RAG

**Severity:** major

It ships in `Microsoft.Agents.AI`, already a transitive dependency, and provides the on-demand tool mode the spec
requires.

**From the customer support app (2026-12-23):** the app wrote its own `search_help` tool over `SearchAsync`, because the provider only injects results before each call. That is where the citation problem of L-099 came from: what the model sees of a result was the app's to get wrong.

**Resolved 2026-12-24 (L-105, ADR 0021):** `MongoDBRAGProvider.CreateTextSearchProvider` creates it, and `MongoDBRAGContextProvider` is gone. The support app uses the tool.

### R-036: RAG filters cannot change per request

**Severity:** major

Only the construction-time `MandatoryFilter` exists, so multi-tenant apps need a provider per tenant or user.

**Resolved 2026-12-27 (L-168, ADR 0033).**

### R-066: A HybridRrf `$rerank` rejection is reported as a `$rankFusion` rejection

**Severity:** minor

In `MongoDBRAGProvider.SearchCoreAsync` the HybridRrf `$rankFusion` catch comes before the reranking catch, and `IsUnsupportedRankFusionError` accepts any code 40324 or 115. A server that rejects `$rerank`
(every Atlas Local image, and Atlas without Native Reranking) therefore yields a `MongoDBCapabilityException` that blames `$rankFusion` and points at `ValidateHybridSearchCapabilityAsync`, not the reranking
requirements (Atlas, MongoDB 9.0+, Native Reranking in Project Settings, `ValidateRerankCapabilityAsync`). The type is right and the diagnosis wrong. `dotnet-rag-native-reranking.md` says a recognized `$rerank`
rejection always gets the reranking message, which is false for HybridRrf. No test pins the mapping: the double-based rejection tests are vector-only, and the two real-server Hybrid rerank tests pass even if
`IsUnsupportedRerankError` always returns false. Possible fix: in HybridRrf mode with reranking on, check the rerank catch first when the message names `rerank`, and add a Hybrid case to the rejection tests.

**Resolved (L-120), checked 2026-12-27:** a rejection that names `$rerank` is the reranking error.

### R-067: A STALE but queryable index is not ready for the Hybrid check and healthy for the diagnosis

**Severity:** question

`MongoDBSearchIndexes.Classify` treats a STALE index as building, so `ValidateHybridSearchCapabilityAsync(requireReady: true)` (run before every Hybrid search) throws `MongoDBIndexNotReadyException` for it,
while `DiagnoseEmptySearch` (Memory and RAG) judges the same index by its `queryable` flag and calls it healthy. A STALE index still answers queries. Decide which is right (a stale but queryable index
probably should not block Hybrid searches) and make the two agree; untested either way.

**Resolved 2026-12-25 (L-108):** a Hybrid search needs only `queryable: true`. Checked on Atlas Local 9.0.9: after a Search index was updated, it was BUILDING and queryable for about 3 seconds, every Hybrid search
in that time was refused, and with the change they all work. The explicit `Validate*` call still requires READY.

### R-068: RAG citation URLs have no scheme allow-list

**Severity:** minor

`MongoDBRAGContextProvider.TryCreateAbsoluteUri` accepts anything `Uri.TryCreate(value, UriKind.Absolute)` accepts, so a stored source URL such as `javascript:...`, `data:...` or `file:///...` becomes the
citation `Url`, and on Unix a rooted path like `/docs/a` parses as `file:///docs/a`. The URL comes from the chunk's source field (ingested data), and a consumer that renders it as a link could be handed an
unsafe scheme. Decide whether to allow only `http` and `https` (and what to do with the rest: drop the URL, keep the title). Untested for invalid values other than "not a url".

**Resolved 2026-12-24 (L-105):** only `http` and `https` URLs reach the model; the source name stays. `SearchAsync` returns the stored value.

### R-097: A very long message switches RAG off for several turns

**Severity:** minor

The search before a model call embeds the whole text. A pasted log is too long for an embedding model, and in a test a full-text search for 20,000 words found nothing. The framework keeps the last three user messages for the search, so the next turns fail too.

**Resolved 2026-12-25 (L-108):** the last 4,000 characters are searched for. `SearchAsync` takes any length.

### R-104: A RAG search downloads the stored vectors

**Severity:** minor

The pipelines project nothing, so that `RawDocument` holds the whole document, embedding included. At 768 dimensions that is about 10 KB per result, around 50 KB for each search with the default five, several times the text. Leaving the vector field out would change what `RawDocument` holds.

**Resolved 2026-12-27 (L-140):** every search ends with `$unset` of the vector field; no option to include it.

### R-106: Reranking by default only reorders the same results

**Severity:** major

`RerankCandidateCount` defaults to `MaxResults`, so `$rerank` gets the results that would have been returned anyway. Hybrid's branch limits do not grow with a larger candidate count either, so it reranks at most what the two branches fetched. The comments on the options say the reranker sees a larger pool.

**Resolved 2026-12-27 (L-155):** ten candidates for each result by default, at least 50 and at most 1,000, and Hybrid's branches grow to match. Never run on a real server.

### R-111: Rerank and hybrid failures are handled loosely

**Severity:** minor

Read in the code; `$rerank` has not run on a real server. The rerank score is read from `$meta` again after the rerank stage set it. A candidate without the text field is sent to `$rerank`. Any server error that names "rerank" is reported as reranking being unsupported, and any that names "rankFusion" as hybrid search being unsupported. A comment says the driver has no `$rerank` builder; it has.

### R-112: Hybrid compares index definitions before every search

**Severity:** minor

Full-text and vector search leave a wrong index to the server or to `ValidateIndexesAsync`. Hybrid refuses to search when an analyzer or similarity differs from the options, and repeats the check on every search when the mapping is dynamic and there is a filter. A filter on a field that is not indexed for filtering does not need this check to be safe: Atlas Local refuses `Equal`, `NotEqual` and `NotIn` on one (tried 2026-12-27). (True of `$vectorSearch` only: see R-118.)

**Resolved 2026-12-27 (L-160):** before a search, only that both indexes exist, are queryable and index the filter fields; the rest is for `ValidateIndexesAsync`.

### R-113: Some filter values are refused, and others may never match

**Severity:** minor

Read in the code. A `Guid` is refused. A `decimal` is accepted and may match nothing. `In` with mixed types works in vector search and fails in full-text. `In` takes at most 200 values. Range bounds are `double`, so a large `long` is rounded.

**Resolved 2026-12-27 (L-159):** a `Guid` is accepted; a `decimal` and an `In` that mixes kinds are refused. Left as they are: at most 200 values in one `In` (join several with `Or`), and `double` range bounds.

### R-118: Full-text search excludes nothing over a field its index does not map

**Severity:** major

A `NotEqual` or `NotIn` filter is a `compound.mustNot` in `$search`. Over a field that the Search index does not map for
filtering (not mapped, or a string under a dynamic mapping) the clause matches nothing, so nothing is excluded and no error
is raised: a `FullText` search returns what `MandatoryFilter` was meant to hide, and so does `HybridRrf`'s text input with a
dynamic mapping. `Equal` and `In` find nothing there, which is safe. `$vectorSearch` refuses such a field. Seen on Atlas
Local 9.0.9, 2026-12-27.

**Resolved 2026-12-27 (L-169):** a filter with an exclusion is also applied by a `$match` after `$search`.

### R-119: A full-text filter compares as the index says

**Severity:** major

`equals` and `in` in `$search` compare what the index holds. A `token` mapping with a `lowercase` normalizer let a filter on
tenant `Acme` return the chunks of `acme`, and a `number` mapping in its `double` representation takes whole numbers above
2^53 for their neighbours. `$vectorSearch` compares the stored values. Seen on Atlas Local 9.0.9, 2026-12-27.

**Resolved 2026-12-27 (L-172):** every filter is applied by a `$match` after `$search` too.

### R-120: A storage filter that builds new messages makes recalled text a memory

**Severity:** major

Memory keeps what context providers added from being stored by the marks on each message. An application's
`StorageInputRequestMessageFilter` was given those messages too, so one that built new messages, to redact them say, lost
the marks, and recalled memories and RAG passages were stored as things the user had said. The option's documentation said
this could not happen. Found by a test, 2026-12-28.

**Resolved 2026-12-28 (L-175):** the filter is not given what context providers added.

### R-121: A case-insensitive collection merges users

**Severity:** minor

A collection created with a default collation that ignores case compares user and tenant names with it, so `u` reaches
`U`'s documents. Seen for Memory's `ListAsync` and deletes, and for the Checkpoint Store's deletes (2026-12-28). Read in
the code and not tried: the other reads of the Checkpoint Store, the Session Store's `ListAsync`, and session ids in Chat
History. Vector and Search filters do not use the collation.

**Partly resolved 2026-12-28 (L-176):** Memory's `ListAsync` and deletes, and the Checkpoint Store's deletes, use the
simple collation. In such a collection those cannot use the string keys of its indexes, so they examine more. Open: the
rest, or a refusal to use such a collection.

**Resolved 2026-12-28 (L-181):** the four stores refuse a collection with any collation. One that heeds case merges users too.

### R-122: Memory remembers what the user did not just say

**Severity:** major

The documentation says that only what the user said is remembered. When the caller sent the whole transcript, the replies in it
were stored too, and a deleted memory was stored again by the next run. In a workflow another agent's reply was stored as the
user's words. Reproduced 2026-12-28.

**Resolved 2026-12-29 (L-196):** by default the user's messages after the last reply are stored, without those that name an author.

### R-128: A workflow that is sent a transcript brings deleted memories back

**Severity:** major

A workflow turns the replies in a transcript into user messages with the names of their agents. Memory skipped those and read on, so
it stored earlier messages of the user again, also deleted ones. Reproduced 2026-12-29.

**Resolved 2026-12-29 (L-200):** a named reply before the user's last words ends what is read.

### R-130: Memory on an agent in a workflow stores the workflow's own instructions as the user's words

**Severity:** major

When a handoff returns control, in autonomous handoffs and in Magentic workflows, an agent is given instructions as unmarked user
messages. In a Magentic workflow a model writes them, so planted text can become a memory of what the user said. Reproduced
2026-12-29.

**Resolved 2026-12-29 (L-201), by documentation:** Memory goes around the workflow, where it sees only what the user sent. On an agent
inside one it cannot tell them apart.

### R-136: Half a character in a message fails the run

**Severity:** minor

Memory fails open, but half of a surrogate pair threw `EncoderFallbackException` through it. Reproduced 2026-12-28.

**Resolved 2026-12-29 (L-204):** it is replaced with U+FFFD, also in a chunk and in a retriever's query.

### R-123: One session of another version stops the list

**Severity:** major

`MongoDBAgentSessionStore.ListAsync` threw when a session on the page had another `schema_version`, so that user's sessions
could not be found and deleted. Reproduced 2026-12-28.

**Resolved 2026-12-29 (L-197):** it is listed.

### R-124: A changed source cannot be replaced safely

**Severity:** major

Deleting a source and adding it again lost it when the embedding model failed in between, and adding alone left the chunks that
the new version no longer has. Read in the code, 2026-12-28.

**Resolved 2026-12-29 (L-198):** `ReplaceSourceAsync`.

### R-125: Two processes that add the same new chunks collide

**Severity:** major

With a tenant or a mandatory filter, two calls of `AddChunksAsync` at once with the same new chunks nearly always failed in one
of them, with a message that the ids were taken outside the tenant. Reproduced 2026-12-28.

**Resolved 2026-12-29 (L-198):** the refused chunks are sent again, and then replace the others.

### R-129: Two replacements of a source can both win on a sharded cluster

**Severity:** minor

The transaction read with `local`, which shows each shard as of another moment. When one replacement committed between two shards'
reads of the other, both kept their chunks. Reproduced 2026-12-29 on sharded 9.0 and 7.0 clusters.

**Resolved 2026-12-29 (L-200):** it reads with `snapshot`.

### R-133: A collection that ignores case can show a tenant another's chunks

**Severity:** major

With a case-insensitive collation on the collection and a lowercasing mapping in a hand-made Search index, a full-text search for tenant
`Acme` returned the chunks of `acme`. Reproduced 2026-12-28.

**Resolved 2026-12-29 (L-204):** a text search with a filter asks for the simple collation.

### R-131: A chunk's title is not in its vector

**Severity:** minor

Only a chunk's text is embedded. A section that does not name its subject, as after a heading, is hard to find by meaning.

**Resolved 2026-12-29 (L-202), by documentation:** start the text with the titles. The support app does.

### R-132: Changed help articles never reach an existing database

**Severity:** minor

The support app embedded its articles once for each model, so an edited article stayed as it was in a database that had it.

**Resolved 2026-12-29 (L-202):** every start stores what changed and deletes what is gone.

### R-126: A refund that waits does not survive a changed workflow

**Severity:** major

Once the support app's refund workflow had other steps, no manager could decide a refund that was already waiting: the framework
refuses the old checkpoint. Reproduced 2026-12-28.

**Resolved 2026-12-29 (L-199):** the decision is applied without the workflow, also when its checkpoint is gone.

### R-127: A deeply nested answer breaks the chat page

**Severity:** minor

Markdig refuses Markdown that is nested about 130 deep, with an exception while the support app's page renders. Reproduced
2026-12-28.

**Resolved 2026-12-29 (L-199):** such an answer is shown as plain text.

## Session and checkpoint persistence

### R-018: Session GetAsync returns expired sessions

**Severity:** minor

TTL deletion is delayed, so expired documents can still be found.

**Resolved 2026-12-22 (L-091):** `GetAsync` and the versioned `SetAsync` treat a logically expired session as absent, `CreateAsync` replaces it atomically (continuing its version); `DeleteAsync` and the unconditional `SetAsync` are unchanged.

### R-134: A save that runs again after its commit deletes its own files

**Severity:** major

The driver can run a transaction again after a commit that was made. Chat History then deleted the files of the messages it had just
stored. The Checkpoint Store did too, and reported a failure. Rare. Reproduced with a fault 2026-12-28 and 2026-12-29.

**Resolved 2026-12-29 (L-204).**

### R-135: A missing file can make a conversation unreadable

**Severity:** major

A missing file is replaced by a note, but when the same content held a second file, reading the conversation failed. Reproduced
2026-12-28.

**Resolved 2026-12-29 (L-204):** the note stands for the whole content.

### R-137: One registration puts another's files in its own database

**Severity:** major

With two `AddMongoDBAgentFramework` calls, `StoreAttachmentsInGridFS()` on one also turned it on for the components of the other,
and put their files in its own database. Reproduced 2026-12-28.

**Resolved 2026-12-29 (L-205):** it is for the components added to the same call, in the database of each.

### R-138: Some reads and writes have no deadline

**Severity:** minor

Listing and deleting memories, and adding, replacing and deleting chunks, could wait for ever, though the README and the changelog
said that nothing does. Reproduced with a fault 2026-12-29.

**Resolved 2026-12-29 (L-205):** these have one. The README names what has none.

### R-139: Checkpoint retention can end a conversation for good

**Severity:** major

A workflow hosted as an agent goes on from the checkpoint its session names. Once `Retention` has deleted that, every run of the session
fails, and the README recommended `Retention` without saying so. Reproduced 2026-12-29.

**Resolved 2026-12-29 (L-205), by documentation:** checkpoints have to outlast the session. The exception names the cause.

### R-140: A very large file is refused only after the model call

**Severity:** minor

With `Attachments`, a run with a file over about 125,000,000 bytes was not refused at first. `System.Text.Json` writes no longer
string, so the save failed after the model had answered. Reproduced 2026-12-31. The report also named base64 in an unusual form;
`DataContent` does not accept that.

**Resolved 2026-12-31 (L-206):** the run is refused before the model is called.

### R-141: A failed search before a model call is logged nowhere

**Severity:** major

`CreateTextSearchProvider()` without a logger factory gave the framework none, though the retriever had one. The agent then
answered without passages and nothing said why. Reproduced 2026-12-31.

**Resolved 2026-12-31 (L-206):** the retriever's own factory is the default.

### R-142: A run report started in an iterator misses tool searches

**Severity:** minor

.NET restores the asynchronous context at each `yield`, so a `MongoDBRunReport` started in an iterator does not list what the
model searched for with a tool. Reproduced 2026-12-31.

**Resolved 2026-12-31 (L-207):** `MongoDBRunReport.Follow` reads the run for the report.

### R-143: Search indexes that are being deleted, or that failed and still answer

**Severity:** minor

MongoDB lists an index it is deleting as `DELETING`. Setup compared it with the options and called it a mismatch, or took it for
the index it was to create, though our own advice is to drop an index and run setup again. An index listed as `DOES_NOT_EXIST`
was not created. A hybrid search refused a `FAILED` index that still answers from the version before. Atlas Local shows the
last, after a change to an unknown type set, and not the other two, so their tests replace the listing.

**Resolved 2026-12-31 (L-206).**

### R-144: Memory misses the user's words after an agent that ends without a reply

**Severity:** minor

When an agent of a workflow gets a tool call approved and then ends without any message, Memory on the agent after it does not
store what the user said. Reproduced 2026-12-31.

**Not changed (L-206):** the messages are the same as those of an earlier turn whose memory may have been deleted, and storing
that again is worse than missing one. Memory around the workflow, which the README recommends, is not affected.

### R-019: Checkpoint store requires transactions

**Severity:** question

It won't work against a standalone server, which is common for local development.

**Resolved 2026-12-04 (L-040):** keep the requirement. A standalone `mongod` is a degenerate deployment; Atlas Local (the test container)
is a single-node replica set, and MongoDB has transactions, so the stores should use them rather than avoid them for one default.
Chat History now requires transactions too (L-037). Remaining, both done: a clear `MongoDBCapabilityException`, and detection of the
driver's client-side standalone error (R-051). One test now runs against a real standalone `mongod` (R-051, R-057).

### R-033: Checkpoint listing downloads full payloads

**Severity:** major

No projection, so `RetrieveIndexAsync` fetches every checkpoint payload to read a few metadata fields.

**Resolved 2026-12-22 (L-090):** the listing finds and the max-sequence find project the payload out (inclusion list); `GetLatest`, `Load` and `Retrieve` still read it.

### R-042: Session store needs an AIAgent on every call

**Severity:** minor

**Update 2026-12-24 (L-102):** one store now serves every user, but `GetAsync`, `CreateAsync` and `SetAsync` still take the agent. Decide with R-045.

**Closed 2026-12-24 (L-106):** the framework's own `AgentSessionStore` methods take the agent on every call too. Only the agent can turn its sessions into JSON and back.

### R-043: Runtime version check targets the wrong assembly

**Severity:** minor

It checks Abstractions, fails at construction, and ADRs 0012 and 0018 describe a session-hosting contract that doesn't
exist.

**Resolved (L-022), checked 2026-12-27:** there is no runtime version check.

### R-045: Derive the session store from AgentSessionStore

**Severity:** major

MAF has shipped a public (experimental) `AgentSessionStore` in `Microsoft.Agents.AI.Abstractions` since 1.22.0, so the
"no public session contract" premise behind R-043, the ADRs and the 1.0 blocker no longer holds.

**Resolved 2026-12-24 (L-106, ADR 0022):** `MongoDBAgentSessionStore` derives from it. The support app uses the contract and no longer wraps the store.

### R-051: Checkpoint store misses the client-side standalone error

**Severity:** minor

Against a standalone server the driver usually throws a client-side `NotSupportedException` ("Standalone servers do not
support transactions") once the topology is connected, not server error code 20, so the store's code-20 check let the raw
exception escape. Its test only threw a fabricated code-20 error. Fixed with the shared `MongoDBTransactionSupport` helper (L-038).
Since 2026-12-10 (L-053) a Checkpoint store test saves against a real standalone `mongod` in its own container and gets the capability
exception from the client-side `NotSupportedException`; that is the only branch a real standalone reaches, so the server-side code-20 path is
covered by the helper's unit tests only. The test is skipped when `MONGODB_URI` is set (R-057).

**Resolved (L-041), checked 2026-12-27:** the store uses `MongoDBTransactionSupport`, which knows the client-side shape.

### R-053: Checkpoint store transactions strand on cancellation and fail on some client read concerns

**Severity:** major

Found while reviewing the Chat History transaction change (L-041, L-043), whose History code is fixed; `MongoDBCheckpointStore.SaveCheckpointCoreAsync`
(`WithTransactionAsync` around the sequence allocation and insert) had the same two problems and was not changed then. (1) A cancelled or
timed-out save ends its transaction client-side without the server being told (the driver aborts and commits with the cancelled token), so
the server keeps the counter write open for 60 to 90 s and every later save to that session conflicts until then. History now aborts with its
own short deadline and also marks the session dirty and sends `killSessions` (which is not available on Atlas M0 and Flex or to Stable API
strict clients). (2) The transaction does not pin a read concern, so a client default of `available` or `linearizable` is rejected with
code 72 (History pins `local`). Update the Checkpoint store the same way, with real-Atlas tests that use a client with its own server-session
pool (a different `ApplicationName`); the Session store uses no transactions.

**Part (2) fixed 2026-12-07 (L-044):** the Checkpoint transaction pins read concern `local`, primary reads and majority write concern,
with a real-server test on clients that default to `available` and `linearizable`. Part (1), cancellation, was still open then.

**Part (1) on a real server (2026-12-10, L-053):** it reproduces. A save cancelled or timed out inside its transaction leaves the transaction open
(seen as an idle transaction in `$currentOp`); `dropDatabase`, or a save to the same session from a client with its own session pool, then
waits on the order of a minute and a half. A client sharing the driver's session pool reuses the stranded server session and ends it at once.
The Persistence tests work around it (the timeout test hangs the pre-check find; the cancellation test uses its own client). Nothing was fixed then.

**Part (1) resolved 2026-12-18 (L-087):** the Checkpoint save aborts its transaction with its own deadline and kills the session on cancellation, sharing History's helpers; real-server tests cover cancel, timeout and cancel-after-insert, including a strict Stable API client.

**Resolved (L-087), checked 2026-12-27:** a cancelled save ends its server transaction, and the transaction sets its own read concern.

### R-054: Tool approval with the default per-run history persistence breaks the session

**Severity:** major

Found while reviewing the Chat History transaction change (L-043); it fails the same way before that change. A `ChatClientAgent` with an
`ApprovalRequiredAIFunction` and the default per-run persistence stores the assistant message that carries the `ToolApprovalRequest`; the
approval-response run then emits an assistant message with the same `MessageId` and different content (the `FunctionCall`), so History
rejects the batch as partly stored, or as incompatible stored data in the previous build, and every later run fails with
`InvalidOperationException: ToolApprovalRequestContent found ... no matching ToolApprovalResponseContent`. The error text ("save it with new
message IDs") is not actionable for the user. `RequirePerServiceCallChatHistoryPersistence = true` worked around it.

**Resolved 2026-12-18 (L-086):** a message is identified by its id and its content, so the re-emitted id is stored as a new message (schema 4).
End-to-end approval tests cover both persistence modes.

### R-055: The History cancellation tests have not run on real Atlas

**Severity:** minor

Found by the review of the Chat History transaction change (L-044). `integration-history` is the category the weekly real-Atlas job runs,
and `MongoDBChatHistoryCancelKillRaceTests` cannot run there: it builds a plain-TCP proxy from `MongoUrl.Create(uri).Server` (no TLS, no
credentials, and no meaning for a `mongodb+srv` URI) and reads `$currentOp` with `allUsers`, which needs cluster privileges. The other
cancel tests assume `killSessions` and Stable API behavior that M0 and Flex tiers differ on. Nobody has run any of them on Atlas. Once CI
runs, run `integration-history` on a real cluster; make the kill-race test skip when the URI is not a plain host (a `Skip` needs this R-NNN)
or move it out of `integration-history`.

`MongoDBCheckpointStoreCancelStrandingTests` (L-087) has the same status: it has run on Atlas Local only, and `integration-persistence` is also a weekly real-Atlas category.

### R-056: Wall-clock deadline tests are flaky

**Severity:** minor

Four tests that race a real clock against a short deadline have failed in CI or locally (2026-12-08):
`MongoDBMemoryIndexAndOwnershipTests.ReadinessDeadlineThrowsStableTimeout` (locally, and on Linux for #51),
`MongoDBRAGIndexManagerTests.WaitUntilVectorSearchIndexReadyThrowsStableTimeoutOnDeadline` (Linux, #50; the deadline expired before the first
poll, so the inner exception was a `TimeoutException` and not the expected `MongoDBIndexException`) and
`MongoDBCheckpointStoreBehaviorTests.RetrieveIndexAsyncAppliesOneOverallRetrievalTimeoutAcrossTheWholeMultiPageOperation` (Evergreen,
Windows `net472` only: two 40 ms delays against a 60 ms timeout, no exception; the coarse Windows timer, about 15 ms, probably ate the 20 ms of
slack), and `MongoDBRAGIndexManagerTests.EnsureHybridSharesOneOverallDeadlineAcrossBothIndexesInsteadOfDoublingIt` (Evergreen, Windows, two
target frameworks: the Vector Search index's own wait outran its 600 ms budget on a stalled host, so the error named the wrong index).

**Resolved 2026-12-09 (L-046, L-047):** the polling and timeout code takes an internal `TimeProvider` and the tests use a fake clock, so
no test depends on wall-clock milliseconds; the widened margins are gone. The 5 s single-inspection and success-path readiness tests moved
too. One real-clock test stays on purpose (`DeadlineClockTests.RealClockStillBoundsAHungOperation`). The History and end-to-end tests that
need a real server are unchanged.

### R-058: Session store catches let a raw driver TimeoutException escape

**Severity:** minor

Found by the independent review of the Persistence slice (L-056). Every `MongoDBAgentSessionStore` catch site caught only `MongoException`,
so a driver `System.TimeoutException` (no server could be selected) escaped raw from the driver call it guarded. The Checkpoint store and
History map it to `MongoDBPersistenceException` or `MongoDBRetrievalException`. Neither the old double tests nor the real-server tests
covered it.

**Resolved 2026-12-10 (L-057):** at each catch site, a driver `TimeoutException` is mapped like the Checkpoint store, with a test per catch.
The follow-up reads outside those catches are R-059.

### R-059: Session store follow-up reads let raw driver exceptions escape

**Severity:** minor

Found by the independent review of the R-058 change (L-057). Four `FindOneAsync` reads in `MongoDBAgentSessionStore` are not wrapped, so a
`MongoException` or a driver `TimeoutException` from them escapes raw from `CreateAsync`, `SetAsync` or `DeleteAsync`: the read of the existing
session inside Create's duplicate-key handler (about line 391) and inside Set's duplicate-key handler (about 525), the read after a Set whose
compare-and-swap matched nothing (about 560, outside the try), and the read after a Delete that matched nothing (about 667, outside the try).
An exception thrown inside a catch handler isn't caught by that try's other clauses. The Checkpoint store wraps its equivalent reads (its
delete's follow-up read is inside the try, and its existing-checkpoint read helper wraps both call sites, including the one inside a catch
handler).

**Resolved 2026-12-11 (L-058):** the four reads map driver failures to `MongoDBPersistenceException`, and Get's try covers only the read.

Also from that review: since R-058, Get's catch covers `ToRecordAsync`, which calls the agent's `DeserializeSessionAsync` (user code), so a
`TimeoutException` thrown by a custom agent's deserializer is wrapped as `MongoDBRetrievalException`. Narrowing that try to the `FindOneAsync`
call avoids it (done).

Consequences found by an external review (L-060): any exception from the deserializer, not only a `TimeoutException`, now escapes unwrapped, and the
telemetry category of the follow-up reads changed; both are now pinned by tests. The follow-up reads' read preference is R-061.

### R-061: Session store follow-up reads ignore the primary read preference

**Severity:** minor

Found by an external review (L-060). The follow-up reads after a duplicate key, a missed compare-and-swap or a delete that matched nothing used the collection's
read preference, so on a replica set a read could reach a secondary that did not yet have the first attempt's write and report a false conflict or a false
"no session". The Checkpoint store forces primary for the equivalent reads.

**Resolved 2026-12-14 (L-060):** `FindExistingForPersistAsync` reads from the primary; `GetAsync` and `ListAsync` keep the configured preference. Tested on the wire.

### R-062: Search index create misses Atlas Local's "duplicate index names" error

**Severity:** minor

Found when the Memory index manager tests moved to Atlas Local. When several `Ensure` calls create the same index at once, the loser's
`createSearchIndexes` fails with `duplicate index names for the same collection: <id>`: not code 68 and no "already exists" in the text. The shared
`MongoDBSearchIndexes.IsAlreadyExists` did not recognise it, so `Ensure` threw `MongoDBPersistenceException` instead of being idempotent. The old double
rejected losers with code 68, which hid it. The RAG index manager uses the same helper.

**Resolved 2026-12-15:** `IsAlreadyExists` also matches "duplicate index names". The idempotent `Ensure` re-inspects the index after an already-exists
failure, so on that path a wrong match cannot hide a missing index (the provider's own `EnsureVectorSearchIndexAsync(waitUntilReady: false)` re-inspects but does not fail if the index is still missing). Pinned by a unit case and by the concurrent-`Ensure` test on Atlas Local.

### R-063: The Memory index update path is only tested against Atlas Local's rejection

**Severity:** minor

Atlas Local rejects `updateSearchIndex` for vector search indexes (`"mappings" is required`), so a successful update can't be produced there. The two Memory
update tests assert the manager's request and the server's rejection, and `EnsureThrowsMismatchWhenTheIndexStillDoesNotMatchAfterUpdating` is not migrated, so
`Ensure`'s re-inspection after a successful update is untested. The two update tests would fail on a real Atlas deployment, so the weekly real-Atlas job's
`integration-index-management` run is expected to fail on them.

**Open:** add real-Atlas-only coverage (a successful update and the re-inspection after it) that runs when `MONGODB_URI` is set and is skipped on Atlas Local with
this ID, and make the two update tests accept a successful update on a real deployment.

**Update 2026-12-15 (L-070, L-072):** Atlas Local 9.x accepts a vector `updateSearchIndex`, and the tests default to `latest` (9.x), so the Memory and RAG update tests now pin the success path (the request, the
replaced definition, the re-inspection) there and keep the rejection assertions on 8.3.2 (chosen by the server version). The success branch has never run on real Atlas (`MONGODB_URI`, where updates are assumed to
be accepted), and an older Atlas Local reached through `MONGODB_URI` would take it and fail.

**Not doing (L-131):** the index update path is deleted.

### R-064: Search against a missing vector index returns nothing without a diagnostic

**Severity:** minor

On Atlas Local (and Atlas) a `$vectorSearch` against an index that does not exist, or is still building, returns an empty result rather than an error, so a
misconfigured index name or a forgotten `EnsureVectorSearchIndexAsync` looks like "no memories" and nothing is logged.

**Resolved 2026-12-15:** opt-in `MongoDBMemoryProviderOptions.DiagnoseEmptySearch` makes an empty Memory search list the index once (inside the retrieval deadline) and
warn if it is missing, not yet queryable or failed; the warning does not name the index, warns again only when the problem changes or a search finds results in between, and a failed inspection is a debug log
that never changes the result. Default off, so no extra call. Memory only (RAG has the same blind spot: open, to be done in the RAG R-050 slice).

**RAG resolved 2026-12-15 (L-074):** `MongoDBRAGProviderOptions.DiagnoseEmptySearch`, the same option for the RAG modes (the index or indexes the mode queries, separate state per index kind, the Hybrid pre-check
already throws for a missing or not-ready index so the diagnosis covers a regression inside its cache window).

### R-098: Session and checkpoint filters leave out the shard key

**Severity:** minor

Read in the code, not run on a sharded cluster. The unique indexes allow only a shard key that starts with their first fields, but session reads and writes filtered on `_id` and the identity without `scope_discriminator`, and the checkpoint counter on `_id` only. Such a query goes to every shard, and before MongoDB 7.1 an upsert like the counter's is refused.

**Resolved 2026-12-25 (L-108):** the filters carry those fields, as History's do. Not run on a sharded cluster.

### R-099: A confirmation is lost for good when its session is not saved

**Severity:** major

Found with the customer support app (2026-12-25), reproduced on Atlas Local with Agent Framework 1.28. When a tool needs approval, History stores the request, but the framework accepts an answer only if the session's own state remembers the request. History is saved first and the session last. If the session save is lost, because another request saved the session first, the process stopped or the write failed, every later turn of that conversation throws "ToolApprovalRequestContent found ... no matching ToolApprovalResponseContent". By default the second of two overlapping saves fails (ADR 0022), so two windows are enough. Reproduced by two overlapping turns and by deleting the session; not with a crash.

The app replaces the stored session when the turn asked for a confirmation. That does not help after a crash, or when both turns asked for one. Decide with the session conflict setting: users of a host cannot do what the app does. A related surprise, in the framework: a message sent while a request is pending silently declines it.

**Resolved 2026-12-27 (L-147, L-148):** History leaves out a request the session no longer remembers, so the conversation goes on and the user can ask again. Saved per service call, the same loss left a tool call with no result, which is left out too.

### R-102: A session conflict reaches a hosted client after the answer

**Severity:** major

Found by the step 9 trial through a real AG-UI host. The host saves the session after streaming, so the second of two overlapping runs sends its whole answer and `RUN_FINISHED`, then the connection breaks with an unhandled `MongoDBConcurrencyException`. With history kept in the session, that turn is gone though its user saw it succeed. With `MongoDBChatHistoryProvider` both turns are stored and only the session save fails, so a client that retries stores its turn twice. `docs/development/dotnet-evidence.md` has the options.

**Resolved 2026-12-27 (L-139), in part:** a save that would change nothing now succeeds, so overlapping runs with History and Memory in MongoDB no longer conflict. Sessions that differ, such as with history kept in the session, still fail after the answer.

### R-103: A hosted workflow's session outgrows the document limit

**Severity:** major

A workflow hosted as an agent keeps its checkpoints inside the session by default. With a nested handoff the session passes 16 MiB on the tenth turn, and the Session Store refuses it from then on (upstream #9371). Giving the workflow a `MongoDBCheckpointStore` with `InProcessExecution.OffThread.WithCheckpointing` keeps the session at about 20 KB; the README now says so. A host has one `CheckpointManager` for every caller, so `ForUser` cannot separate these checkpoints by user.

**Resolved (L-138, L-163):** the README says to give a hosted workflow a `MongoDBCheckpointStore`, and shows a `DelegatingAIAgent` that gives each session the current user's `ForUser` view.

### R-107: Checkpoints are not kept apart by application

**Severity:** major

The checkpoint store has no `ApplicationId`. Two applications that share a database, a collection and a `WorkflowId` read and delete each other's checkpoints for a session id.

**Resolved 2026-12-27 (L-156):** an optional `ApplicationId`; without it, ids are what they were.

## Index management

### R-017: Memory provider has an index-creation method

**Severity:** minor

`MongoDBMemoryProvider.EnsureVectorSearchIndexAsync` creates indexes from a runtime type. ADRs 0006 and 0016 say
runtime providers only validate indexes.

**Resolved (L-115, L-116, ADR 0025), checked 2026-12-27:** every component sets up its own indexes, only when `EnsureIndexesAsync` is called. Hooks never create one.

### R-081: Ensuring a search index fails when the collection does not exist

**Severity:** major

On a new database `MongoDBMemoryProvider.EnsureVectorSearchIndexAsync` throws `MongoDBPersistenceException`: the server rejects `createSearchIndexes` with "Collection ... does not exist". That is every app's first run, because the first memory is written later. It is not documented, and the integration tests create the collection first, so none caught it. Found by the customer support app, which now creates the collection itself. `MongoDBMemoryIndexManager` and `MongoDBRAGIndexManager` create indexes through the same helper, so they should fail the same way (read in the code, not run).

**Suggested:** the Ensure methods create a missing collection; the create-only and validate methods stay as they are.

**Resolved 2026-12-23 (L-094):** as suggested. The RAG failure was confirmed on a real server.

### R-082: The Search index definition cannot choose an analyzer

**Severity:** minor

`MongoDBSearchIndexDefinition` takes field names only, so every text field gets the server's default analyzer: no stemming and no stop words. In the customer support app "Is there a warranty on wheels?" ranks the shipping article first in full-text search, because "wheels" does not match "wheel" and "a" and "on" count.

**Suggested:** an optional analyzer name on the definition, compared by validation like the rest.

**Resolved (L-116), checked 2026-12-27:** `SearchAnalyzer`.

### R-083: Index management reports an unreachable server as a raw TimeoutException

**Severity:** minor

The Memory and RAG index managers and the RAG `Validate*` methods translate only `MongoException` (`MongoDBSearchIndexes`, `RequireServerVersionAsync`), so when no server can be reached the driver's `TimeoutException` escapes, not one of the package's exceptions. These are setup calls that should fail, so only the type is wrong. Found with R-077; read in the code, not reproduced.

**Resolved 2026-12-23 (L-097):** a new public `MongoDBConnectionException`, also for a lost connection, which was reported as a missing capability (RAG) or as a retrieval or persistence failure (Memory). Reproduced first for every index method.

### R-096: Ensure replaces an index that differs

**Severity:** major

`Ensure*` of both index managers updated an existing index that lacked something, which replaces its whole definition. A hand-made index lost its analyzer and its other fields. Reproduced.

**Resolved 2026-12-25 (L-108):** `Ensure*` creates or checks. A difference is an error that lists it and names the `Update*` method.

## Ingestion and samples

### R-105: The support app's memory walk-through recalls nothing

**Severity:** minor

Step 4 of its README, run with the default embedding model: "My gravel bike has an 11-speed cassette" scores 0.744 against "Which chain should I buy?", under the app's `MinMemoryScore` of 0.77.

**Resolved 2026-12-27 (L-141):** the step asks "What chain fits my bike?", which scores 0.794 against that memory. The cut-off is unchanged, and other phrasings can still miss.

Only the support app has been reviewed.

### R-100: The support app does not survive failures, two windows or a new embedding model

**Severity:** major

From the deep review of 2026-12-24. Two refunds in one answer: confirming one silently declined the other. A failed confirmation, or a second window, left a conversation that could not go on. A refund was paid before the decision was stored, and one that got stuck waited for a restart. The agent could not see refunds. A new embedding model made search return noise or kept the app from starting. The demo could be shown once.

**Resolved 2026-12-25 (L-109).** The review's claim that any other tool call beside `request_refund` breaks a conversation was wrong: it works, and a test now covers it.

### R-101: A History index repeats what the id guarantees

**Severity:** minor

`_id` is a hash of the scope, the session and `stable_message_id` (L-111), so the unique index `history_scoped_message_unique` on the same three can never refuse anything that `_id` does not. It costs a write and room for every message. Left alone: it can be removed later without breaking anything.

**Not doing for now, checked 2026-12-27:** as said above, it can be removed later without breaking anything.

### R-110: The support app can take a newly approved refund for a stuck one

**Severity:** minor

Recovery measures how long a refund has been stuck from when it was asked for. One approved later than that is at once due for recovery, which can call the payment while the approval is still calling it. The idempotency key protects the money.

**Resolved 2026-12-27 (L-151):** reproduced (the payment was called twice). The time of the decision is stored and an approved refund is measured from it.

### R-117: Two windows answering one confirmation at once is not tested

**Severity:** question

Both pass the pending check and both run the tool; the unique index protects the money. Whether the two saves leave a History that a model service accepts has not been tried.

**Tried 2026-12-27 (L-152), still open:** there is one refund, and each tool result follows its call. But both turns store the call and its result, so the History holds the same call id twice. Some model services are said to require these ids to be unique, which would fail every later turn; that has not been checked against one.

**Resolved 2026-12-27 (L-162):** the later save leaves out a call the History already holds a result for, so one refund and one call. Two saves at the very same moment can still both be stored. The second window's own run may still send a model service both, and fail; nothing is stored for a failed run.

## Tests

### R-005: Test on every shipped TFM

**Severity:** minor

Tests and samples target `net10.0` only, so the `net8.0` and `net9.0` builds only get a package smoke test.

**Resolved (L-025, L-026), checked 2026-12-27:** the tests target every library framework, `net472` on Windows.

### R-012: Remove the redundant MAF reference from tests

**Severity:** nit

PackageReferences flow through ProjectReference, so the stated reason for it is wrong.

**Resolved (L-028), checked 2026-12-27:** the test project has no Agent Framework reference of its own.

### R-014: Move to xUnit v3

**Severity:** nit

**Resolved (L-014), checked 2026-12-27:** the tests use xUnit v3.

### R-044: No sample or test runs a real agent

**Severity:** major

Nothing drives a `ChatClientAgent` with these providers, which is why R-026 and R-027 went unnoticed.

**Resolved (L-016), checked 2026-12-27:** end-to-end tests run a `ChatClientAgent`.

### R-050: Hand-written test doubles hide server behavior

**Severity:** major

Most coverage runs against `DispatchProxy` doubles that imitate MongoDB, and they miss real behavior (concurrent upserts, the
document size limit, BSON encoding, real duplicate-key errors), so bugs like R-048 and R-049 passed. Move the behavior tests to
Atlas Local, keep a thin fault-injecting wrapper over a real collection for failures, and shrink the doubles to call counts and
timing. Needs a design pass first; tracked with the test-double fidelity slice.

**Persistence done 2026-12-10 (L-050):** the Session and Checkpoint store tests run on Atlas Local, their doubles are deleted, and
`FaultInjector` (a forwarding proxy over a real collection that can fail, hang or hook the nth call) is the one allowed wrapper.

**History done 2026-12-11 (L-059):** the History tests run on Atlas Local and `HistoryTestDoubles` and the older fault helpers are deleted;
`LostCommitReply` is the one approved sibling wrapper. L-062 records what the Docker-free loop lost and won back.

**Memory done 2026-12-14:** the Memory tests run on Atlas Local or, when they make no server call, in the Docker-free loop; the Memory doubles are deleted.
`FaultInjector` now also wraps `collection.SearchIndexes`. It found R-062; R-063 is the one gap it could not close. RAG remains, its own slice. Open until then.

**RAG done 2026-12-15 (L-073):** the RAG tests run on Atlas Local or, when they make no server call, in the Docker-free loop; the RAG doubles are deleted except `RAG/RerankDoubles.cs`, a canned-aggregate double for
`$rerank` (rejected by every Atlas Local image) that also serves the score-mapping tests that need a pipeline-produced score. `FaultInjector` also wraps `collection.Database`. Resolved for all four stores; the
follow-ups are R-065 and R-066 to R-070.

**Resolved (L-064 to L-073), checked 2026-12-27:** the server doubles are gone, except the approved `$rerank` one.

### R-057: Standalone-server capability tests can't run against an external deployment

**Severity:** minor

The test that proves a store refuses a server without transactions needs a standalone `mongod`, which the test run
starts in its own container. With `MONGODB_URI` set (an existing deployment, as in the weekly real-Atlas job) no
standalone server is available, so that test is skipped with this ID. Two History tests (the no-transactions cases) are skipped the same way.

**Accepted, checked 2026-12-27:** a standalone server cannot be made on an existing deployment, so the skip stays.

### R-065: CI runs the integration tests on one MongoDB version only

**Severity:** minor

The tests default to the `latest` Atlas Local image (L-072), so every CI integration run (the GitHub build, the weekly compatibility run, Evergreen) uses whatever `latest` is that day (9.0.9 on
2026-12-15). Two consequences: a green CI can turn red when `latest` moves (it did for 9 tests moving from 8.3.2 to 9.0.9, L-070), and the older versions run nowhere in CI, so the 8.x branches of the
version-aware tests (`TestServerVersion`) are never exercised there. `ATLAS_LOCAL_IMAGE` exists so a run can pin another image, but no job sets it yet. Decided (L-069): CI also runs the older supported
versions and `preview`. Open: the matrix (at least the oldest supported, 8.0 being the floor for `$rankFusion`, the current 8.x and 9.x lines, and `preview`, which today is the same build as `latest`);
whether the PR leg uses a dated tag or digest with `latest` on a schedule; recording which build ran in the CI log (the fixture prints the image and server version once per process). A smoke test of
native reranking against a real Atlas deployment with Native Reranking enabled (`MONGODB_URI`; skipped otherwise) belongs here too: no local image runs `$rerank` (L-070), so nothing else shows the
feature works. The real-Atlas success branch of the R-063 tests (vector update accepted) has never run on real Atlas either.

**Stage 1 done 2026-12-15 (L-075):** PR, push and Evergreen runs pin a dated image (`dotnet/atlas-local-image.txt`); `dotnet-atlas-local-matrix.yml` runs `latest`, 8.3.2 and `preview` weekly. **Still open:** an 8.0 leg (the suite is
unverified on 8.0), the real-Atlas native-rerank smoke test, the R-063 success branch on real Atlas, and the first real run of the matrix workflow and of the Evergreen change.

**Partly resolved (L-164, L-165):** CI pins an image and a weekly matrix runs `latest`, 8.3.2, 8.0.40 and `preview`. Still open: the two real-Atlas checks above and the first real run of the matrix and Evergreen jobs.

### R-069: The RAG security wiring has no Docker-free test

**Severity:** minor

The RAG tests now run on Atlas Local, and the Windows `net472` CI job runs only `Category!=Integration`. Mutations that drop the mandatory tenant filter from the Hybrid text branch or from the non-rerank vector
stage survive the Docker-free loop and are caught only by the Docker suites. Several other branches lost their only Docker-free test (fast-loop line coverage of the RAG provider about 89% to 58%, the index
manager about 89% to 25%, the context provider 100% to 37%; accepted, L-073). One option is to extend the rerank double to record pipelines without reranking and assert filter placement per mode (a wider use
of the double, which needs approval); the other is to accept the gap and rely on the Docker suites.

**Resolved 2026-12-31 (L-208):** the retriever builds its pipeline without calling the server, and `MongoDBRetrieverPipelineTests` looks for every filter in every mode. No double is needed.

### R-070: Real-server test robustness follow-ups

**Severity:** minor

Collected from the RAG slice's reviews, none blocking: about 110 real-server tests have no `Timeout` and several set one equal to the inner guard, so a broken handshake reports xUnit's bare timeout instead of the
guard's message; `RAGRealServerTestBase.IndexReadyTimeout` (2 min) is longer than the test timeouts that call `ProvisionAsync`; the polling helpers (`SearchUntilCountAsync`, `WaitForIndexAsync` and friends) take
no `CancellationToken` and use `DateTime.UtcNow`; the Memory test `ConcurrentEnsureCallsAllSucceedWithExactlyOneWinningCreate` has the non-overlap weakness the RAG twin had (it passes under load even when
the "duplicate index names" recognition is removed); the Hybrid tenant-isolation pins settle on the vector branch alone, so only the wire assertions pin the text-branch filter; the 30 s index bounds fit Atlas
Local and are unverified on real Atlas; the fixture does not log the image digest, so a rebuilt `latest` of the same version cannot be told from the log; the Docker-block profile in `dotnet/AGENTS.md` covers
only the default sockets and is macOS only.

**Closed 2026-12-31 (L-208).** The polling helpers stop when their test does, and measure with a stopwatch. The wait for an index is shorter than the tests' timeouts. The test of concurrent creates is gone, and
CI uses a tag with a date, which is not rebuilt. The text branch's filter is checked by R-069's tests. Left as it is: most real-server tests have no `Timeout`, because CI stops a test that hangs for ten minutes and says which.

### R-071: A History batched-clear test timed out on the GitHub runner

**Severity:** question

`MongoDBChatHistoryBatchedClearUnitTests.AClearThatFailsBetweenBatchesIsRetriedToCompletion` hit its 60 s timeout in the "Run integration tests" step of the Build job on PR #78, and that PR's Evergreen patch also
failed (log not read). The test passed in every local full run, so it is probably load-dependent (a large batched clear on a shared runner that starts several Atlas Local containers), but it is unexplained. Read the
Evergreen log, see whether it recurs on the next PR, and then give the test a timeout derived from its work or make its data smaller.

**Closed 2026-12-31 (L-208):** never explained, and not seen again in a local run. These tests now have three minutes, because of the amount of data they write and delete.

### R-072: A fake-clock test measured virtual time after the call returned and flaked on Evergreen

**Severity:** minor

`BoundedExponentialPollingTests.RunAsync_bounds_a_hung_attempt_by_the_remaining_overall_deadline` asserted that the fake clock stood between 50 s and 52 s when `RunAsync` returned. After the deadline fires the
loop continues on a thread-pool hop, and `FakeClockExtensions.RunAsync` keeps advancing 1 s every ~1 ms of real time meanwhile, so a slow host overshoots (56 s on Evergreen, on #77 and #79; the unit phase fails
before any integration test runs). It failed 2 of 60 runs under CPU load locally.

**Resolved 2026-12-16 (L-076):** the test records the virtual time inside the attempt token's cancellation callback (it runs inside `Advance`, so it is exact), asserts one attempt and a minimum elapsed time, and no
longer bounds the virtual time after return. It passed 150 runs under the same load; disabling the per-attempt deadline bound makes it fail. A separate stall seen on #78's Evergreen (several unrelated tests timing out at 30 s together
while three Atlas Local containers started) is not explained and is not part of this item.

### R-084: The tests time out waiting for search indexes on a machine with many CPUs

**Severity:** major

Full runs on the Windows development machine (64 logical CPUs, 256 GB) failed with up to about 70 timeouts per framework, a different set each time, nearly all of them waiting for a search index. The same classes passed when run on their own.

**Root cause (measured 2026-12-23):** not mainly the load of other work, as first assumed. xUnit runs one test per logical CPU, so 64 at once here, against one Atlas Local container whose search service builds two indexes at a time by default, whatever the machine (`numConcurrentInitialSyncs` in its log), and one build is mostly fixed waiting. Tests queued for longer than their 30 s and 60 s timeouts. With 64 at once the full suite failed even on a nearly idle machine, also with faster index builds. Two more causes: the container started inside the first test's timeout unless `AF_TEST_PREWARM_ATLAS` was set (R-074), and `ObservedClock` showed a timer before it was registered, so a test could advance the clock too early and wait forever.

**Resolved 2026-12-23 (L-098).** The pinned and the `latest` image have the same search service version, so the image was not a factor.

### R-085: An app cannot choose which messages Memory stores

**Severity:** major

`MongoDBMemoryProvider` stores every user, assistant and system message of a turn. The base class `AIContextProvider` takes three filters (the input used for recall, and the request and response messages to store), but no constructor or option of ours passes them on.

**From the customer support app with a real model (2026-12-23):** a customer asked a question about the warranty that an earlier conversation had answered. The model got its own old answer back as a memory, did not call `search_help`, and repeated the answer with the old citation. If the policy had changed in between, the customer would have been told the old one. The app wants to remember what the customer said, not what the assistant answered.

**Resolved 2026-12-23 (L-100):** three filter options, named as in Agent Framework's own memory provider.

### R-086: Recalled memories have no score and no minimum score

**Severity:** minor

The framework hook always adds the `MaxResults` nearest memories, however far away they are, and leaves out their scores (`SearchAsync` returns them). In the customer support app every question therefore brings along unrelated things the customer once said, and the app cannot show why a memory was recalled. **Suggested:** an optional minimum score, and the score in each entry's `AdditionalProperties`. Left over from R-030.

**Resolved 2026-12-24 (L-107):** `MinScore`, and `_memory_score` on each entry. The app shows both.

### R-087: Concurrent direct Memory saves fail

**Severity:** major

`StoreAsync` made the fallback ids of messages without a `MessageId` after it had registered the attempt, outside the lock. Another call on the same provider in that window failed with "retry state is invalid". Old, but one provider for everyone (R-015) makes it likely. Runs through an agent were not affected.

**Resolved 2026-12-24 (L-103):** the ids are chosen under the lock.

### R-088: Abandoned direct saves stay in memory

**Severity:** minor

`SaveMessagesAsync` and Memory's `StoreAsync` keep the ids of a failed batch in the provider until the same batch succeeds, and nothing removes one that is never retried. With one provider for everyone (R-015), an outage can leave many, and every later direct save reads through them. Agent runs keep this in the session. **Suggested:** a limit, dropping the oldest.

**Resolved 2026-12-24 (L-107):** both keep the 1,000 most recent failed batches.

**Replaced 2026-12-25 (L-111):** neither keeps anything.

### R-089: An old session version matches after a delete

**Severity:** minor

Found by the review of R-045. A session's version starts at 1 again when it is deleted and created again, so `SetAsync` and `DeleteAsync` with an old `expectedVersion` can hit the new session. Saves through the framework's contract compare the random `save_id` instead. **Suggested:** make `Version` an opaque value that contains it.

**Resolved** (2026-12-27, L-137): `Version` includes the save ID.

### R-090: Index setup blames the deployment while the search service is starting

**Severity:** minor

Found with the customer support app on a new Atlas Local container. The server answered "Error connecting to Search Index Management service", and `EnsureVectorSearchIndexAsync` reported that the deployment type or server version may not support `$listSearchIndexes`. Someone reading that would change their deployment instead of waiting. The app only got through because it retries everything. **Suggested:** recognise the server's answer, wait for the service within the timeout when `waitUntilReady` is set, and otherwise say that it is not reachable yet.

**Resolved (L-115), checked 2026-12-27:** setup waits for a search service that is starting, and otherwise says it is not reachable.

### R-073: The real-server tests create and drop a database per test and contend on the shared container

**Severity:** minor

Every real-server test created a uniquely named database and dropped it, and xUnit runs the classes of one process in parallel against one Atlas Local container (up to five containers on a CI host). With a CPU-limited container the
catalog work stretched into seconds (own containers, three runs at once, 2026-12-16: at 0.5 CPU `commitTransaction` up to 13 s, `dropDatabase` 6.8 s, `aggregate` 6 s; each `dropDatabase` costs about 100 ms even idle), which is the likely
mechanism behind the 30 s and 60 s group timeouts on #78's Evergreen and #79's GitHub Build (R-071). Not reproduced as a failing run locally.

**Phase 1 done 2026-12-16 (L-077):** tiered reuse. A class-scoped database (`RealDatabase.ForTestAsync` / `ForSharedTestAsync`), collections emptied with a `maxTimeMS` `DeleteMany` and indexes kept between the tests of a class, a drift
check that fails the test that changed the shared structure, `[FreshDatabase("reason")]` for the tests that need their own database, `AF_TEST_ORDER` (reverse, shuffle) to expose order dependence, class databases dropped at assembly dispose only with
`MONGODB_URI`. Persistence and History are about 88% shared; Memory about 30%; RAG about 5%; EndToEnd none (the search-index tests stay fresh by design).

**Measured (same host and pinned image, three runs at once, `net11.0`; before and after four hours apart):** wall time at 1 CPU about 145 s to 129 s (about 11%), at 0.5 CPU no change (about 184 s both). `dropDatabase`, `createCollection`
and index builds down by about 40% in count; the slow `dropDatabase` operations about two thirds fewer and their worst case at 1 CPU 2.2 s to 0.19 s; the worst `commitTransaction` lower; at 0.5 CPU the single 13 s outlier is gone but
operations of 1 s or more are not fewer overall. The spec's criterion "lower worst-case latency at 0.5 and 1 CPU" is met at 1 CPU and only partly at 0.5. What is left is RAG and Memory search work (`aggregate`, `createSearchIndexes`, index builds,
about 70 to 147 s of summed server time per run at 0.5 CPU), which stays fresh by design. The per-test resets of the large History seeds (10,005 to 40,000 documents) cost more than before (slow-reset totals 1.4 to 4.4 s per run at 1 CPU, 6 to 11 s at 0.5 CPU,
worst single reset about 3 s at 0.5 CPU, deadline margin about 10x): accepted for now.

**Open:** (a) Tier 3: one collection and index per RAG (and Memory search) class with unique tenants and "seed, then poll", the only change that attacks the remaining cost; decide after looking at these numbers; (b) the large-seed History
tests could be marked `[FreshDatabase]` if the reset cost matters; (c) the held-counter tests in `TransactionEdgeCase` are shared (the spec put them in the fresh tier): their holder abort is now in a `finally`; (d) EndToEnd is entirely fresh; (e) a killed run against an external
deployment leaves every class database behind; (f) whole-suite repeats under CPU load were not run (only the new infrastructure tests, 50 times); (g) the 3 s timing assertion in the fast loop (`DroppingClassDatabasesRunsTheDropsConcurrently...`) is the one timing
assertion there: watch it in CI; (h) the baseline of a class's first shared test is accepted without enforcement, mitigated by order runs; (i) whether CI actually stops stalling is unknown until it runs.

**Closed 2026-12-31 (L-208):** the open points are accepted. Sharing one index among the RAG tests would make them depend on each other to save about two minutes.

### R-074: CI integration tests fail when the Atlas Local container starts inside the first tests' timeouts

**Severity:** minor

#77 to #81 failed their GitHub Build and Evergreen integration runs with one to five timeouts of 30 s or 60 s per run, on different tests each time (History `DeadlineReach`, Memory `DeadlineClockTests`, RAG search tests). **Root cause (read from the logs
2026-12-17):** the container starts lazily inside the first real-server tests (`AtlasLocalFixture.EnsureStartedAsync()` from a test's `InitializeAsync`) and xUnit's per-test `Timeout` includes `InitializeAsync`, so a test with a 30 s or 60 s timeout that runs first
in a process is charged the whole cold start (image pull plus start: about 60 s on GitHub, about 46 s on Evergreen; about 3 minutes on a laptop with an image it had never pulled). Evidence: Evergreen's #81 failure message ("timed out after 30000 ms" while the fixture printed
"Atlas Local: ..." at 46.7 s); GitHub #79/#80 (test processes started 09:29:20, container lines at 09:30:18 to :24, the 60 s timeouts fired at 09:30:20); and a local reproduction with an image that was not pulled (both `DeadlineClockTests` failed with 30 s timeouts
during the pull; with the container started before the tests they passed in milliseconds). Class order is random and many classes start at once, so each run fails a different one to three tests. I first read the pattern as CPU starvation of the host (three frameworks, three containers):
contention is real (R-073) but it was not the cause of these failures.

**Changes:** (1) L-078: CI runs the integration tests on `net11.0` only (halves the load; the weekly matrix covers `net10.0` and `net8.0`); (2) L-079: with `AF_TEST_PREWARM_ATLAS=1` (set by the CI integration phases) the assembly fixture starts the container before any test runs, bounded at 5 minutes,
and every container start warms `mongot` with a throwaway vector index (`AF_TEST_WARMUP_ATLAS=0` opts out), as the EF Core provider's test fixtures do. **Measured:** the first vector index on a cold `mongot` took about 7.6 s to be queryable against 1.7 to 2.2 s for the next ones (0.5 CPU container, idle);
RAM-backed data directories (`tmpfs`, which the EF Core provider uses) did not help on this machine (`fsync` averaged 287 ms with it against 234 ms without) and are not adopted. **Cost:** the integration tests no longer run on `net8.0` and `net10.0` on every PR (weekly instead); a failed start now fails the whole run from the assembly
fixture. **Open:** whether CI is green is only provable on CI; Evergreen's `#77` to `#80` failures were read for #79, #80 and #81 only; the unexplained one-off stalls seen earlier (#78 Evergreen, 30 s group) may have been the same cause.

**Resolved (L-079), checked 2026-12-27:** Atlas Local starts before the first test.

### R-075: Memory has no hook to skip or reshape what it stores

**Severity:** minor

Memory stores every eligible message verbatim. Upstream #62 (ABX-104) proposed a `BeforeStore` callback (skip or transform a message) and a `MaxContentLength` limit; the 2026-12-17 assessment found problems: a transformed message is not re-checked for eligibility (a transform that returns a `tool`-role message stores a document that makes every later recall hitting it throw `MongoDBMappingException`), a transform that drops `MessageId` or is not deterministic breaks retry idempotency (R-031), and `MaxContentLength` makes one long message fail the whole turn's batch (silently under fail-open) and counts characters, the wrong unit for an embedding limit. MAF's base store filters (which we do not expose) already cover the "skip" half. **Open:** expose the MAF base store filters, a corrected `BeforeStore` (eligibility re-checked, `MessageId` preserved, determinism documented), or both. With R-030.

**Partly resolved 2026-12-23 (R-085, L-100):** the base class's filters are options now. Reshaping a message before it is stored is still open.

**Resolved 2026-12-28 (L-173, L-174, ADR 0035):** the storage filters can reshape, so no hook was added; `MaxMessageLength` skips a long message and keeps the rest of the turn.

### R-076: Memory cannot list content or delete by source message or time window

**Severity:** minor

Upstream #62 proposed `ListEntriesAsync` (content inside the requested scope) and `DeleteByOriginAsync` (session, user, message id and time bounds). Assessed 2026-12-17: not taken as written. `ListEntriesAsync` has no projection (every page carries embeddings) and an application-only scope would return every user's content; `DeleteByOriginAsync` rejects an empty filter but `CreatedTo = MaxValue` with an application-only scope deletes a whole application, origin ids are trimmed while scope ids are not, sub-millisecond bounds are truncated, and a store in flight can re-insert after the delete. What is genuinely new is delete by source message id and by time window. **Open, after R-037 settles the scope vocabulary:** whether Memory should offer content export or origin deletion at all, and if so narrow methods with a minimum scope, a projection, millisecond-normalised bounds and documented race semantics; Python parity or an ADR 0009 exception.

**From the customer support app (2026-12-23):** a customer should be able to see and delete what is remembered about them. Deleting works (`DeleteByIdAsync`, `ClearUserAsync`); `ListAsync` returns no text, so there is nothing to show them.

**Resolved 2026-12-28 (L-173, L-174, ADR 0035):** `ListAsync` returns text and message id, `ClearAsync` takes time bounds and `DeleteByMessageIdAsync` deletes by message, both only within a narrow scope.

### R-077: Memory's store catches only MongoException

**Severity:** minor

`StoreCoreInnerAsync` (`Memory/MongoDBMemoryProvider.cs`) catches only `MongoException`, so a `FormatException` from an oversized document (or any other non-Mongo failure of `InsertManyAsync`) escapes `StoreAIContextAsync`'s fail-open catches and never calls `FinishRetryAttempt`, leaving the retry attempt in flight. Low severity: a real embedder normally rejects text that large first. Found by the upstream #62 assessment (2026-12-17).

**Worse than logged (2026-12-23):** the driver reports an unreachable server as `TimeoutException`, which is no `MongoException`, so an outage failed the agent run in Memory (recall and store) and in RAG (every search mode), where ADR 0010 promises to go on without context.

**Resolved 2026-12-23 (L-096)** for searching, storing, listing and deleting. Index management and the RAG `Validate*` methods still let the driver's `TimeoutException` through (read in the code, not reproduced): see R-083.

### R-078: The model sees neither a RAG source's name nor its URL

**Severity:** minor

RAG context is one `User` message whose text holds the chunk text; the source name and URL are only in annotations, which chat clients may not send (not checked for the OpenAI adapter). Upstream #59 (ABX-125) printed them as plain text with `---`/`Source:` markers, which a malicious chunk can forge, and repeated each chunk as a `Snippet`, so it was not taken. **Open:** model-visible, non-forgeable attribution, one text part per chunk. With R-035 and after R-068 (URL scheme allow-list).

**Resolved 2026-12-24 (L-105):** the source and URL are in the text, one JSON object per passage. Checked: both OpenAI clients send only the text. One text per search, not a part per chunk: `TextSearchProvider` takes a string.

### R-079: Atlas automated embedding (upstream #58) is not adopted yet

**Severity:** question

Upstream #58 adds Atlas `autoEmbed` vector indexes and text queries for Memory and RAG. Assessed 2026-12-17: a legitimate feature, take later with rework. The feature commit complies with ADR 0006 (no provisioning from provider hooks), but the PR head merges upstream's #56 `AutoCreateIndexes` (reverted in #49), which with an `autoEmbed` index would start a billed Voyage embedding of a whole collection from a provider hook; it adds 8 public constructors (R-040), does not compile on `net472` (`IReadOnlySet`, `Enumerable.Order`), has public model and dimension allowlists that will go stale, edits `docs/spec/` for a .NET-only change, and its tests depend on the removed doubles. **It becomes a take when:** #49 is merged, the API shape is decided with R-040 (an option or embedding-source type, not a constructor family), an experiment shows whether Atlas Local accepts an `autoEmbed` definition without a Voyage key, `net472`, definition equality and allowlist problems are fixed, the docs are corrected (data egress and billing, eventual consistency, the Atlas policy that can disable the feature), and a key-gated test path is decided (an approved CI environment holding a Voyage key, or the real-Atlas job). **User decisions open:** whether automated embedding is in scope for the first release (the original spec excluded it; .NET-only versus Python needs an ADR 0009 rationale), and whether to write a short ADR on the data-egress and billing decision. The upstream PR is closed with a pointer to this item; its diff stays on GitHub.

**Resolved 2026-12-28 (L-184, L-185, ADR 0037):** an option, `AutoEmbedModel`, on Memory and the retriever. Upstream's code is not used. Open: a run on real
Atlas with the real service.

### R-080: Every History clear scanned the collection for legacy reservations

**Severity:** minor

The clear transaction ran `DeleteMany({scope, _kind: "reservation"})` for documents written by pre-L-038 builds. All History indexes are partial on `_kind: "message"`, so it was a collection scan inside the transaction on every clear (90 documents examined for a 6-document session; 10,090 against 10,006 on the batched path), and our explain test only covered the message delete. **Resolved 2026-12-17 (L-083, decision 4: the package is unreleased, precedent L-042(3)):** the cleanup is removed; leftover reservations stay (every read and index ignores them), and a new explain test covers every command a clear sends. Found by the upstream #59 assessment. The write-only `RetryAttemptState.Token` (kept for a rollback to the reservation-based build, L-042(4)) was dropped too on 2026-12-18 (L-085).

## Build, CI and release

### R-004: Strong-name the assembly

**Severity:** major

Needed if R-003 adds a .NET Framework target. All dependencies are strong-named.

**Resolved (L-008), checked 2026-12-27:** signed with the driver's key.

### R-006: Use Directory.Build.props and central package management

**Severity:** minor

**Resolved (L-013), checked 2026-12-27:** both are in place.

### R-007: Add global.json

**Severity:** minor

**Resolved (L-012), checked 2026-12-27:** `dotnet/global.json` exists.

### R-008: Use the .NET README as the package readme

**Severity:** minor

The package uses the repo-root README, which opens with Python install instructions.

**Resolved (L-028), checked 2026-12-27:** the package ships `dotnet/README.md`.

### R-009: Fix package metadata

**Severity:** minor

`Authors` is `mongo`, `Copyright` names an individual, and the URLs point at `mongo/...`.

**Resolved (L-028, L-143), checked 2026-12-27:** authors, copyright and URLs are MongoDB's.

### R-010: Release tooling is far beyond normal

**Severity:** question

43 PowerShell scripts and 6 workflows for one package.

**Resolved (L-019, L-020), checked 2026-12-27:** Evergreen scripts replaced the PowerShell release tooling.

### R-011: Should the package be split?

**Severity:** question

Users who only want Chat History still get `Microsoft.Agents.AI.Workflows` and `Microsoft.Extensions.AI.Evaluation`.

**Not doing (L-132):** one package.

### R-013: Remove SDK defaults and long csproj comments

**Severity:** nit

**Resolved (L-028), checked 2026-12-27:** the project files were cleaned up.

## Documentation and ADRs

_Not yet reviewed._

### R-114: Parts of the documentation are stale or wrong

**Severity:** minor

The README says Python has no Session Store and no Checkpoint Store; it has both. It says agents inside a workflow can't be given an identity, just after saying how (L-134). It says RAG does not create its indexes and names a `Validate*` method that is not public. The threat model names `ClearUserAsync` and checkpoint page tokens, both gone, and lists too few pipeline stages. The least-privilege table omits `listSearchIndexes` for Memory. Some XML docs name internal exception types.

**Resolved 2026-12-27 (L-153).**

### R-115: Small API questions to settle before release

**Severity:** question

Session `ListAsync` takes two loose strings; `DeleteByIdAsync` returns a count of at most one; checkpoint fields are named `doc_type` and `sequence_value` where History says `_kind` and `sequence`; a failed operation is logged twice; History has no reducer; the checkpoint store cannot keep only the latest checkpoints; History and checkpoint loads follow the application's read preference.

**Resolved 2026-12-27 (L-157):** `DeleteByIdAsync` returns `bool`; checkpoint fields are `_kind` and `sequence`; a failure is logged once. Declined: an owner type for session `ListAsync`, a History reducer (limit the conversation in the chat client), keeping only the latest checkpoints (`Retention`, or delete a session's), and pinning the read preference of loads (it is the application's to set).

## Upstream issues

Problems in dependencies that we work around or document but can't fix here, to raise with the owning project. IDs
are `U-001`, `U-002`, ... (never reused). Same severities as above; a title and a line or two. None is filed yet.

| ID | Title | Project | Severity |
| --- | --- | --- | --- |
| [U-001](#u-001-in-memory-chat-history-stores-context-provider-messages) | In-memory chat history stores context-provider messages | Agent Framework | major |
| [U-002](#u-002-chatmessagetext-joins-text-parts-with-no-separator) | `ChatMessage.Text` joins text parts with no separator | Microsoft.Extensions.AI | question |
| [U-003](#u-003-nuget-restore-breaks-under-a-symlinked-path) | NuGet restore breaks under a symlinked path | NuGet / .NET SDK | question |

### U-001: In-memory chat history stores context-provider messages

**Severity:** major

`ChatHistoryProvider`'s default store filter only drops `ChatHistory`-sourced messages, so the `InMemoryChatHistoryProvider`
a `ChatClientAgent` creates by default stores `AIContextProvider` output (RAG chunks, memories) and replays it beside a
fresh injection from turn 2. Reproduced on 1.28.0; our workaround is an external-only store filter (L-032).

### U-002: `ChatMessage.Text` joins text parts with no separator

**Severity:** question

Two `TextContent` parts give `"...blue.Blue is..."`. May be intended; worth asking, since `TextSearchProvider` avoids it by
formatting one string.

### U-003: NuGet restore breaks under a symlinked path

**Severity:** question

On macOS a repo copy under `/tmp` (a symlink to `/private/tmp`) loses the test project's project-reference graph, so only
18 of 793 tests were discoverable; `/private/tmp` works. Hit by two reviewers; not yet reduced to a minimal repro.

## Appendix: .NET assembly dependencies

The package ships one assembly, `MongoDB.AgentFramework.dll`. The top group shows its classes, and every other box
is a NuGet dependency. Labels say what each class uses. The runtime call flow is in the next appendix.

```mermaid
flowchart TB
  subgraph Pkg["Classes in MongoDB.AgentFramework.dll (the only assembly this repo ships)"]
    direction LR
    Hist["MongoDBChatHistoryProvider"]
    Mem["MongoDBMemoryProvider"]
    RagCtx["TextSearchProvider (framework)"]
    Rag["MongoDBRAGProvider"]
    Sess["MongoDBAgentSessionStore"]
    Ckpt["MongoDBCheckpointStore"]
    Idx["Index managers"]
    RagCtx -->|"wraps"| Rag
  end

  subgraph MAF["Microsoft Agent Framework"]
    Wf["Microsoft.Agents.AI.Workflows"]
    AI["Microsoft.Agents.AI"]
    Abs["Microsoft.Agents.AI.Abstractions"]
  end

  MEAI["Microsoft.Extensions.AI.Abstractions"]
  Log["Microsoft.Extensions.Logging.Abstractions"]
  Drv["MongoDB.Driver"]
  Bson["MongoDB.Bson"]

  Hist -->|"base class ChatHistoryProvider"| Abs
  Mem -->|"base class AIContextProvider"| Abs
  RagCtx -->|"base class AIContextProvider"| Abs
  Sess -->|"AIAgent session serialization, version check"| Abs
  Ckpt -->|"base class JsonCheckpointStore, version check"| Wf

  Mem -->|"IEmbeddingGenerator"| MEAI
  Rag -->|"IEmbeddingGenerator"| MEAI
  Pkg -->|"ChatMessage, AIContext"| MEAI
  Pkg -->|"ILogger"| Log
  Pkg -->|"all data access"| Drv
  Idx -->|"search index APIs"| Drv
  Pkg -->|"BsonDocument"| Bson

  Wf --> AI --> Abs --> MEAI
  Drv --> Bson
```

## Appendix: architecture by area

### Chat History

```mermaid
sequenceDiagram
  participant MAF as MAF agent run
  participant H as MongoDBChatHistoryProvider
  participant DB as MongoDB collection

  Note over H: One instance per session. Scope and SessionId come from options, not from AgentSession.
  MAF->>H: ProvideChatHistoryAsync, before the model call
  H->>DB: find messages in scope, sort by sequence descending, limit MaxMessages
  DB-->>H: newest messages
  H-->>MAF: messages in chronological order
  MAF->>H: StoreChatHistoryAsync, after the model call, with request and response messages
  H->>DB: find each message by scoped _id, and stop if all exist
  H->>DB: findOneAndUpdate on the counter document, $inc sequence to reserve a block
  H->>DB: insert reservation document
  H->>DB: insertOne for each new message
  H->>DB: delete reservation document
  Note over H,DB: Nothing is kept in the session. A message with an id is stored once. Errors are thrown, not swallowed.
```

### Memory

```mermaid
sequenceDiagram
  participant MAF as MAF agent run
  participant M as MongoDBMemoryProvider
  participant E as IEmbeddingGenerator
  participant DB as MongoDB collection

  MAF->>M: ProvideAIContextAsync, before the model call
  M->>M: stateFactory(session) gives the search scope
  M->>E: embed the joined message text
  M->>DB: $vectorSearch with the scope filter, limit MaxResults
  DB-->>M: memories with scores
  M-->>MAF: AIContext with recalled messages and ContextPrompt
  MAF->>M: StoreAIContextAsync, after the model call
  M->>M: keep user, assistant and system messages that are not recalled memories
  M->>E: embed them in one batch
  M->>DB: insertMany, unordered, where duplicate keys count as success
  Note over M: Recall and store both fail open by default. They log a warning and continue.
```

### RAG

```mermaid
sequenceDiagram
  participant MAF as MAF agent run
  participant C as TextSearchProvider (framework)
  participant R as MongoDBRAGProvider
  participant E as IEmbeddingGenerator
  participant DB as MongoDB collection

  MAF->>C: ProvideAIContextAsync, before the model call
  C->>C: join the last three user messages and the question
  C->>R: SearchAsync(query)
  opt Hybrid mode, cached for 30s
    R->>DB: buildInfo and $listSearchIndexes to check server version and both indexes
  end
  opt Vector or hybrid mode
    R->>E: embed the query
  end
  R->>DB: aggregate with $vectorSearch, $search or $rankFusion, plus MandatoryFilter
  DB-->>R: chunks with scores
  R-->>C: MongoDBRAGResult list
  C-->>MAF: one user message, a line of JSON per passage
  Note over C: Logs any error and goes on without passages. As a tool, reports it to the model, and throws after a few in a row.
  Note over R: Apps can also call SearchAsync directly. It always throws on failure.
```

### Session Store

```mermaid
sequenceDiagram
  participant App
  participant S as MongoDBAgentSessionStore
  participant A as AIAgent
  participant DB as MongoDB collection

  Note over S: MAF's web hosts call GetOrCreateSessionAsync and SaveSessionAsync, which use the same paths.
  App->>S: CreateAsync or SetAsync with agent and session
  S->>A: SerializeSessionAsync(session)
  A-->>S: JSON
  S->>DB: insertOne for create, or findOneAndUpdate with optional version check for set
  App->>S: GetAsync with agent and session id
  S->>DB: find by scoped _id
  S->>A: DeserializeSessionAsync(JSON)
  A-->>S: AgentSession
  S-->>App: MongoDBAgentSessionRecord
```

### Workflow Checkpoint Store

```mermaid
sequenceDiagram
  participant W as MAF workflow runtime
  participant K as MongoDBCheckpointStore
  participant DB as MongoDB collection

  Note over K: The constructor rejects Microsoft.Agents.AI.Workflows outside 1.13 to 1.16.
  W->>K: CreateCheckpointAsync while the workflow runs
  K->>DB: transaction with $inc on the sequence counter and insertOne of the checkpoint
  K-->>W: CheckpointInfo
  W->>K: RetrieveIndexAsync when resuming
  K->>DB: find checkpoints in sequence order, pages of 1000
  K-->>W: CheckpointInfo list
  W->>K: RetrieveCheckpointAsync when resuming
  K->>DB: find by scoped _id
  K-->>W: checkpoint JSON
  Note over K,DB: Transactions need a replica set or sharded cluster.
```

### Index management

```mermaid
flowchart LR
  subgraph Provision["Provisioning: explicit, at deploy or startup, needs index-management privileges"]
    Set["EnsureIndexesAsync on every store, the Memory provider and the retriever"]
  end

  subgraph Runtime["Runtime: read-only checks"]
    Val["ValidateIndexesAsync, explicit calls only"]
    Hyb["RAG hybrid search, checked before each search, cached for 30s"]
  end

  VS["Vector search indexes"]
  TS["Atlas Search index"]
  BT["Regular indexes: unique scope keys, TTL on expires_at"]

  Set -->|"create what is missing, then poll $listSearchIndexes until READY"| VS
  Set --> TS
  Set -->|"createIndexes"| BT
  Val -->|"$listSearchIndexes or listIndexes, then compare definitions"| VS
  Val --> TS
  Val --> BT
  Hyb --> VS
  Hyb --> TS
```
