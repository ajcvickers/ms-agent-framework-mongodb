using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using System.Reflection;

namespace MongoDB.AgentFramework.Tests.RAG;

// The only RAG server double: Atlas Local rejects $rerank (R-050). It serves the rerank tests and the score-mapping tests
// that need a pipeline-produced score the server cannot be made to return (MongoDBRetrieverScoreMappingTests), whose mapping
// code is private; that wider use is approved (L-071). Storable document shapes are tested on the real server instead.
public sealed class RerankServerState
{
    /// <summary>The rendered pipeline stages of every <c>aggregate</c> call, in order.</summary>
    public List<BsonDocument> AggregateStages { get; } = [];

    /// <summary>The documents every <c>aggregate</c> call returns (canned reranked output).</summary>
    public List<BsonDocument> Results { get; set; } = [];

    /// <summary>When set, <c>aggregate</c> fails with this exception instead of returning <see cref="Results"/>.</summary>
    public Exception? AggregateException { get; set; }

    /// <summary>The <c>buildInfo</c> reply (a server of version 9 or later; Atlas Local `latest` reports 9.x, 8.3.2 does not).</summary>
    public BsonDocument BuildInfoResult { get; set; } = new("version", "9.0.0");

    public Exception? RunCommandException { get; set; }

    public int RunCommandCallCount { get; set; }
}

// The only RAG server double: Atlas Local rejects $rerank (R-050). It serves the rerank tests and the score-mapping tests
// that need a pipeline-produced score the server cannot be made to return (MongoDBRetrieverScoreMappingTests), whose mapping
// code is private; that wider use is approved (L-071). Storable document shapes are tested on the real server instead.
public class RerankCollectionProxy : DispatchProxy
{
    public RerankServerState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        string method = targetMethod!.Name;
        if (method == "get_DocumentSerializer")
        {
            return BsonDocumentSerializer.Instance;
        }

        if (method == "get_Settings")
        {
            return new MongoCollectionSettings();
        }

        if (method == "get_Database")
        {
            return RerankDatabaseProxy.Create(State);
        }

        if (method == "AggregateAsync")
        {
            if (State.AggregateException is not null)
            {
                Type resultType = targetMethod.ReturnType.GenericTypeArguments[0];
                return typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, [State.AggregateException]);
            }

            var pipeline = (PipelineDefinition<BsonDocument, BsonDocument>)args![0]!;
            RenderedPipelineDefinition<BsonDocument> rendered = pipeline.Render(
                new RenderArgs<BsonDocument>(BsonDocumentSerializer.Instance, BsonSerializer.SerializerRegistry));
            State.AggregateStages.AddRange(rendered.Documents);
            return Task.FromResult<IAsyncCursor<BsonDocument>>(new ListCursor<BsonDocument>(State.Results));
        }

        throw new NotSupportedException($"Unexpected collection call: {targetMethod}");
    }

    public static IMongoCollection<BsonDocument> Create(RerankServerState state)
    {
        var collection = DispatchProxy.Create<IMongoCollection<BsonDocument>, RerankCollectionProxy>();
        ((RerankCollectionProxy)(object)collection).State = state;
        return collection;
    }
}

// The only RAG server double: Atlas Local rejects $rerank (R-050). It serves the rerank tests and the score-mapping tests
// that need a pipeline-produced score the server cannot be made to return (MongoDBRetrieverScoreMappingTests), whose mapping
// code is private; that wider use is approved (L-071). Storable document shapes are tested on the real server instead.
public class RerankDatabaseProxy : DispatchProxy
{
    public RerankServerState State { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == "RunCommandAsync")
        {
            State.RunCommandCallCount++;
            Type resultType = targetMethod.ReturnType.GenericTypeArguments[0];
            if (State.RunCommandException is not null)
            {
                return typeof(Task).GetMethod(nameof(Task.FromException), 1, [typeof(Exception)])!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, [State.RunCommandException]);
            }

            return typeof(Task).GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(resultType)
                .Invoke(null, [State.BuildInfoResult]);
        }

        throw new NotSupportedException($"Unexpected database call: {targetMethod}");
    }

    public static IMongoDatabase Create(RerankServerState state)
    {
        var database = DispatchProxy.Create<IMongoDatabase, RerankDatabaseProxy>();
        ((RerankDatabaseProxy)(object)database).State = state;
        return database;
    }
}
