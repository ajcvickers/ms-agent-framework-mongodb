namespace MongoDB.AgentFramework;

/// <summary>Where one search index is while <see cref="IMongoDBIndexSetup.EnsureIndexesAsync"/> waits for it.</summary>
public sealed class MongoDBIndexSetupProgress
{
    /// <summary>Creates the report.</summary>
    public MongoDBIndexSetupProgress(string collectionName, string indexName, string state)
    {
        CollectionName = collectionName;
        IndexName = indexName;
        State = state;
    }

    /// <summary>The collection of the index.</summary>
    public string CollectionName { get; }

    /// <summary>The name of the index.</summary>
    public string IndexName { get; }

    /// <summary>
    /// The server's status of the index, such as <c>PENDING</c>, <c>BUILDING</c> or <c>READY</c>, or what stands in the
    /// way of reading it. It is for people to read, not to act on.
    /// </summary>
    public string State { get; }

    /// <inheritdoc />
    public override string ToString() => $"{CollectionName}.{IndexName}: {State}";
}
