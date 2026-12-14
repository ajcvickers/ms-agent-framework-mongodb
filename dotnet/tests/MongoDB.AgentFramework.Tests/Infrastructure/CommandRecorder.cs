using MongoDB.Bson;
using MongoDB.Driver.Core.Events;

namespace MongoDB.AgentFramework.Tests.Infrastructure;

internal sealed class CommandRecorder
{
    private readonly List<string> _commands = [];
    private readonly List<BsonDocument> _documents = [];

    public string? DatabaseName { get; set; }

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_commands)
            {
                return _commands.ToArray();
            }
        }
    }

    /// <summary>The command documents, in the order <see cref="Commands"/> names them.</summary>
    public IReadOnlyList<BsonDocument> Documents
    {
        get
        {
            lock (_commands)
            {
                return _documents.ToArray();
            }
        }
    }

    public void Clear()
    {
        lock (_commands)
        {
            _commands.Clear();
            _documents.Clear();
        }
    }

    public void Record(CommandStartedEvent started)
    {
        // commitTransaction and abortTransaction go to the admin database.
        bool relevant = started.CommandName is "commitTransaction" or "abortTransaction" ||
            (DatabaseName is not null && started.DatabaseNamespace.DatabaseName == DatabaseName);
        if (!relevant)
        {
            return;
        }

        lock (_commands)
        {
            _commands.Add(started.CommandName);
            _documents.Add(started.Command.DeepClone().AsBsonDocument);
        }
    }
}
