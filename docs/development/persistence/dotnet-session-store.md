# .NET Session Store implementation

> **Dated (2026-12-02):** this page describes the Agent Framework 1.13.0 floor, the `[1.13.0, 1.17.0)` range
> and the runtime version gate. Floors are now minimum-only on 1.29.0 and the gate was removed (L-021 to L-023 in
> the [decision log](../../worklog.md); [`dotnet/AGENTS.md`](../../../dotnet/AGENTS.md)). Kept as background.

This guide describes implementation-map slice 16. The normative requirements
are [Session Store](../../spec/features/persistence.md) and
[interfaces](../../spec/interfaces.md). ADRs
[0009](../../decisions/0009-enforce-behavioral-not-physical-parity.md),
[0012](../../decisions/0012-include-session-and-checkpoint-stores.md), and
[0018](../../decisions/0018-version-gate-persistence-contracts.md) record
rationale without overriding those specifications.
[dotnet-contract-research.md](dotnet-contract-research.md) records the
primary-source verification behind the design decision summarized here.

## The framework's contract

`MongoDBAgentSessionStore` derives from Agent Framework's `AgentSessionStore` (R-045, L-106,
[ADR 0022](../../decisions/0022-be-the-frameworks-session-store.md)). `MongoDBAgentSessionStore.Framework.cs` implements that
contract over the store's own methods, so both work on the same documents:

- **`GetSessionAsync`** is `GetAsync`, except that the session keeps the conversation id it was stored with when that
  identity is the same user's and tenant's.
- **`GetOrCreateSessionAsync`** sets the identity on a new session. Nothing is stored until it is saved.
- **`SaveSessionAsync`** updates the stored session if it still comes from the save that this session object was loaded
  from, and creates it when the session was new or has expired since. Every save, through any method, writes a random
  `save_id`, which is what is compared: a version starts again when a session is deleted and created again. An attempt's id
  is remembered before the write, so when its reply is lost the next save accepts what it stored. The ids are kept in a
  table beside the session object, not in its state. A session that the store did not hand out, or that is saved under
  another key, is stored without a check. When the stored session holds exactly what the save would write (the serialized
  session, and an expiry that fits), the save succeeds, writes nothing and takes the stored save's id as its own (L-139).
- **`DeleteSessionAsync`** is `DeleteAsync` without a version.

A key becomes an identity in `IdentityOf`: the partition `isolation` is the user, `agentId` must be the store's `AgentId`, and
any other partition is refused. `MapSessionKey` replaces this. [dotnet-contract-research.md](dotnet-contract-research.md) is
about versions of the framework that had no such contract.

## Public surface

`MongoDBAgentSessionStore` in
`dotnet/src/MongoDB.AgentFramework/Persistence/MongoDBAgentSessionStore.cs` is
a `sealed class : AgentSessionStore`. The APIs of its own are `GetAsync`,
`CreateAsync`, `SetAsync`, `DeleteAsync`, `ListAsync`, `EnsureIndexesAsync`, and
`ValidateIndexesAsync`. `MongoDBAgentSessionStoreOptions` fixes the application
and agent, plus optional default TTL (`Retention`) and retrieval/persistence deadlines. The
session, user (optional) and tenant (optional) are a `MongoDBSessionIdentity`
that every call takes, so one store serves every user
([ADR 0019](../../decisions/0019-take-identity-from-the-session.md)). A session
the store returns has the caller's identity set, replacing any stored one, so
whoever wrote the stored session cannot choose whose data a run reads. The
session passed in is not changed. `GetAsync`, `CreateAsync`, and `SetAsync` require the originating
`AIAgent` instance because `AgentSession`'s JSON shape is agent-defined;
`DeleteAsync` and `ListAsync` do not, because they never deserialize session
content.

The constructor takes an `IMongoDatabase`, the options and an optional
`ILoggerFactory`; `CollectionName` is an option
([ADR 0024](../../decisions/0024-create-everything-from-a-database-and-own-nothing.md)).
Nothing is disposable.
Construction neither contacts MongoDB nor creates indexes. All APIs
pass `CancellationToken` to the driver. Operation deadlines, one minute by default, raise
`MongoDBTimeoutException`; caller cancellation remains cancellation. Driver
failures preserve their cause in stable retrieval, persistence, or
concurrency errors.

## Lifecycle and data flow

Every session is stored as exactly one document: there is no message log or
event stream, only the latest authorized snapshot and its version. The agent
turns a session into JSON and back (`AIAgent.SerializeSessionAsync` and
`DeserializeSessionAsync`).

- **Logical expiry.** The TTL index deletes an expired session some time after
  its `expires_at`, so an expired document can still be stored. `GetAsync`,
  `ListAsync`, `CreateAsync` and `SetAsync` with an `expectedVersion` treat
  such a session as absent (`expires_at` at or before the store's clock
  "now"; a null `expires_at` never expires); `SetAsync` without an expected
  version and `DeleteAsync` are unchanged and still act on the stored
  document. The consequences are below. Callers of those reads never see an
  expired session (a record returned by `CreateAsync`/`SetAsync` for an
  `expiresAt` already in the past is the exception: it is returned, and then
  hidden from the next read). The stored document stays until the TTL index
  removes it. Expiry is judged by each process's own clock, unlike the TTL
  index, which uses the server's: a process whose clock runs fast can see a
  live session as expired and replace it on `CreateAsync`.
- **`GetAsync`** returns `null` for a logically expired session (telemetry
  reports it as empty, like an absent one). A session of another
  `schema_version` throws, as described below, whether or not it has expired.
- **Versions.** A `Version` is an opaque token of the document's version number and the `save_id` of the save that wrote
  it. The number starts again when a session is deleted and created again; the token is never repeated, so a holder of an
  old one cannot update or delete the new session (R-089). `expectedVersion` takes only such a token. The version
  numbers below are the stored field.
- **`CreateAsync`** inserts a new document at version `1`. If a compatible,
  logically expired document is in the way, it is replaced in one atomic
  `replaceOne` that is a compare-and-swap on the document read (its version,
  and that it is still expired). The new session's version is the expired
  one's plus one, so versions stay monotonic and a holder of the old version
  cannot update or delete the new session. If the TTL index deletes the
  document between the read and the swap, the insert is retried (a few
  attempts at most). When the new document is not itself already expired, of
  several racing creators exactly one replaces it and the others follow the
  rules below against the new document. Otherwise a duplicate-key
  race is resolved by content-equality: the already-stored document's payload
  content must always match what this call intended to write. The expiry
  comparison then depends on how this call's effective expiry was derived:
  - If the caller passed an explicit `expiresAt`, it must match the stored
    `expires_at` exactly (millisecond-normalized) -- identical content with a
    *different* explicit intended expiry is a genuine conflict, not a retry,
    and throws.
  - If the caller passed no `expiresAt` and `Retention` is configured,
    the effective expiry is computed fresh from "now" on every call, so a
    retry's freshly recomputed default will almost never equal the originally
    persisted timestamp exactly. The call instead converges whenever the
    stored document already has a still-future `expires_at` (consistent with
    default-expiration semantics) *without extending it* -- the retry returns
    the original result and its original expiry unchanged. A stored document
    with no expiry, or one whose expiry has already passed, is not a
    compatible convergence target and throws instead.

  If the colliding document has another `schema_version`, the call throws, as
  described below, and never compares content. Otherwise a real content
  conflict throws `MongoDBConcurrencyException` -- a real conflict is never
  silently overwritten or silently discarded.
- **`SetAsync`** with `expectedVersion: null` unconditionally creates or
  replaces (an upsert): there is no compare-and-swap, and no prior read is
  required -- every successful call always writes a freshly computed expiry.
  It also replaces a session of another `schema_version`. When another writer
  inserts the session at the same moment, the call tries again, three times at
  most, and then throws `MongoDBConcurrencyException`.
  With a non-null `expectedVersion`, it performs an atomic compare-and-swap
  (`FindOneAndUpdateAsync` filtered on the exact stored version *and* the
  current `schema_version`) that increments the version by
  exactly one on success (and, on that success path, always applies a freshly
  computed expiry, since an intentional content change is not a retry). If the
  filter does not match because a *prior, already-applied* attempt already
  produced that exact version and content, the call converges rather than
  conflicting (retry idempotency without last-write-wins), using the same
  explicit-exact-match versus default-derived-still-future-and-not-extended
  expiry rule as `CreateAsync` above. If the stored session has another
  `schema_version`, the call throws that, as described below, instead of a
  compare-and-swap conflict. If the stored
  document differs in version or content from what this call expected, it
  throws `MongoDBConcurrencyException`. With an `expectedVersion`, a logically
  expired session is not found: the call throws the same "no session exists"
  `MongoDBConcurrencyException` as for a missing session and never revives the
  expired one. `expectedVersion: null` is unchanged: it rewrites whatever is
  stored, expired or not.
- **`DeleteAsync`** without `expectedVersion` is an idempotent no-op
  (`false`) when nothing matches. It deletes a session of any
  `schema_version`. With `expectedVersion`, a version mismatch
  throws `MongoDBConcurrencyException` rather than silently deleting (or
  silently not deleting) the wrong version. It deletes a logically expired
  document like any other, so erasure does not depend on the TTL index.
- **`ListAsync`** lists one user's sessions, the most recently saved first
  (`updated_at`, then `session_id`, both descending). A null user or tenant
  lists the sessions stored without one, never everyone's. It returns
  metadata-only summaries (the session itself is not read from the server)
  with an opaque continuation token that holds the last session's
  `updated_at` and id. A session saved while a caller pages moves to the
  front, so the remaining pages may miss it. A call returns at most 10,000
  items (50 by default) and excludes
  any session whose `expires_at` has already passed (logically expired even
  if the TTL index has not yet physically reaped it).

A session of another `schema_version` is not read. `GetAsync`, `CreateAsync`
and `SetAsync` with an expected version throw `MongoDBMappingException`, which
names both versions, and change nothing; `ListAsync`, `DeleteAsync` and
`SetAsync` without an expected version work on any version, so that all of a
user's sessions can be found and deleted.
See [the rule](../../decisions/0023-give-stored-ids-and-versions-one-rule.md)
and [what to do](dotnet-session-store-migration.md). This is neither "not
found" nor a compare-and-swap conflict; callers must not conflate the three.

`session_id` is treated as opaque and is never trimmed: `RequireText` still
rejects `null`/empty/whitespace-only values (there is no such thing as a
"session" with no id at all), but any other value -- including one with
leading or trailing whitespace -- is preserved exactly as given and forms a
distinct, independently reachable session identity. (Tenant, application,
agent and user are trimmed; only `session_id` is exempt.)

The complete framework-serialized session JSON is stored as a document that
can be read and queried, or as its JSON text when a document could not give
the same JSON back or would not fit. The rules are Chat History's: see
[Chat History](../history/dotnet-history.md) (R-052, L-104). The store gives
no meaning to individual fields inside that payload; unknown or future
`AgentSessionStateBag` entries -- including numeric literals beyond `double`
precision and decimals with trailing zeros -- survive a round trip exactly.
Whitespace and the choice of escapes in the JSON are not kept.

## Schema and indexes

Representative document:

```json
{
  "_id": "scoped SHA-256 identity hash",
  "schema_version": 2,
  "scope_discriminator": "canonical SHA-256 discriminator",
  "tenant_id": null,
  "application_id": "app",
  "agent_id": "agent",
  "user_id": "optional, null when absent",
  "session_id": "session-42",
  "version": 3,
  "save_id": "a new random id for every save",
  "created_at": "UTC BSON date",
  "updated_at": "UTC BSON date",
  "expires_at": "optional UTC BSON date",
  "session": { "the agent's own session JSON": "as a document, or a string of JSON text" }
}
```

`EnsureIndexesAsync` explicitly creates three regular indexes only: a unique
`session_scope_lookup` index on `scope_discriminator` + `session_id`, a
`session_recent` index on `scope_discriminator` + `updated_at` + `session_id`, and a
partial-filtered `session_expiration_ttl` TTL index on `expires_at`
(`expireAfter = TimeSpan.Zero`, filtered to documents where `expires_at` is a
BSON date so undated sessions never expire). `ValidateIndexesAsync` checks
exact key order, unique flags, partial filters, and TTL expiry without
mutating MongoDB. `ListAsync` filters on `scope_discriminator` first, so it
reads `session_recent` backwards and examines only the listed sessions instead of
scanning the collection (L-082). Runtime privileges are find, insert, update, and scoped
delete; provisioning additionally needs index-management privileges.

The .NET payload is not claimed physically interoperable with Python; Session
Store parity there is tracked separately in the
[implementation map](../../spec/implementation-map.md). Observable behavior
(authorization scoping, optimistic concurrency semantics, TTL) is the shared
contract, not the on-disk `session` payload shape, which is inherently
.NET-`AIAgent`-defined.

### Document size

`CreateAsync` and `SetAsync` measure the document that will be stored (serialized bytes, including the identity hash, the scope fields
and the payload) before any server call, and reject one over MongoDB's 16 MiB limit with `MongoDBPersistenceException`, leaving the
stored session unchanged (R-049, L-081). The message names the size and the limit, never the content. The driver rejects an oversized
insert itself, but it never rejects an oversized update: the server refuses the resulting document, and refuses a command over about
32 MiB, which is why `SetAsync` checks first.

### Attachments

With `MongoDBAgentSessionStoreOptions.Attachments`, large base64 data URIs leave the session as they leave a
[History message](../history/dotnet-history.md#attachments), and the document gets `schema_version` 3, `attachments` and
`content_sha256` ([ADR 0036](../../decisions/0036-keep-large-attachments-apart-from-their-messages.md)).
The field is absent without files, and the version stays as it was. Whether a document has files is read from its version,
not from the field: an older build that replaces a session sets its own version and leaves the field.

- `content_sha256` is the hash of the whole session's normalized JSON. A retried save is compared by it, whichever files each
  attempt took out.
- Files are stored first. When it is certain that the session was not stored (a conflict, equal content already there),
  the save deletes its own files. When the write was sent and got no answer, they stay for
  `DeleteUnreferencedAttachmentsAsync`.
- With a store, `SetAsync` asks for the document as it was before, without its content, to learn which files it replaced, and
  deletes them. If that fails it is logged and the save succeeds. `DeleteAsync` deletes the session first, then its files,
  because one that another version still holds must keep them; it reports a file it could not delete.
- With a store, writes and deletes of sessions wait for a majority whatever the database is set to: a failover that undid one
  would bring back a session whose files are deleted.
- A load that finds a file missing, or fails while it reads one, reads the session again from the primary, because a save may have replaced it meanwhile. Only
  when the same version still lists a missing file does a note take its place.

## Verification and operations

Offline public-seam tests under
`dotnet/tests/MongoDB.AgentFramework.Tests/Persistence` cover
lossless round-trips (including numeric literals beyond `double` precision
and trailing-zero decimals), tenant/user isolation, create duplicate-key
convergence versus real conflict, unconditional upsert versus
compare-and-swap semantics, CAS retry convergence versus real staleness
(including expiry-aware convergence: an explicit intended expiry must match
exactly, while a default-derived expiry converges on the persisted,
still-future expiration without extending it, proven with an injectable fake
clock across simulated elapsed time so a retry's freshly recomputed default
cannot spuriously conflict; an intentional content change still gets a freshly
computed default expiry), idempotent and version-checked deletion,
default/explicit/absent TTL, list pagination/ordering/expiration filtering,
schema/framework version rejection on both read and every mutation path
(proving no mutation occurs and that the failure is distinguishable from a
not-found result or a CAS conflict), opaque non-trimmed `session_id` handling
(whitespace-only rejection; leading/trailing-space distinctness), cancellation propagation, invalid
version-token rejection, and index provisioning/validation. The
credential-gated `integration-persistence` test uses an
`af_persistence_dotnet_test_` collection and targeted `finally` cleanup, and
additionally proves default-expiration `CreateAsync`/CAS `SetAsync` retry
convergence after a real elapsed delay without extending the persisted
expiry.

Run:

```powershell
dotnet test dotnet\MongoDB.AgentFramework.slnx
dotnet run --project dotnet\samples\SessionPersistenceQuickstart\SessionPersistenceQuickstart.csproj
```

The sample requires `MONGODB_URI` and `MONGODB_DATABASE`; optional Session
Store variables are documented in `dotnet/README.md`. Logs and exceptions do
not expose session content, connection strings, or scope values. MongoDB TLS,
network controls, encryption at rest, and least privilege remain deployment
responsibilities.
