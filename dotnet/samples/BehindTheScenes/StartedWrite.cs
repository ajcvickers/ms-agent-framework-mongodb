using MongoDB.Bson;
using MongoDB.Driver.Core.Events;

namespace BehindTheScenes;

/// <summary>A command that writes, or that ends a transaction, before its reply says what came of it.</summary>
internal sealed class StartedWrite
{
    private string _collection = "";
    private WriteKind _kind;
    private string[] _documents = [];

    /// <summary>The transaction it is part of, or null.</summary>
    public BsonValue? Transaction { get; private init; }

    /// <summary>Whether it commits (true) or aborts (false) its transaction. Null for a write.</summary>
    public bool? Ends { get; private init; }

    /// <summary>Returns null for a command that writes nothing.</summary>
    public static StartedWrite? From(CommandStartedEvent started)
    {
        BsonDocument command = started.Command;
        bool? ends = started.CommandName switch { "commitTransaction" => true, "abortTransaction" => false, _ => null };
        (WriteKind Kind, IEnumerable<BsonValue> Documents)? write = started.CommandName switch
        {
            "insert" => (WriteKind.Inserted, command["documents"].AsBsonArray),
            "update" => (WriteKind.Updated, command["updates"].AsBsonArray.Select(static update => update["u"])),
            "delete" => (WriteKind.Deleted, command["deletes"].AsBsonArray.Select(static delete => delete["q"])),
            "findAndModify" when command.TryGetValue("update", out BsonValue update) => (WriteKind.Updated, [update]),
            "findAndModify" => (WriteKind.Deleted, [command["query"]]),
            _ => null,
        };
        if (write is null && ends is null)
        {
            return null;
        }

        // A single write that the driver may retry has a transaction number too, but no autocommit field.
        return new()
        {
            Transaction = command.Contains("autocommit")
                ? new BsonDocument { { "session", command["lsid"]["id"].DeepClone() }, { "number", command["txnNumber"] } }
                : null,
            Ends = ends,
            _collection = write is null ? "" : command[started.CommandName].AsString,
            _kind = write?.Kind ?? default,
            _documents = write is null ? [] : [.. write.Value.Documents.Select(ReadableJson.Write)],
        };
    }

    /// <summary>Returns null when it changed nothing.</summary>
    public DatabaseWrite? Complete(BsonDocument reply)
    {
        // An update counts what it matched, also when that was the same already.
        int count = reply.TryGetValue("lastErrorObject", out BsonValue modified)
            ? modified["n"].ToInt32()
            : reply.GetValue("nModified", reply.GetValue("n", 0)).ToInt32() + (reply.TryGetValue("upserted", out BsonValue upserted) ? upserted.AsBsonArray.Count : 0);
        return count == 0 ? null : new(_collection, _kind, count, _kind == WriteKind.Inserted ? [.. _documents.Take(count)] : _documents);
    }
}
