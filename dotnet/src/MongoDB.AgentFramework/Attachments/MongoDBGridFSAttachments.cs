using MongoDB.AgentFramework.Internal;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.GridFS;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace MongoDB.AgentFramework;

/// <summary>
/// Keeps the large files of Chat History messages, sessions and workflow checkpoints in GridFS, in two collections of its
/// own. The files are named by their keys and are only written, read, listed and deleted by the library.
/// </summary>
public sealed class MongoDBGridFSAttachments : MongoDBAttachmentStore
{
    /// <summary>The bucket used unless another is named: collections <c>agent_attachments.files</c> and <c>.chunks</c>.</summary>
    public const string DefaultBucketName = "agent_attachments";

    private const int BatchSize = 1000;

    private readonly GridFSBucket _bucket;
    private readonly IMongoCollection<BsonDocument> _files;
    private readonly IMongoCollection<BsonDocument> _chunks;

    /// <summary>Creates the store. The caller keeps the database, which need not be that of the documents.</summary>
    /// <param name="database">The database of the two collections.</param>
    /// <param name="bucketName">What the two collections' names start with.</param>
    public MongoDBGridFSAttachments(IMongoDatabase database, string bucketName = DefaultBucketName)
    {
        ArgumentNullException.ThrowIfNull(database);
        OptionChecks.RequireArgument(bucketName, nameof(bucketName));
        _bucket = new GridFSBucket(database, new GridFSBucketOptions
        {
            BucketName = bucketName,
            ReadConcern = ReadConcern.Local,
            ReadPreference = ReadPreference.Primary,
            WriteConcern = WriteConcern.WMajority,
        });
        IMongoDatabase primary = database;
        _files = primary.GetCollection<BsonDocument>(bucketName + ".files")
            .WithReadPreference(ReadPreference.Primary)
            .WithReadConcern(ReadConcern.Local);
        _chunks = primary.GetCollection<BsonDocument>(bucketName + ".chunks")
            .WithReadPreference(ReadPreference.Primary)
            .WithReadConcern(ReadConcern.Local)
            .WithWriteConcern(WriteConcern.WMajority);
    }

    /// <inheritdoc />
    public override async Task SaveAsync(
        string key, ReadOnlyMemory<byte> content, string mediaType, CancellationToken cancellationToken = default)
    {
        OptionChecks.RequireArgument(key, nameof(key));
        ArgumentNullException.ThrowIfNull(mediaType);
        ArraySegment<byte> bytes = MemoryMarshal.TryGetArray(content, out ArraySegment<byte> segment)
            ? segment
            : new ArraySegment<byte>(content.ToArray());
        using var source = new MemoryStream(bytes.Array ?? [], bytes.Offset, bytes.Count, writable: false);
        await _bucket.UploadFromStreamAsync(
            key,
            source,
            new GridFSUploadOptions { Metadata = new BsonDocument("media_type", mediaType) },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        OptionChecks.RequireArgument(key, nameof(key));
        try
        {
            return await _bucket.OpenDownloadStreamByNameAsync(key, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GridFSFileNotFoundException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public override async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        OptionChecks.RequireArgument(key, nameof(key));
        using IAsyncCursor<GridFSFileInfo> cursor = await _bucket.FindAsync(
            Builders<GridFSFileInfo>.Filter.Eq(static file => file.Filename, key),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (GridFSFileInfo file in await cursor.ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await _bucket.DeleteAsync(file.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (GridFSFileNotFoundException)
            {
                // Someone else deleted it between the two calls.
            }
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<string> ListAsync(
        string keyPrefix,
        DateTimeOffset savedBefore,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyPrefix);
        FilterDefinition<GridFSFileInfo> filter =
            Builders<GridFSFileInfo>.Filter.Regex(
                static file => file.Filename, new BsonRegularExpression("^" + Regex.Escape(keyPrefix))) &
            Builders<GridFSFileInfo>.Filter.Lt(static file => file.UploadDateTime, savedBefore.UtcDateTime);
        using IAsyncCursor<GridFSFileInfo> cursor = await _bucket.FindAsync(
            filter, cancellationToken: cancellationToken).ConfigureAwait(false);
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            foreach (GridFSFileInfo file in cursor.Current)
            {
                yield return file.Filename;
            }
        }
    }

    // GridFS creates these two itself at the first upload to an empty bucket, which an identity that may not create
    // indexes cannot do. The keys and names are the driver's.
    private static readonly CreateIndexModel<BsonDocument>[] FileIndexes =
    [
        new(
            new BsonDocumentIndexKeysDefinition<BsonDocument>(new BsonDocument { { "filename", 1 }, { "uploadDate", 1 } }),
            new CreateIndexOptions<BsonDocument> { Name = "filename_1_uploadDate_1" }),
    ];

    private static readonly CreateIndexModel<BsonDocument>[] ChunkIndexes =
    [
        new(
            new BsonDocumentIndexKeysDefinition<BsonDocument>(new BsonDocument { { "files_id", 1 }, { "n", 1 } }),
            new CreateIndexOptions<BsonDocument> { Name = "files_id_1_n_1", Unique = true }),
    ];

    private const string Feature = "attachment";

    internal override async Task EnsureAsync(CancellationToken cancellationToken)
    {
        await RegularIndexes.EnsureAsync(_files, FileIndexes, Feature, cancellationToken).ConfigureAwait(false);
        await RegularIndexes.EnsureAsync(_chunks, ChunkIndexes, Feature, cancellationToken).ConfigureAwait(false);
    }

    internal override async Task ValidateAsync(CancellationToken cancellationToken)
    {
        await RegularIndexes.ValidateAsync(_files, FileIndexes, Feature, cancellationToken).ConfigureAwait(false);
        await RegularIndexes.ValidateAsync(_chunks, ChunkIndexes, Feature, cancellationToken).ConfigureAwait(false);
    }

    // An upload writes its chunks first and its file document last, so an interrupted one leaves chunks that belong to no
    // file. A file's id holds the time its upload began.
    internal override async Task DeleteIncompleteAsync(DateTimeOffset startedBefore, CancellationToken cancellationToken)
    {
        using IAsyncCursor<BsonDocument> cursor = await _chunks.FindAsync(
            Builders<BsonDocument>.Filter.Lt("files_id", ObjectId.GenerateNewId(startedBefore.UtcDateTime)) &
                Builders<BsonDocument>.Filter.Eq("n", 0),
            new FindOptions<BsonDocument, BsonDocument>
            {
                BatchSize = BatchSize,
                Projection = Builders<BsonDocument>.Projection.Include("files_id").Exclude("_id"),
            },
            cancellationToken).ConfigureAwait(false);
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            BsonValue[] ids = cursor.Current.Select(static chunk => chunk["files_id"]).ToArray();
            if (ids.Length == 0)
            {
                continue;
            }

            using IAsyncCursor<BsonDocument> files = await _files.FindAsync(
                Builders<BsonDocument>.Filter.In("_id", ids),
                new FindOptions<BsonDocument, BsonDocument>
                {
                    Projection = Builders<BsonDocument>.Projection.Include("_id"),
                },
                cancellationToken).ConfigureAwait(false);
            HashSet<BsonValue> present = (await files.ToListAsync(cancellationToken).ConfigureAwait(false))
                .Select(static file => file["_id"])
                .ToHashSet();
            BsonValue[] orphaned = ids.Where(id => !present.Contains(id)).ToArray();
            if (orphaned.Length > 0)
            {
                await _chunks.DeleteManyAsync(
                    Builders<BsonDocument>.Filter.In("files_id", orphaned), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
