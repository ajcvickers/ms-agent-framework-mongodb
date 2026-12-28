using MongoDB.Bson;
using MongoDB.Driver.Core.Events;

namespace BehindTheScenes;

/// <summary>A command that writes, or that ends a transaction, before its reply says what came of it.</summary>
internal sealed class StartedWrite
{
    private string _collection = "";
    private WriteKind _kind;
    private string[] _documents = [];
    private bool _ordered;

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
            "update" => (WriteKind.Updated, command["updates"].AsBsonArray.Select(static update => Update(update["q"], update["u"]))),
            "delete" => (WriteKind.Deleted, command["deletes"].AsBsonArray.Select(static delete => delete["q"])),
            "findAndModify" when command.TryGetValue("update", out BsonValue update) => (WriteKind.Updated, [Update(command["query"], update)]),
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
            _ordered = command.GetValue("ordered", true).ToBoolean(),
            _documents = write is null ? [] : [.. write.Value.Documents.Select(ReadableJson.Write)],
        };
    }

    /// <summary>Returns null when it did nothing. A find-and-modify counts what it matched: its reply does not say more.</summary>
    public DatabaseWrite? Complete(BsonDocument reply)
    {
        // An update that finds nothing can insert instead.
        int upserted, changed;
        if (reply.TryGetValue("lastErrorObject", out BsonValue one))
        {
            upserted = one.AsBsonDocument.Contains("upserted") ? 1 : 0;
            changed = one["n"].ToInt32();
        }
        else
        {
            upserted = reply.TryGetValue("upserted", out BsonValue several) ? several.AsBsonArray.Count : 0;
            changed = reply.GetValue("nModified", reply.GetValue("n", 0)).ToInt32() + upserted;
        }

        return changed == 0
            ? null
            : new(_collection, changed == upserted ? WriteKind.Inserted : _kind, changed, _kind == WriteKind.Inserted ? Inserted(reply) : _documents);
    }

    // An ordered insert stops at the first document that fails, and an unordered one goes on with the next.
    private string[] Inserted(BsonDocument reply)
    {
        int[] failed = reply.TryGetValue("writeErrors", out BsonValue errors) ? [.. errors.AsBsonArray.Select(static error => error["index"].ToInt32())] : [];
        IEnumerable<string> tried = _ordered && failed.Length > 0 ? _documents.Take(failed[0]) : _documents;
        return [.. tried.Where((_, index) => !failed.Contains(index))];
    }

    private static BsonDocument Update(BsonValue filter, BsonValue update) => new() { { "filter", filter }, { "update", update } };
}
