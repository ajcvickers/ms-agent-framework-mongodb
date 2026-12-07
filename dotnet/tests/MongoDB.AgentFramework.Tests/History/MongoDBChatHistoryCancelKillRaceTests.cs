using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace MongoDB.AgentFramework.Tests.History;

/// <summary>
/// A cancellation that lands while the command that starts the transaction is still on its way to the server. The
/// killSessions goes out on another connection and can run first, finding nothing to kill; the transaction then starts
/// and stays open, holding the session's counter, until the server reaps it about 60 s later. A proxy holds back the
/// bytes of any command carrying <c>startTransaction</c> for 300 ms, so the kill always arrives first.
/// </summary>
public sealed class MongoDBChatHistoryCancelKillRaceTests : IAsyncLifetime
{
    private MongoClient _client = null!;
    private readonly List<string> _databases = [];

    public async ValueTask InitializeAsync()
    {
        await AtlasLocalFixture.EnsureStartedAsync();
        _client = new MongoClient(MongoTestEnvironment.Uri);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string database in _databases)
        {
            await _client.DropDatabaseAsync(database);
        }

        _client?.Dispose();
    }

    [Theory]
    [Trait("Category", "integration-history")]
    [Trait("Category", "Integration")]
    [InlineData("save")]
    [InlineData("clear")]
    public async Task ACancelOvertakenByTheTransactionStartLeavesNoTransactionOpen(string operation)
    {
        string database = MongoTestEnvironment.CreateDatabaseName(nameof(MongoDBChatHistoryCancelKillRaceTests));
        _databases.Add(database);
        string session = "race";
        await using (var setup = new MongoDBChatHistoryProvider(
            _client.GetDatabase(database).GetCollection<BsonDocument>("chat_history"), Options()))
        {
            await setup.EnsureIndexesAsync();
            await setup.SaveMessagesAsync(session, [new ChatMessage(ChatRole.User, "a") { MessageId = "a" }]);
        }

        MongoServerAddress server = MongoUrl.Create(MongoTestEnvironment.Uri).Server;
        using var proxy = new StartTransactionDelayingProxy(server.Host, server.Port, TimeSpan.FromMilliseconds(300));
        string appName = $"killrace-{Guid.NewGuid():N}";
        using var cancellation = new CancellationTokenSource();
        string startCommand = operation == "save" ? "findAndModify" : "delete";
        MongoClientSettings settings = MongoClientSettings.FromConnectionString(
            $"mongodb://127.0.0.1:{proxy.Port}/?directConnection=true");
        settings.ApplicationName = appName;
        settings.ClusterConfigurator = builder => builder.Subscribe<CommandStartedEvent>(started =>
        {
            if (started.CommandName == startCommand && started.Command.Contains("startTransaction"))
            {
                // Cancel once the command is on the wire (the proxy is holding it back).
                _ = Task.Delay(50).ContinueWith(_ => cancellation.Cancel(), TaskScheduler.Default);
            }
        });
        using var application = new MongoClient(settings);
        await using var provider = new MongoDBChatHistoryProvider(
            application.GetDatabase(database).GetCollection<BsonDocument>("chat_history"), Options());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation == "save"
            ? provider.SaveMessagesAsync(
                session, [new ChatMessage(ChatRole.User, "x") { MessageId = "x" }], cancellation.Token)
            : provider.ClearMessagesAsync(session, cancellation.Token));

        // The held-back command reached the server long ago, and every kill the provider sends within 3 s is out.
        await Task.Delay(TimeSpan.FromSeconds(3));
        PipelineDefinition<NoPipelineInput, BsonDocument> pipeline = new BsonDocument[]
        {
            new("$currentOp", new BsonDocument { { "idleSessions", true }, { "allUsers", true } }),
            new("$match", new BsonDocument
            {
                { "transaction", new BsonDocument("$exists", true) },
                { "appName", appName },
            }),
            new("$project", new BsonDocument("lsid", 1)),
        };
        List<BsonDocument> open = await (await _client.GetDatabase("admin").AggregateAsync(pipeline)).ToListAsync();
        Assert.Empty(open);
    }

    private static MongoDBChatHistoryProviderOptions Options() =>
        new() { ApplicationId = "killrace", AgentId = "killrace", SessionId = "race" };

    /// <summary>Forwards TCP traffic, holding back client data that contains <c>startTransaction</c>.</summary>
    private sealed class StartTransactionDelayingProxy : IDisposable
    {
        private static readonly byte[] Marker = System.Text.Encoding.ASCII.GetBytes("startTransaction");
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentBag<TcpClient> _sockets = [];
        private readonly string _host;
        private readonly int _port;
        private readonly TimeSpan _delay;

        public StartTransactionDelayingProxy(string host, int port, TimeSpan delay)
        {
            _host = host;
            _port = port;
            _delay = delay;
            _listener.Start();
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient inbound;
                try
                {
                    inbound = await _listener.AcceptTcpClientAsync();
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                    return;
                }

                _sockets.Add(inbound);
                _ = Task.Run(async () =>
                {
                    var outbound = new TcpClient();
                    _sockets.Add(outbound);
                    try
                    {
                        await outbound.ConnectAsync(_host, _port);
                        Task up = PumpAsync(inbound, outbound, holdBack: true);
                        Task down = PumpAsync(outbound, inbound, holdBack: false);
                        await Task.WhenAll(
                            up.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default),
                            down.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default));
                    }
                    catch (Exception exception) when (
                        exception is SocketException or IOException or ObjectDisposedException)
                    {
                    }
                    finally
                    {
                        inbound.Dispose();
                        outbound.Dispose();
                    }
                });
            }
        }

        // byte[] overloads and TcpClient disposal rather than Memory overloads and NetworkStream.Socket: the test project
        // also compiles for net472, which has neither.
        private async Task PumpAsync(TcpClient from, TcpClient to, bool holdBack)
        {
            var buffer = new byte[65536];
            try
            {
                NetworkStream source = from.GetStream();
                NetworkStream target = to.GetStream();
                int read;
                while ((read = await source.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    if (holdBack && buffer.AsSpan(0, read).IndexOf(Marker) >= 0)
                    {
                        await Task.Delay(_delay);
                    }

                    await target.WriteAsync(buffer, 0, read);
                }
            }
            finally
            {
                from.Dispose();
                to.Dispose();
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            foreach (TcpClient socket in _sockets)
            {
                socket.Dispose();
            }
        }
    }
}
