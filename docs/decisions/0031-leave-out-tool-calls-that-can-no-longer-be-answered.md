---
status: proposed
contact: ajcvickers
date: 2026-12-27
deciders: [ajcvickers]
consulted: []
informed: [Contributors]
---

# Leave out tool calls that can no longer be answered

Applies to the .NET package. Changes one point of [ADR 0023](0023-give-stored-ids-and-versions-one-rule.md): History now
keeps something in the session.

## Context and Problem Statement

A tool that needs approval ends the run with a request. History stores it, but Agent Framework takes an answer only if the
session's state remembers the request, and a host saves the session last. When that save is lost, because another request
saved first, the process stopped or the write failed, every later turn replays a request nobody can answer and throws.
With history saved after each service call, the stored message is the tool call itself, which a model service may refuse
without a result.

## Considered Options

- History leaves out calls that can no longer be answered.
- Document it and report it to the framework.
- Let the save that asked for the approval win a conflict.

## Decision Outcome

Chosen option: "History leaves them out". The second leaves conversations stuck, and the third covers only the conflicts and
silently overwrites the other turn.

- History records, under its own key in the session, the calls it stored that still wait, and forgets them when a result
  arrives. It does not read the framework's own state.
- When it loads history for a run, a request that nothing answers and the session does not remember is left out, and saved
  per service call, so is such a call. The transcript keeps it.
- An answer to a request the session does not remember is ignored by the framework, and History does not store it.
- A call the session still records as waiting can already have a result in the History: two windows, each with the session
  as it was when the question was asked, both answer it and both run the tool. The later save leaves its copy of the call
  and its result out, so the History does not hold one call id twice (added 2026-12-27). Two saves at the very same moment
  can still both be stored. Saved per service call, a turn that brings a waiting call's result reads the History once more.
- Only function calls count. A service that runs a tool itself, such as a hosted MCP tool, takes its answer without the
  session.
- Nothing is left out when `DisableApprovalResponseBinding` is on, because an answer then needs no session, or for an agent
  that is not a `ChatClientAgent`.

### Consequences

- Good, because a lost session save no longer ends a conversation.
- Good, because a turn that asks for no approval leaves the session as it was.
- Neutral: the user has to ask again. An application that lists what waits for an answer has to check the session.
- Bad, because a request stored before this change and still waiting is taken for lost. No release has been made.
- Bad, because the framework's in-memory history needs none of this, so the providers differ in what a model sees.

## Validation

`LostApprovalTests`, against the real framework and Atlas Local, in both saving modes.
