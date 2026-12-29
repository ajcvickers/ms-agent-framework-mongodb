# .NET Session Store: stored sessions of another version

`MongoDBAgentSessionStore` reads only sessions whose `schema_version` is its own
(`MongoDBAgentSessionStore.SchemaVersion`). Any other is a `MongoDBMappingException` that names both versions. There is no
migration, and nothing is guessed or converted
([ADR 0023](../../decisions/0023-give-stored-ids-and-versions-one-rule.md)).

| | A session of another version |
|---|---|
| `GetAsync`, `CreateAsync`, `SetAsync` with an expected version | throws, and changes nothing |
| `ListAsync` | lists it: the fields it returns are the same in every version |
| `SetAsync` without an expected version | replaces it |
| `DeleteAsync` | deletes it; an expected version still has to match |

The version is raised only when older packages could no longer read a session correctly. A new field does not raise it,
because fields the store does not know are ignored.

## What to do

- **The stored version is higher:** a newer package wrote it. Update this one.
- **It is lower, and the session may go:** delete it with `DeleteAsync`, or save over it with `SetAsync`. The conversation
  itself is in Chat History, which has a version of its own.
- **It is lower, and the session must be kept:** read it with the package version that wrote it, with the same agent, and
  save the `AgentSession` with this one, to another collection or over the old document. Export the document first.

`DeserializeSessionAsync` belongs to the agent. If a new Agent Framework version cannot read an old session's JSON, that is the
framework's error and not a `schema_version`; the same steps help.

Before upgrading a deployment with stored sessions, look in the changelog for a new `SchemaVersion`, and don't let two
versions write to one collection.
