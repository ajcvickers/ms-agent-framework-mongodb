# .NET Workflow Checkpoint Store: stored checkpoints of another version

`MongoDBCheckpointStore` reads only checkpoints whose `schema_version` is its own (`MongoDBCheckpointStore.SchemaVersion`).
Any other is a `MongoDBMappingException` that names both versions. There is no migration, and nothing is guessed or
converted ([ADR 0023](../../decisions/0023-give-stored-ids-and-versions-one-rule.md)). `DeleteCheckpointsAsync` works on any
version.

The version is raised only when older packages could no longer read a checkpoint correctly. A new field does not raise it,
because fields the store does not know are ignored.

## What to do

- **The stored version is higher:** a newer package wrote it. Update this one.
- **It is lower, and the workflow may start again:** delete its checkpoints with `DeleteCheckpointsAsync`.
- **It is lower, and the workflow must be resumed:** load the session's checkpoints with the package version that wrote them,
  and save them with this one to another collection, in ascending `sequence` order and with the same parents. Export the
  documents first.

The payload belongs to the framework. If a new Agent Framework version cannot resume from an old checkpoint, that is the
framework's error and not a `schema_version`.

Before upgrading a deployment with stored checkpoints, look in the changelog for a new `SchemaVersion`, and don't let two
versions write to one collection.
