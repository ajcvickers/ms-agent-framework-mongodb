---
status: proposed
contact: ajcvickers
date: 2026-12-24
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Store payloads as readable documents

Applies to the .NET package: Chat History, the Session Store and the Checkpoint Store.

## Context and Problem Statement

The three stores kept the framework's JSON as BSON Binary, because an earlier version that parsed it into a BSON document changed numbers. Binary was exact, but `mongosh` and Compass show it as base64, and no query can look inside it. Opening the database to see a conversation is one of the first things people do.

How can stored payloads be readable without losing exactness?

## Considered Options

- A BSON document, checked at each save, with JSON text for what a document cannot give back.
- JSON text always, as a string.
- BSON Binary, as before.

## Decision Outcome

Chosen option: "a BSON document, checked at each save", because it is the only one that can be queried and indexed, and the check keeps it exact.

- A whole number becomes an Int32 or Int64. A fraction, or a whole number too large for an Int64, becomes a `Decimal128`, which keeps its digits. Doubles are not used, because .NET Framework and .NET spell some of them differently.
- Each save turns the document back into JSON and compares. Only whitespace and the choice of escapes may differ. If anything else does, the same field holds the JSON text.
- A payload that is not an object is always text, so a string in that field always means JSON text.
- A payload nested more than 64 levels deep is text, because MongoDB stops at 100 including the envelope. So is one that fits the 16 MiB limit only as text.
- A retry is compared with what is stored as JSON, not as BSON, which treats `1.5` and `1.50` as equal.
- Message identity is still a hash of the serializer's bytes.
- One internal helper does this for all three stores.

### Consequences

- Good, because conversations, sessions and checkpoints can be read and queried.
- Good, because text with many escaped characters takes less room, so longer messages fit.
- Bad, because a query on the content misses the few payloads stored as text.
- Bad, because a fraction must be compared with a `Decimal128`: the double `0.1` does not equal the decimal `0.1`.
- Neutral: anyone who can read the collection can read the conversations. That was true of base64 too, but it is now obvious.
- Neutral: the schema versions change, and data from earlier builds is rejected. Nothing has been released.

## Validation

Tests check that numbers, names, order and text read back exactly, that each kind of payload a document cannot hold is stored as text, that stored messages can be queried by content, and that the size limit is exact in both forms.

## More Information

The Python package stores messages and sessions as documents, without the check.
