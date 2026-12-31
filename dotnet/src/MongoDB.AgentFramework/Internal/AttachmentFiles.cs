using Microsoft.Extensions.Logging;
using MongoDB.AgentFramework.Internal.Observability;
using MongoDB.Bson;
using MongoDB.Driver;
using System.Security.Cryptography;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// The large files that a component keeps apart from its documents (ADR 0036). It takes them out of a document's JSON,
/// stores them, reads them back and deletes them. A document lists its files in <see cref="Field"/>.
/// </summary>
/// <remarks>
/// Every save has keys of its own, so a file belongs to one document, and whoever finds that a document is not stored, or
/// is no longer, may delete its files. What nobody could delete, <see cref="DeleteUnreferencedAsync"/> removes later.
/// </remarks>
internal sealed class AttachmentFiles(
    IMongoCollection<BsonDocument> collection,
    MongoDBAttachmentStore? store,
    int maxInlineBytes,
    TimeSpan? persistenceTimeout,
    AttachmentFiles.Owner owner,
    Func<TimeProvider> timeProvider,
    ILogger logger)
{
    /// <summary>The field in which a document lists its files.</summary>
    public const string Field = "attachments";

    private const string KeyField = "attachments.key";

    private const int KeyBatchSize = 1000;

    // An upload that has not finished may be a save in progress, here or in another collection that shares the store.
    private static readonly TimeSpan IncompleteUploadAge = TimeSpan.FromDays(1);

    // As long as the real one, so that a document can be measured before the prefix is known.
    private static readonly string PrefixPlaceholder = new('0', 33);

    /// <summary>Whose files they are.</summary>
    /// <param name="Component">What a message calls the component.</param>
    /// <param name="Document">What a message calls its documents.</param>
    /// <param name="OptionsType">The options that have the <c>Attachments</c> property.</param>
    /// <param name="PrefixFilter">
    /// Finds the one document that says what the keys of the collection's files start with. Besides the <c>_id</c> it has
    /// the fields a sharded collection targets an upsert by.
    /// </param>
    /// <param name="SchemaVersion">The version that document is written with.</param>
    internal sealed record Owner(
        string Component, string Document, string OptionsType, BsonDocument PrefixFilter, int SchemaVersion);

    /// <summary>
    /// The files taken out of one document. One that is in it several times, as a workflow's checkpoint has a photo once for
    /// each agent, is stored once.
    /// </summary>
    internal sealed class Taken
    {
        // By the part of the key that is not the prefix.
        private readonly Dictionary<string, AttachmentPayload.Attachment> _files = new(StringComparer.Ordinal);

        public Taken(IReadOnlyList<AttachmentPayload.Attachment> files)
        {
            Entries = [];
            var names = new Dictionary<(string MediaType, string Hash), string>();
            foreach (AttachmentPayload.Attachment file in files)
            {
                (string, string) content = (file.MediaType, Convert.ToHexString(SHA256.HashData(file.Content)));
                if (!names.TryGetValue(content, out string? name))
                {
                    name = Guid.NewGuid().ToString("N");
                    names.Add(content, name);
                    _files.Add(name, file);
                }

                Entries.Add(new BsonDocument
                {
                    { "path", file.Path },
                    { "key", PrefixPlaceholder + name },
                    { "media_type", file.MediaType },
                    { "size", (long)file.Content.Length },
                });
            }
        }

        public static Taken None { get; } = new([]);

        public bool Any => _files.Count > 0;

        /// <summary>
        /// The value of <see cref="Field"/>. The keys in it are final once the files are uploaded, so put this very array
        /// in the document.
        /// </summary>
        public BsonArray Entries { get; }

        public IEnumerable<string> Keys => Entries.Select(static entry => entry["key"].AsString).Distinct();

        internal IEnumerable<(string Key, AttachmentPayload.Attachment File)> Files =>
            Keys.Select(key => (key, _files[key.Substring(PrefixPlaceholder.Length)]));

        internal void UsePrefix(string prefix)
        {
            foreach (BsonValue entry in Entries)
            {
                entry["key"] = prefix + entry["key"].AsString.Substring(PrefixPlaceholder.Length);
            }
        }
    }

    /// <summary>Whether the application gave a store. Without one nothing is taken out, and files cannot be read.</summary>
    public bool IsOn => store is not null;

    /// <summary>The files that a stored document of any version lists.</summary>
    public static IEnumerable<string> Keys(BsonDocument document) =>
        document.TryGetValue(Field, out BsonValue files) && files is BsonArray array
            ? array.OfType<BsonDocument>()
                .Select(static file => file.GetValue("key", BsonNull.Value))
                .OfType<BsonString>()
                .Select(static key => key.Value)
                .Distinct()
            : [];

    public static FilterDefinition<BsonDocument> HasFiles(bool exist = true) =>
        Builders<BsonDocument>.Filter.Exists(KeyField, exist);

    public static ProjectionDefinition<BsonDocument> KeysOnly { get; } =
        Builders<BsonDocument>.Projection.Include(KeyField);

    /// <summary>The index that <see cref="DeleteUnreferencedAsync"/> looks for references in.</summary>
    public static CreateIndexModel<BsonDocument> Index(string name) =>
        new(
            Builders<BsonDocument>.IndexKeys.Ascending(KeyField),
            new CreateIndexOptions<BsonDocument>
            {
                Name = name,
                PartialFilterExpression = new BsonDocument(KeyField, new BsonDocument("$exists", true)),
            });

    /// <summary>What an error about a document over the size limit advises, when there is no store.</summary>
    public string? Remedy => IsOn
        ? null
        : $"Set {owner.OptionsType}.Attachments to keep large files apart from their {owner.Document}s, or " +
            (owner.Document == "message" ? "send less." : "store less.");

    public async Task EnsureStoreAsync(CancellationToken cancellationToken)
    {
        if (store is not null)
        {
            await store.EnsureAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ValidateStoreAsync(CancellationToken cancellationToken)
    {
        if (store is not null)
        {
            await store.ValidateAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the large files out of a document's JSON.</summary>
    public (byte[] Json, Taken Files) TakeOut(byte[] json)
    {
        if (store is null)
        {
            return (json, Taken.None);
        }

        (byte[] stripped, IReadOnlyList<AttachmentPayload.Attachment> files) = AttachmentPayload.TakeOut(json, maxInlineBytes);
        return files.Count == 0 ? (json, Taken.None) : (stripped, new Taken(files));
    }

    /// <summary>Stores the files, before the documents that list them.</summary>
    /// <param name="documents">The files of each document.</param>
    /// <param name="uploaded">Gets the keys, also of a file whose upload fails: it may have been stored all the same.</param>
    /// <param name="cancellationToken">Cancels the uploads.</param>
    public async Task UploadAsync(
        IReadOnlyCollection<Taken> documents, List<string> uploaded, CancellationToken cancellationToken)
    {
        if (!documents.Any(static files => files.Any))
        {
            return;
        }

        string prefix;
        try
        {
            prefix = await CreateKeyPrefixAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is MongoException or TimeoutException)
        {
            throw DriverFailure.Persistence($"{owner.Component} persistence failed.", exception);
        }

        foreach (Taken files in documents)
        {
            files.UsePrefix(prefix);
        }

        foreach ((string key, AttachmentPayload.Attachment file) in documents.SelectMany(static files => files.Files))
        {
            uploaded.Add(key);
            try
            {
                await store!.SaveAsync(key, file.Content, file.MediaType, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsFailure(exception, cancellationToken))
            {
                throw DriverFailure.Persistence(
                    $"{owner.Component} could not store an attached file; no {owner.Document} was written.", exception);
            }
        }
    }

    /// <summary>
    /// Deletes files that no document lists, because it was not stored or was replaced. It never throws, and has a deadline
    /// of its own: the save's may have passed, and its cancellation must not stop this.
    /// </summary>
    public async Task DeleteUnusedAsync(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0 || store is null)
        {
            return;
        }

        using CancellationTokenSource deadline =
            timeProvider().CreateDeadlineSource(persistenceTimeout ?? TimeSpan.FromMinutes(1));
        try
        {
            foreach (string key in keys)
            {
                await store.DeleteAsync(key, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                "{Component} left {Count} file(s) that no {Document} refers to ({Reason}); " +
                "DeleteUnreferencedAttachmentsAsync removes them.",
                owner.Component,
                keys.Count,
                owner.Document,
                FailureReason.Describe(exception));
        }
    }

    /// <summary>
    /// Deletes files because the application deletes what they belong to. Each has a deadline of its own: many files in a
    /// slow store would otherwise never get to their end.
    /// </summary>
    /// <param name="keys">The files.</param>
    /// <param name="remedy">What to do when one cannot be deleted, as whole sentences.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public async Task DeleteAsync(IEnumerable<string> keys, string remedy, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            return;
        }

        foreach (string key in keys)
        {
            using CancellationTokenSource? deadline =
                persistenceTimeout is { } timeout ? timeProvider().CreateDeadlineSource(timeout) : null;
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline?.Token ?? default);
            try
            {
                await store.DeleteAsync(key, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (
                deadline?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
            {
                throw new MongoDBTimeoutException($"{owner.Component} persistence deadline exceeded. {remedy}", exception);
            }
            catch (Exception exception) when (IsFailure(exception, cancellationToken))
            {
                throw DriverFailure.Persistence(
                    $"{owner.Component} could not delete an attached file. {remedy}", exception);
            }
        }
    }

    /// <summary>
    /// Reads the files a document lists, by the place each belongs to. One that is no longer in the store has no content.
    /// </summary>
    /// <exception cref="MongoDBConfigurationException">There is no store to read them from.</exception>
    public async Task<IReadOnlyDictionary<string, AttachmentPayload.Restored>> ReadAsync(
        BsonDocument document, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            throw new MongoDBConfigurationException(
                $"A stored {owner.Document} of {owner.Component} has files that are kept apart from it: set " +
                $"{owner.OptionsType}.Attachments to the store they were saved in.");
        }

        if (document.GetValue(Field, BsonNull.Value) is not BsonArray entries)
        {
            throw InvalidList();
        }

        var files = new Dictionary<string, AttachmentPayload.Restored>(StringComparer.Ordinal);
        var contents = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (BsonValue entry in entries)
        {
            if (entry is not BsonDocument file ||
                file.GetValue("path", BsonNull.Value) is not BsonString path ||
                file.GetValue("key", BsonNull.Value) is not BsonString key ||
                file.GetValue("media_type", BsonNull.Value) is not BsonString mediaType)
            {
                throw InvalidList();
            }

            if (!contents.TryGetValue(key.Value, out byte[]? content))
            {
                content = await ReadFileAsync(key.Value, cancellationToken).ConfigureAwait(false);
                contents.Add(key.Value, content);
            }

            files[path.Value] = new AttachmentPayload.Restored(mediaType.Value, content);
        }

        return files;
    }

    /// <summary>Says in the log that <see cref="AttachmentPayload.PutBack"/> writes a note for a file that is gone.</summary>
    public void WarnOfNotes(IReadOnlyDictionary<string, AttachmentPayload.Restored> files)
    {
        int gone = files.Values.Count(static file => file.Content is null);
        if (gone > 0)
        {
            logger.LogWarning(
                "{Component} put a note in place of {Count} attached file(s) no longer in the attachment store.",
                owner.Component,
                gone);
        }
    }

    /// <summary>Checks the argument of the public method that calls <see cref="DeleteUnreferencedAsync"/>.</summary>
    public TimeSpan RequireAge(TimeSpan? olderThan)
    {
        if (store is null)
        {
            throw new MongoDBConfigurationException(
                $"{owner.Component} has no files to delete: {owner.OptionsType}.Attachments is not set.");
        }

        TimeSpan age = olderThan ?? TimeSpan.FromDays(1);
        return age >= TimeSpan.Zero
            ? age
            : throw new ArgumentOutOfRangeException(nameof(olderThan), age, "The age cannot be negative.");
    }

    /// <summary>Deletes the files of this collection that no document in it lists, and returns how many.</summary>
    public async Task<long> DeleteUnreferencedAsync(TimeSpan age, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        try
        {
            await store!.DeleteIncompleteAsync(
                now - (age > IncompleteUploadAge ? age : IncompleteUploadAge), cancellationToken).ConfigureAwait(false);
            if (await ReadKeyPrefixAsync(cancellationToken).ConfigureAwait(false) is not { } prefix)
            {
                return 0;
            }

            long deleted = 0;
            var keys = new List<string>(KeyBatchSize);
            await foreach (string key in store.ListAsync(prefix, now - age, cancellationToken).ConfigureAwait(false))
            {
                keys.Add(key);
                if (keys.Count == KeyBatchSize)
                {
                    deleted += await DeleteUnlistedAsync(keys, cancellationToken).ConfigureAwait(false);
                    keys.Clear();
                }
            }

            return deleted + await DeleteUnlistedAsync(keys, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            throw DriverFailure.Persistence($"{owner.Component} could not delete unreferenced files.", exception);
        }
    }

    private async Task<int> DeleteUnlistedAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return 0;
        }

        using IAsyncCursor<BsonDocument> cursor = await Primary.FindAsync(
            HasFiles() & Builders<BsonDocument>.Filter.In(KeyField, keys),
            new FindOptions<BsonDocument, BsonDocument> { Collation = Collation.Simple, Projection = KeysOnly },
            cancellationToken).ConfigureAwait(false);
        var referenced = new HashSet<string>(
            (await cursor.ToListAsync(cancellationToken).ConfigureAwait(false)).SelectMany(Keys),
            StringComparer.Ordinal);
        int deleted = 0;
        foreach (string key in keys.Where(key => !referenced.Contains(key)))
        {
            await store!.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            deleted++;
        }

        return deleted;
    }

    // A secondary may not have the document of a save that has just finished.
    private IMongoCollection<BsonDocument> Primary =>
        collection.WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Local);

    // The prefix is held by the collection, not made from its name: a renamed collection keeps its files, and a new one of
    // the old name, or one of the same name elsewhere, leaves them alone.
    private async Task<string?> ReadKeyPrefixAsync(CancellationToken cancellationToken)
    {
        using IAsyncCursor<BsonDocument> cursor = await Primary.FindAsync(
            owner.PrefixFilter, new FindOptions<BsonDocument, BsonDocument> { Limit = 1 }, cancellationToken)
            .ConfigureAwait(false);
        BsonDocument? named = (await cursor.ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        return named is null ? null : named["prefix"].AsString + "/";
    }

    private async Task<string> CreateKeyPrefixAsync(CancellationToken cancellationToken)
    {
        UpdateDefinition<BsonDocument> update = Builders<BsonDocument>.Update
            .SetOnInsert("_kind", "attachment_prefix")
            .SetOnInsert("schema_version", owner.SchemaVersion)
            .SetOnInsert("prefix", Guid.NewGuid().ToString("N"));
        IMongoCollection<BsonDocument> majority = collection.WithWriteConcern(WriteConcern.WMajority);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                BsonDocument named = await majority.FindOneAndUpdateAsync<BsonDocument>(
                    owner.PrefixFilter,
                    update,
                    new FindOneAndUpdateOptions<BsonDocument, BsonDocument>
                    {
                        IsUpsert = true,
                        ReturnDocument = ReturnDocument.After,
                    },
                    cancellationToken).ConfigureAwait(false);
                return named["prefix"].AsString + "/";
            }
            catch (MongoCommandException exception) when (attempt < 2 && exception.Code is 11000 or 11001)
            {
                // Another save made it first.
            }
        }
    }

    private async Task<byte[]?> ReadFileAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            using Stream? stream = await store!.OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                return null;
            }

            using var content = new MemoryStream();
            await stream.CopyToAsync(content, 81920, cancellationToken).ConfigureAwait(false);
            return content.ToArray();
        }
        catch (Exception exception) when (IsFailure(exception, cancellationToken))
        {
            throw DriverFailure.Retrieval($"{owner.Component} could not read an attached file.", exception);
        }
    }

    // A store of the application's own can fail with anything, a cancellation of its own among it (an HTTP timeout).
    private static bool IsFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is not MongoDBAgentFrameworkException &&
        !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private MongoDBMappingException InvalidList() =>
        new($"The list of attached files in a stored {owner.Document} of {owner.Component} is invalid.");
}
