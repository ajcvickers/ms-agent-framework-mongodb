# .NET samples

Each project shows one thing, in a `Program.cs` to read from top to bottom. It adds its own data, creates its own indexes and
can be run again. [CustomerSupport](CustomerSupport/README.md) is a larger app that uses most of it together, and
`BehindTheScenes` is the panel in which that app shows what a turn searched, called and wrote.

## What you need

- The .NET 11 SDK, which `dotnet/global.json` asks for, and the .NET 10 runtime.
- **MongoDB** that has MongoDB Search and transactions: Atlas, or Atlas Local in a container:

  ```powershell
  docker run -d --name samples -p 127.0.0.1:27017:27017 mongodb/mongodb-atlas-local
  ```

  The user needs to read and write the database and to create indexes, search indexes included. A free Atlas cluster can have
  three search indexes, and the samples make nine: drop the collections of one sample before you run the next.
- **Models**, for the samples that use them: any server with an OpenAI-compatible API, such as LM Studio, Ollama or OpenAI. The
  chat model has to be able to call tools for `OnDemandRetrievalTool`, and to follow a JSON schema for
  `StructuredMetadataRetrieval`.

## Settings

Environment variables, the same for all samples:

| Variable | Default |
| --- | --- |
| `MONGODB_URI` | `mongodb://localhost:27017/?directConnection=true` |
| `MONGODB_DATABASE` | `agent_framework_samples` |
| `OPENAI_BASE_URL` | `http://localhost:1234/v1` (LM Studio) |
| `OPENAI_API_KEY` | `not-needed-locally` |
| `OPENAI_CHAT_MODEL` | `qwen3.8-27b` |
| `OPENAI_EMBEDDING_MODEL` | `text-embedding-nomic-embed-text-v1.5` |
| `OPENAI_EMBEDDING_DIMENSIONS` | `768`, the length of that model's vectors |

With another embedding model, use another database as well: an index is made for one length, and the vectors of two models
cannot be compared. The same goes for a length that was wrong at first: the index was made for it, so drop the sample's
collection.

## Run

From `dotnet`:

```powershell
dotnet run --project samples/HistoryQuickstart
```

Or put the settings in a file, which Git ignores:

```powershell
Copy-Item samples/.env.example samples/.env
./samples/run-sample.ps1 HistoryQuickstart
```

## The samples

| Sample | Shows | Models |
| --- | --- | --- |
| [HistoryQuickstart](HistoryQuickstart/Program.cs) | Exact Chat History: a new agent continues a conversation | chat |
| [MemoryQuickstart](MemoryQuickstart/Program.cs) | Semantic Memory: what a user said is recalled in a later conversation | chat, embedding |
| [RAGQuickstart](RAGQuickstart/Program.cs) | An agent answers from the application's texts | chat, embedding |
| [SessionPersistenceQuickstart](SessionPersistenceQuickstart/Program.cs) | Session Store: save, reload, refuse a stale write, expire, delete | chat |
| [WorkflowCheckpointResumeQuickstart](WorkflowCheckpointResumeQuickstart/Program.cs) | Workflow Checkpoint Store: a workflow waits for an approval and is resumed | none |
| [MemoryAndRAG](MemoryAndRAG/Program.cs) | One agent with both, kept apart | chat, embedding |
| [OnDemandRetrievalTool](OnDemandRetrievalTool/Program.cs) | The model decides when to search, the application for which tenant | chat |
| [WorkflowRetrieval](WorkflowRetrieval/Program.cs) | A search that always runs, as a step of a workflow | chat |
| [StructuredMetadataRetrieval](StructuredMetadataRetrieval/Program.cs) | From a plain question to a filter that the application's code makes | chat |
| [MongoDBDocumentLoader](MongoDBDocumentLoader/Program.cs) | Reads a collection of any size as documents to ingest | none |
| [IncrementalIngestionQuickstart](IncrementalIngestionQuickstart/Program.cs) | Embeds only what changed, and deletes what is gone | embedding |
| [ParentDocumentRAGQuickstart](ParentDocumentRAGQuickstart/Program.cs) | Searches small chunks and gives the model the whole document | chat, embedding |

The last three use [IngestionSamples](IngestionSamples), a library to copy from. It is not part of the package.

## What they print and store

The model words its answers in its own way. The rest is what you should see:

| Sample | Expected output | Collection | Search indexes |
| --- | --- | --- | --- |
| HistoryQuickstart | The second answer names SW-1042, then `Stored 4 messages` | `history_quickstart` | none |
| MemoryQuickstart | The last answer has to do with blue or size 56, then `Remembered (…): I like blue, …` | `memory_quickstart` | vector |
| RAGQuickstart | 30 days, then the passages read, `Returns policy` among them | `rag_quickstart` | vector |
| SessionPersistenceQuickstart | The second answer names SW-1042, `The older copy was refused`, `Another user finds a session: False`, `Deleted: True` | `session_quickstart` | none |
| WorkflowCheckpointResumeQuickstart | `Waiting for approval of 480.00`, `Result: 480.00 paid, approved by manager-7`, `… checkpoint(s) followed the one it resumed from` | `checkpoint_quickstart` | none |
| MemoryAndRAG | An answer with size M and 30 days, then one memory and the passages read | `memory_and_rag_memories`, `memory_and_rag_rules` | vector, vector |
| OnDemandRetrievalTool | `The model searched for: …` for the question, but not for the greeting; 30 days, never 90 | `on_demand_retrieval` | text |
| WorkflowRetrieval | 30 days, with `[Returns policy]` | `workflow_retrieval` | text |
| StructuredMetadataRetrieval | The plan, then only `Brake adjustment (Repair, 25 euros)` | `structured_metadata` | text |
| MongoDBDocumentLoader | 25 documents, `Loaded 25 documents.`, `Stopped after 12.` | `document_loader_articles` | none |
| IncrementalIngestionQuickstart | `Same documents: 0 stored`, `Removed: delivery`, `Found: … 60 days …` | `incremental_ingestion` | vector |
| ParentDocumentRAGQuickstart | `Matched a chunk of 'Brake service'`, and the answer no: race bikes are the exception | `parent_document_rag` | vector |

`EnsureIndexesAsync` makes the indexes that the options of each component ask for: a vector index over `embedding`, or a text
index over `text`, both with the fields that the sample filters on. It also makes the ordinary indexes that Memory, Chat
History and the stores need.

On the first run, setup waits until the search index has the sample's texts. If you add a text and run a sample again, the index
is ready already and may get the new text a moment after the search.

## Clean up

SessionPersistenceQuickstart and WorkflowCheckpointResumeQuickstart delete what they stored. The others leave their data to
look at, and start again from it. If you use a database for the samples alone, drop it:

```powershell
mongosh "mongodb://localhost:27017/agent_framework_samples?directConnection=true" --eval "db.dropDatabase()"
```

In a database that holds anything else, drop only the collections listed above.
