---
status: proposed
contact: ajcvickers
date: 2026-12-28
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Keep large attachments apart from their messages

Applies to the .NET package.

## Context and Problem Statement

Chat History stores a message as one document, which MongoDB limits to 16 MiB. A photo or a video can be larger, and as a
base64 data URI it takes a third more. The save fails after the model has answered and been paid for (ABX-122).

## Decision Outcome

- No GridFS unless it is asked for. `Attachments = new MongoDBGridFSAttachments(database)` on History, or
  `StoreAttachmentsInGridFS()` in DI, turns it on.
- Without it, a run whose request holds more file bytes than a document can is refused before the model is called.
- With it, every base64 data URI over `MaxInlineAttachmentBytes` (1 MiB) is taken out of the message's JSON, at any depth,
  so files in tool results go too. Where each was is kept in an `attachments` field beside the message, never inside it, so
  nothing a user or a model writes passes for a reference. A loaded message is the message that was saved.
- Such a message has `schema_version` 7, so an older build says a newer one wrote it. Others stay 6.
- `MongoDBAttachmentStore` (save, open, delete, list) lets an application keep files in a blob service.
- Each save writes its files under new random keys, before the transaction. Files whose messages are not then stored are
  deleted. A key made from the message and its content, as first planned, would be shared by two saves of one message, and
  one of them failing could delete the other's file.
- When a commit was sent and its outcome is unknown, the files stay.
- A clear deletes a session's files, then its messages, so one that fails can be run again. Files of messages saved while
  it runs are read in its transaction and deleted after it. Each file delete has a deadline of its own.
- A file that is gone is replaced by a text that says so, so that one lost file does not end a conversation.
- `DeleteUnreferencedAttachmentsAsync` deletes files that no message of the collection names and that are over a day old.
  Expired messages and stopped processes leave such files, and a TTL index cannot remove a file's parts.
- The keys of a collection's files start with a random value kept in one document of the collection, so a renamed
  collection keeps its files and one of the same name, here or elsewhere, leaves them alone. Uploads that never finished
  cannot be told apart by collection, so they are removed only after a day.
- A message in which a JSON object repeats a name keeps its files, because a path would not say which value is meant.
- Sessions and checkpoints have it too, off by default and with the same options (2026-12-28). They differ from messages:
  - A session is replaced in place, so a save deletes the files of the session it replaced, and a load that misses a file
    looks whether the session was replaced meanwhile before it puts a note in the file's place.
  - A checkpoint that lost a file is refused. A note in a conversation is harmless; a workflow would go on from a state it
    was never in.
  - Equal files within one document are stored once, for messages too. A workflow's checkpoint has a photo once for each
    agent.
  - Every save has files of its own here as well. Sharing a file between checkpoints that hold the same one would save
    space, but then no save, delete or clean-up could know that a file is not about to be used again.
  - Session writes wait for a majority when files are kept, because the files of a replaced session are deleted for good.
  - Documents with files have `schema_version` 3 (session) and 4 (checkpoint). The others keep theirs.

### Consequences

- Good, because a large attachment is one line of setup and the application and the model see no difference.
- Good, because the message documents stay small.
- Neutral: files count towards `RetrievalTimeout` and `PersistenceTimeout`, and loading a history downloads them all.
- Bad, because an application that keeps files has one more thing to run from time to time.
- Bad, because each checkpoint of a workflow, and each save of a session, stores its files again, as it does its other state.
- Bad, because a copy of a History collection takes the original's files for its own: cleaning up from the copy against a
  store the original still uses deletes them.
- Bad, because only a provider with `Attachments` set deletes files: one without clears the messages and leaves the files
  to the clean-up.

## Validation

`MongoDBChatHistoryAttachmentTests`, `MongoDBChatHistoryAttachmentFaultTests`, `MongoDBAgentSessionStoreAttachmentTests`,
`MongoDBCheckpointStoreAttachmentTests`, `StoredFormatTests` and `RegistrationRealServerTests`.
