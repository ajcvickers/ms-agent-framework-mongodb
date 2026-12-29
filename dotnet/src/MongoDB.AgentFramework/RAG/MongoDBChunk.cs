using MongoDB.Bson;

namespace MongoDB.AgentFramework;

/// <summary>A piece of text to store for retrieval, for <see cref="MongoDBRetriever.AddChunksAsync"/>.</summary>
public sealed record MongoDBChunk
{
    /// <summary>Gets the chunk's id. Adding a chunk with an id that is stored replaces it.</summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the id of the document the chunk is part of, by which <see cref="MongoDBRetriever.DeleteSourceAsync"/> deletes
    /// its chunks.
    /// </summary>
    public required string SourceId { get; init; }

    /// <summary>
    /// Gets the text, which is embedded, searched and given to the model. The vector knows nothing else of the chunk, not even
    /// <see cref="SourceName"/>. So start a section that does not name its subject with the titles of its document and itself.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>Gets the title of the source, shown with the text.</summary>
    public string? SourceName { get; init; }

    /// <summary>Gets the address of the source, shown with the text when it is an <c>http</c> or <c>https</c> one.</summary>
    public string? SourceUrl { get; init; }

    /// <summary>
    /// Gets other fields to store, by field path: what searches filter on, and what
    /// <see cref="MongoDBRetrieverOptions.MetadataFieldNames"/> returns with a result.
    /// </summary>
    public IReadOnlyDictionary<string, BsonValue>? Metadata { get; init; }
}
