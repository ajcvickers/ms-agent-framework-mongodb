# Customer support reference app

A support assistant for a fictional bicycle parts shop, built on Microsoft Agent Framework. Everything the app keeps is in one MongoDB deployment.

| What the app does | How it is stored |
| --- | --- |
| Answers questions from help articles, citing the section | `MongoDBRetriever`, hybrid vector and full-text search, as a tool the model calls (`CreateTextSearchProvider`) |
| Remembers what a customer said in earlier conversations | `MongoDBMemoryProvider`, scoped to the customer |
| Continues a conversation after a restart | `MongoDBChatHistoryProvider` and `MongoDBAgentSessionStore` |
| Shows customers what it remembers about them, and deletes one memory or all of their data | the same stores, asked for one user (`Core/CustomerData.cs`) |
| Pauses a large refund until a manager decides, even days later | a MAF workflow over `MongoDBCheckpointStore` |
| Looks up orders and refunds | ordinary collections in the same database |
| Shows a manager's decision in the customer's open chat | a change stream on the refunds (`Core/RefundFeed.cs`) |

One history provider, one memory provider and one session store serve every customer. The app puts the customer and the conversation on the agent's session, and the providers read them from there.

Where to look:

| File | What it shows |
| --- | --- |
| `Core/CustomerSupportServices.cs` | How each part of the library is registered and configured |
| `Core/SupportAgent.cs` | The agent with its history, memory, search and tools, and a turn from loading the session to saving it |
| `Core/CustomerData.cs` | Listing and deleting what is kept about one customer |
| `Core/RefundWorkflow.cs` | A workflow that pauses in the database and goes on in another process |
| `Core/RefundFeed.cs` | Following changes that any process makes, with one change stream for all open pages |
| `Core/HelpCentre.cs` | Storing the help articles by section, and only those that changed |
| `Core/DatabaseSetup.cs` | Creating the indexes, and embedding everything again for a new model |
| `Core/Shop.cs` | Orders and refunds, with the MongoDB driver alone |

`Web` is the Blazor UI. `AppHost` starts it and the database with Aspire.

## Behind the scenes

Next to the conversation, the chat page shows what the latest turn did: the memories it recalled and how close they were, the tools the model called with their arguments and results, the passages a search found with their scores, and what the turn wrote to each collection. The refunds page shows what a decision wrote.

The panel is in [`BehindTheScenes`](../BehindTheScenes), which other sample apps can use too. Searches come from the library's `MongoDBRunReport`, tool calls from the agent's response, and documents from the MongoDB driver's command events, so nothing in the agent knows about it. It shows people what is stored, so keep it out of a real shop's pages.

Answers are Markdown, and what a model writes cannot be trusted: a text it read may have told it what to write. `Web/Answer.cs` leaves HTML as text and removes images and links, except links to the help centre, because an image's address can carry a customer's words to someone else.

## Help centre

The articles are Markdown files in `Core/HelpCentre`, about a fictional shop. At every start, `HelpCentre.UpdateAsync` stores the ones that are new or changed and deletes those that are gone.

- Each section is a passage of its own, so the model gets the few lines that answer the question, and an answer links to that section.
- A passage starts with the titles of its article and section, because only its text is embedded. "What is not covered" says little by itself.
- Every passage has the version of its article: a hash of its passages and of the embedding model's name and dimensions. An article with the same version is not embedded again.
- An article is replaced in one transaction (`ReplaceSourceAsync`), so it is never half the old one and half the new. The search indexes follow a moment later.
- The app that started last decides what the articles are. When an old and a new version run side by side for a while, start the new one last.
- The search combines vectors, which find what means the same, with words, which find part numbers such as QL-12F.
- Only the best five of each search are combined. With the default of 100, nearly every passage of this small help centre takes part, and one that only shares a word such as "still" with the question can push out the right one.

To see it work, change a number in an article, start the app again and ask about it.

## Your data

The "Your data" page lists what the assistant remembers about the customer, who can delete one line or everything. Deleting everything removes the customer's memories, conversations, sessions and refund workflows. Orders and refunds stay, because they are the shop's records, and a refund keeps the reason the customer gave.

- Forgetting one line does not change the conversation it is from.
- Nothing is deleted while one of the customer's refunds is unfinished, because its paused workflow is still needed.
- The workflow saves its checkpoints through `MongoDBCheckpointStore.ForUser`. Checkpoints saved without it belong to nobody, and deleting a customer's data would not find them.
- A turn or a refund that is still running can store again. A real app would keep the customer from starting one, or delete again later.
- A refund requested in another window during the deletion can lose its paused workflow. The refund stays, and the manager's decision is applied without it, as it is when the workflow's steps have changed while the refund waited (`RefundService.DecideAsync`).
- Backups, logs and the model service are not reached.

## Live refunds

The chat lists the customer's refunds. When a manager decides one, the list changes at once and the conversation says so. New refunds appear on the "Refund approvals" page in the same way.

- `RefundFeed` follows the refunds with a MongoDB change stream, so it does not matter which process made the change.
- There is one stream for each running app, not one for each browser window, because every stream keeps a connection to the database busy.
- An event only says whose refunds to read again, so it does no harm when it comes late or twice. When the stream has to be opened again, every page reads again.
- A page reads one at a time and tries again until a read succeeds (`Web/Refresher.cs`). Until then it can show an older state.
- On the approvals page, a refund that another manager decided keeps its row, without buttons. If the rows below moved up, a click could approve the wrong refund.
- The notice is not part of the conversation. The assistant learns about a decision when it looks the order up.
- Change streams need a replica set or a sharded cluster. Atlas and Atlas Local are one.

## Run it

You need Docker, and a server with an OpenAI-compatible API for a chat model that can call tools and an embedding model. The defaults in `Web/appsettings.json` are for LM Studio on this machine. To use another server, set `Models__Endpoint`, `Models__ApiKey`, `Models__Chat`, `Models__Embedding` and `Models__EmbeddingDimensions`, and `Models__EmbeddingEndpoint` if embeddings come from a different one.

`Models__MinMemoryScore` is how close an earlier message must be to be recalled. The right value depends on the embedding model: 0.77 was picked from a few examples for the default one, and with another model it may recall nothing. Set it to 0 to recall the closest messages however far they are, look at the scores under "Remembered", and choose from there.

Run the commands on this page in the repository's `dotnet` folder.

```powershell
dotnet run --project samples\CustomerSupport\AppHost\CustomerSupport.AppHost.csproj
```

The first time, Aspire may ask to trust a local development certificate. The app is at http://localhost:5170.

Things to try as Ines:

1. Ask whether the wheel warranty covers broken spokes. The answer links the section it used. Then ask what QL-12F is for.
2. Ask for a refund of SW-1002 and confirm it. At 489.00 it needs a manager.
3. Stop the app and start it again. The conversation is still there, and the refund is still waiting. Open Refund approvals in a second window and approve it there: the chat shows it at once.
4. Say "My gravel bike has an 11-speed cassette". Start a new conversation and ask "What chain fits my bike?". The panel shows what was remembered and how close it was.
5. Open the `customer_support` database in Compass. The conversation in `chat_history`, its session in `agent_sessions` and the refund workflow in `workflow_checkpoints` are ordinary documents. `{ "message.contents.text": /warranty/ }` finds the question you asked.
6. Open the same conversation in a second window and write in both.
7. Open "Your data", forget one line, and then delete everything. The page shows what was deleted from each collection.

**Reset demo data** on the chat page deletes every conversation, memory and refund, and dates the orders from today again. The database container keeps running between starts.

No money moves: `RefundService` takes a function that calls a payment service, and the app passes none. A refund is approved in the database first and paid after that. If the app stops in between, or the payment fails, it tries again within a minute or two, so a payment function must use the refund's id as its idempotency key.

When `Models__Embedding` or its dimensions change, the next start embeds the help articles and the memories again. `Models__MinMemoryScore` still has to be chosen for the new model.

Choosing a customer stands in for signing in; the app has no authentication.

## Tests

The tests start Atlas Local in Docker. The chat model and the embedder are scripted, so no API key is needed. The pages are tested with bUnit, without a browser. To use an Atlas Local that is already running, set `CUSTOMER_SUPPORT_TESTS_URI`; the tests create and drop their own databases in it.

```powershell
dotnet test samples\CustomerSupport\Tests\CustomerSupport.Tests.csproj
```
