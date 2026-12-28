using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MongoDB.AgentFramework;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;

namespace BehindTheScenes;

/// <summary>
/// Records what an agent's turn did: searches from the library's <see cref="MongoDBRunReport"/>, tool calls from the agent's
/// response, and written documents from the driver's command events. Use one for the whole application.
/// </summary>
/// <remarks>
/// It does not know the client's <c>BulkWriteAsync</c> or the stages <c>$merge</c> and <c>$out</c>, which these apps do not use.
/// It shows people what is stored, which is the point of a demo. An application that keeps its customers' data to itself
/// would show this to nobody but its developers.
/// </remarks>
public sealed class ActivityRecorder
{
    private readonly AsyncLocal<ActivityRecording?> _current = new();
    private readonly ConcurrentDictionary<int, (ActivityRecording Recording, StartedWrite Write)> _running = new();

    /// <summary>Lets the recorder see the writes of the clients that are created from these settings.</summary>
    public void Watch(MongoClientSettings settings) => settings.ClusterConfigurator += cluster => cluster
        .Subscribe<CommandStartedEvent>(OnStarted)
        .Subscribe<CommandSucceededEvent>(OnSucceeded)
        .Subscribe<CommandFailedEvent>(failed => _running.TryRemove(failed.RequestId, out _));

    /// <summary>
    /// Starts recording what the calling method does, and what the methods it calls do. Other turns that run at the same time
    /// have their own, and one inside another takes over the writes until it is disposed. Call it in the method that reads the agent's updates: an iterator loses it at its first
    /// <see langword="yield"/>.
    /// </summary>
    public ActivityRecording Start()
    {
        ActivityRecording? outer = _current.Value;
        var recording = new ActivityRecording(MongoDBRunReport.Start(), () => _current.Value = outer);
        _current.Value = recording;
        return recording;
    }

    // An event's command is only valid during the event, so what is shown is made here.
    private void OnStarted(CommandStartedEvent started)
    {
        if (_current.Value is { } recording && StartedWrite.From(started) is { } write)
        {
            _running[started.RequestId] = (recording, write);
        }
    }

    private void OnSucceeded(CommandSucceededEvent succeeded)
    {
        if (_running.TryRemove(succeeded.RequestId, out var running))
        {
            running.Recording.Add(running.Write, succeeded.Reply);
        }
    }
}

/// <summary>One turn that is being recorded.</summary>
public sealed class ActivityRecording : IDisposable
{
    // Shown on a page, which encodes it, so it can keep its quotes and accents.
    private static readonly JsonSerializerOptions Readable = new(AIJsonUtilities.DefaultOptions) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly object _gate = new();
    private readonly MongoDBRunReport _report;
    private readonly Action _stop;
    private readonly List<string> _callIds = [];
    private readonly Dictionary<string, ToolCall> _calls = [];
    private readonly List<DatabaseWrite> _writes = [];
    private readonly Dictionary<BsonValue, List<DatabaseWrite>> _uncommitted = [];

    internal ActivityRecording(MongoDBRunReport report, Action stop) => (_report, _stop) = (report, stop);

    /// <summary>What was recorded so far.</summary>
    public Activity Activity
    {
        get
        {
            lock (_gate)
            {
                return new(_report.MemoryRecalls, [.. _callIds.Select(id => _calls[id])], _report.Retrievals, [.. _writes]);
            }
        }
    }

    /// <summary>Records the tool calls in a part of the agent's response.</summary>
    public void Add(AgentResponseUpdate update)
    {
        lock (_gate)
        {
            foreach (AIContent content in update.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent call:
                        Add(call, needsApproval: false);
                        break;
                    case ToolApprovalRequestContent { ToolCall: FunctionCallContent call }:
                        Add(call, needsApproval: true);
                        break;
                    case FunctionResultContent result when _calls.TryGetValue(result.CallId, out ToolCall? called):
                        _calls[result.CallId] = called with
                        {
                            Result = result.Result is JsonElement { ValueKind: JsonValueKind.String } text
                                ? text.GetString()
                                : result.Result as string ?? JsonSerializer.Serialize(result.Result, Readable),
                        };
                        break;
                }
            }
        }
    }

    public void Dispose()
    {
        _report.Dispose();
        _stop();
    }

    private void Add(FunctionCallContent call, bool needsApproval)
    {
        if (!_calls.ContainsKey(call.CallId))
        {
            _callIds.Add(call.CallId);
        }

        _calls[call.CallId] = new(call.Name, JsonSerializer.Serialize(call.Arguments, Readable), null, needsApproval);
    }

    internal void Add(StartedWrite write, BsonDocument reply)
    {
        lock (_gate)
        {
            if (write.Transaction is { } transaction && write.Ends is { } committed)
            {
                if (_uncommitted.Remove(transaction, out List<DatabaseWrite>? ended) && committed)
                {
                    _writes.AddRange(ended);
                }
            }
            else if (write.Complete(reply) is { } done)
            {
                if (write.Transaction is null)
                {
                    _writes.Add(done);
                }
                else if (_uncommitted.TryGetValue(write.Transaction, out List<DatabaseWrite>? uncommitted))
                {
                    uncommitted.Add(done);
                }
                else
                {
                    _uncommitted.Add(write.Transaction, [done]);
                }
            }
        }
    }
}
