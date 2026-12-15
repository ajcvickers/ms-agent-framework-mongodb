using Microsoft.Extensions.AI;
using MongoDB.AgentFramework.Internal.IndexManagement;
using MongoDB.AgentFramework.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Tests.RAG;

/// <summary>
/// Docker-free tests for logic a real server adds nothing to: the server-error classifiers, the index-definition builder
/// and comparers (pure functions of a BSON definition), and constructor argument guards. They came out of the Task 12
/// coverage pass: each pins a branch whose mutation otherwise survived the real-server suite.
/// </summary>
public sealed class MongoDBRAGCoverageTests
{
    // ---- Server-error classifiers (MongoDBSearchIndexes) ----

    [Theory]
    [InlineData(68, "", "x", true)]
    [InlineData(1, "IndexAlreadyExists", "x", true)]
    [InlineData(1, "", "Index already exists with a different definition", true)]
    [InlineData(1, "", "duplicate index names for the same collection", true)]
    [InlineData(1, "", "something else", false)]
    public void IsAlreadyExistsRecognisesCodeNameAndMessage(int code, string codeName, string message, bool expected) =>
        Assert.Equal(expected, MongoDBSearchIndexes.IsAlreadyExists(ServerErrors.CommandFailed(code, codeName, message)));

    [Theory]
    [InlineData(1, "IndexNotFound", "x", true)]
    [InlineData(1, "", "Index not found", true)]
    [InlineData(1, "", "index does not exist", true)]
    [InlineData(1, "", "something else", false)]
    public void IsNotFoundRecognisesCodeNameAndMessage(int code, string codeName, string message, bool expected) =>
        Assert.Equal(expected, MongoDBSearchIndexes.IsNotFound(ServerErrors.CommandFailed(code, codeName, message)));

    [Theory]
    [InlineData(13, "", "x", true)]
    [InlineData(1, "Unauthorized", "x", true)]
    [InlineData(1, "", "user is Not Authorized on admin", true)]
    [InlineData(1, "", "something else", false)]
    public void IsUnauthorizedRecognisesCodeNameAndMessage(int code, string codeName, string message, bool expected) =>
        Assert.Equal(expected, MongoDBSearchIndexes.IsUnauthorized(ServerErrors.CommandFailed(code, codeName, message)));

    [Fact]
    public void TheClassifiersIgnoreAnythingThatIsNotACommandFailure()
    {
        var other = new TimeoutException("not authorized, already exists, not found");

        Assert.False(MongoDBSearchIndexes.IsAlreadyExists(other));
        Assert.False(MongoDBSearchIndexes.IsNotFound(other));
        Assert.False(MongoDBSearchIndexes.IsUnauthorized(other));
    }

    // ---- Search index definition builder and comparer ----

    private static MongoDBSearchIndexDefinition SearchWithFilter(MongoDBRAGFilter filter) =>
        new("coverage_search", ["text"], filter);

    public static TheoryData<string, MongoDBRAGFilter, string> FilterMappings => new()
    {
        { "string equality", MongoDBRAGFilter.Equal("f", "a"), "token" },
        { "boolean equality", MongoDBRAGFilter.Equal("f", true), "boolean" },
        { "number equality", MongoDBRAGFilter.Equal("f", 3), "number" },
        { "date equality", MongoDBRAGFilter.Equal("f", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)), "date" },
        { "objectId equality", MongoDBRAGFilter.Equal("f", new ObjectId("0123456789abcdef01234567")), "objectId" },
        { "number range", MongoDBRAGFilter.Range("f", 1.0, 2.0), "number" },
        {
            "date range",
            MongoDBRAGFilter.Range(
                "f",
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero)),
            "date"
        },
    };

    [Theory]
    [MemberData(nameof(FilterMappings))]
    public void EveryFilterKindBuildsItsSearchTypeAndTheBuiltDefinitionIsCompatible(
        string name, MongoDBRAGFilter filter, string expectedType)
    {
        MongoDBSearchIndexDefinition definition = SearchWithFilter(filter);

        BsonDocument built = SearchIndexEquivalence.BuildDefinition(definition);

        Assert.Equal(expectedType, built["mappings"]["fields"]["f"]["type"].AsString);
        SearchIndexComparisonResult result = SearchIndexEquivalence.Compare(built, definition);
        Assert.True(result.Comparison.IsCompatible, name + ": " + string.Join("; ", result.Comparison.Mismatches));
    }

    [Theory]
    [InlineData("string equality", "string")]
    [InlineData("boolean equality", "token")]
    [InlineData("number equality", "date")]
    [InlineData("date equality", "number")]
    [InlineData("objectId equality", "token")]
    [InlineData("number range", "date")]
    [InlineData("date range", "number")]
    [InlineData("number range", "token")]
    public void AFilterFieldMappedToTheWrongTypeIsAMismatch(string filterName, string wrongType)
    {
        MongoDBRAGFilter filter = FilterMappings.Select(row => row.Data).First(row => row.Item1 == filterName).Item2;
        MongoDBSearchIndexDefinition definition = SearchWithFilter(filter);
        BsonDocument existing = new("mappings", new BsonDocument
        {
            { "dynamic", false },
            { "fields", new BsonDocument { { "text", new BsonDocument("type", "string") }, { "f", new BsonDocument("type", wrongType) } } },
        });

        SearchIndexComparisonResult result = SearchIndexEquivalence.Compare(existing, definition);

        string mismatch = Assert.Single(result.Comparison.Mismatches);
        Assert.Contains("'f'", mismatch);
        Assert.Contains("not compatible", mismatch);
    }

    [Fact]
    public void FacetTypesSatisfyRangeFiltersButNotEquality()
    {
        BsonDocument existing = new("mappings", new BsonDocument("fields", new BsonDocument
        {
            { "text", new BsonDocument("type", "string") },
            { "n", new BsonDocument("type", "numberFacet") },
            { "d", new BsonDocument("type", "dateFacet") },
        }));

        Assert.True(SearchIndexEquivalence.Compare(
            existing, new MongoDBSearchIndexDefinition("coverage_search", ["text"], MongoDBRAGFilter.Range("n", 1.0, 2.0))).Comparison.IsCompatible);
        Assert.True(SearchIndexEquivalence.Compare(
            existing,
            new MongoDBSearchIndexDefinition(
                "coverage_search", ["text"], MongoDBRAGFilter.Range("d", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)))).Comparison.IsCompatible);
        Assert.False(SearchIndexEquivalence.Compare(
            existing, new MongoDBSearchIndexDefinition("coverage_search", ["text"], MongoDBRAGFilter.Equal("n", 1))).Comparison.IsCompatible);
    }

    [Theory]
    [InlineData("a", "a.b")]
    [InlineData("a.b", "a")]
    public void ConflictingFieldPathsAreRejectedWhicheverComesFirst(string first, string second)
    {
        var definition = new MongoDBSearchIndexDefinition("coverage_search", [first, second]);

        MongoDBConfigurationException exception = Assert.Throws<MongoDBConfigurationException>(
            () => SearchIndexEquivalence.BuildDefinition(definition));

        Assert.Contains("conflicts", exception.Message);
    }

    [Fact]
    public void ADynamicMappingIsCompatibleButFlagsUnverifiedFilterFields()
    {
        var withFilter = SearchWithFilter(MongoDBRAGFilter.Equal("f", "a"));
        var withoutFilter = new MongoDBSearchIndexDefinition("coverage_search", ["text"]);
        BsonDocument dynamicTrue = new("mappings", new BsonDocument("dynamic", true));
        BsonDocument dynamicObject = new("mappings", new BsonDocument("dynamic", new BsonDocument("typeSet", "all")));

        SearchIndexComparisonResult boolean = SearchIndexEquivalence.Compare(dynamicTrue, withFilter);
        SearchIndexComparisonResult document = SearchIndexEquivalence.Compare(dynamicObject, withFilter);
        SearchIndexComparisonResult none = SearchIndexEquivalence.Compare(dynamicTrue, withoutFilter);

        Assert.True(boolean.Comparison.IsCompatible);
        Assert.True(boolean.DynamicMappingFieldsUnverified);
        Assert.True(document.Comparison.IsCompatible);
        Assert.True(document.DynamicMappingFieldsUnverified);
        Assert.True(none.Comparison.IsCompatible);
        Assert.False(none.DynamicMappingFieldsUnverified);
    }

    [Fact]
    public void DynamicFalseOrAnUnrecognisedDynamicShapeIsNotTreatedAsDynamic()
    {
        var definition = new MongoDBSearchIndexDefinition("coverage_search", ["text"]);
        BsonDocument dynamicFalse = new("mappings", new BsonDocument("dynamic", false));
        BsonDocument dynamicString = new("mappings", new BsonDocument("dynamic", "yes"));

        SearchIndexComparisonResult off = SearchIndexEquivalence.Compare(dynamicFalse, definition);
        SearchIndexComparisonResult odd = SearchIndexEquivalence.Compare(dynamicString, definition);

        Assert.Contains(off.Comparison.Mismatches, m => m.Contains("does not map configured field 'text'"));
        Assert.Contains(odd.Comparison.Mismatches, m => m.Contains("unrecognized 'mappings.dynamic' shape"));
        Assert.Contains(odd.Comparison.Mismatches, m => m.Contains("does not map configured field 'text'"));
    }

    [Fact]
    public void MalformedFieldMappingShapesAreReportedNotIgnored()
    {
        var scalar = new MongoDBSearchIndexDefinition("coverage_search", ["text"]);
        var mixedArray = new MongoDBSearchIndexDefinition("coverage_search", ["title"]);

        SearchIndexComparisonResult scalarResult = SearchIndexEquivalence.Compare(
            new BsonDocument("mappings", new BsonDocument("fields", new BsonDocument("text", 5))), scalar);
        SearchIndexComparisonResult arrayResult = SearchIndexEquivalence.Compare(
            new BsonDocument("mappings", new BsonDocument("fields", new BsonDocument(
                "title", new BsonArray { new BsonDocument("type", "string"), 7 }))),
            mixedArray);

        Assert.Contains(scalarResult.Comparison.Mismatches, m => m.Contains("unrecognized mapping shape for field 'text'"));
        Assert.Contains(arrayResult.Comparison.Mismatches, m => m.Contains("non-object entry"));
        // The valid entry of the mixed array still counts: only the malformed entry is reported.
        Assert.DoesNotContain(arrayResult.Comparison.Mismatches, m => m.Contains("does not map"));
    }

    [Fact]
    public void ADottedPathThroughANonDocumentMappingIsUnmapped()
    {
        var definition = new MongoDBSearchIndexDefinition("coverage_search", ["meta.title"]);
        BsonDocument existing = new("mappings", new BsonDocument("fields", new BsonDocument(
            "meta", new BsonDocument("type", "string"))));

        SearchIndexComparisonResult result = SearchIndexEquivalence.Compare(existing, definition);

        Assert.Contains(result.Comparison.Mismatches, m => m.Contains("does not map configured field 'meta.title'"));
    }

    [Fact]
    public void ADottedPathResolvesThroughAnArrayThatContainsADocumentMapping()
    {
        var definition = new MongoDBSearchIndexDefinition("coverage_search", ["meta.title"]);
        BsonDocument existing = new("mappings", new BsonDocument("fields", new BsonDocument(
            "meta", new BsonArray
            {
                new BsonDocument("type", "string"),
                new BsonDocument { { "type", "document" }, { "fields", new BsonDocument("title", new BsonDocument("type", "string")) } },
            })));

        Assert.True(SearchIndexEquivalence.Compare(existing, definition).Comparison.IsCompatible);
    }

    // ---- Vector index comparer ----

    [Fact]
    public void ASimilarityDifferenceIsAMismatchButAnUnspecifiedSimilarityIsNot()
    {
        BsonDocument existing = VectorDefinitionDocument(3, "euclidean");

        MongoDBIndexComparison different = VectorSearchIndexEquivalence.Compare(
            existing, new MongoDBVectorSearchIndexDefinition("v", "embedding", 3, "cosine"));
        MongoDBIndexComparison unspecified = VectorSearchIndexEquivalence.Compare(
            existing, new MongoDBVectorSearchIndexDefinition("v", "embedding", 3));

        string mismatch = Assert.Single(different.Mismatches);
        Assert.Contains("similarity 'euclidean'; expected 'cosine'", mismatch);
        Assert.True(unspecified.IsCompatible);
    }

    [Fact]
    public void AMissingVectorFieldDimensionDifferenceAndMissingFilterFieldAreEachReported()
    {
        MongoDBIndexComparison missingField = VectorSearchIndexEquivalence.Compare(
            VectorDefinitionDocument(3, "cosine"), new MongoDBVectorSearchIndexDefinition("v", "other", 3));
        MongoDBIndexComparison dimensions = VectorSearchIndexEquivalence.Compare(
            VectorDefinitionDocument(4, "cosine"), new MongoDBVectorSearchIndexDefinition("v", "embedding", 3));
        MongoDBIndexComparison filters = VectorSearchIndexEquivalence.Compare(
            VectorDefinitionDocument(3, "cosine"),
            new MongoDBVectorSearchIndexDefinition("v", "embedding", 3, filterFieldPaths: ["tenant_id"]));

        Assert.Contains("does not map configured field 'other'", Assert.Single(missingField.Mismatches));
        Assert.Contains("has 4 dimensions; expected 3", Assert.Single(dimensions.Mismatches));
        Assert.Contains("does not map required filter field 'tenant_id'", Assert.Single(filters.Mismatches));
    }

    private static BsonDocument VectorDefinitionDocument(int dimensions, string similarity) =>
        new("fields", new BsonArray
        {
            new BsonDocument
            {
                { "type", "vector" }, { "path", "embedding" }, { "numDimensions", dimensions }, { "similarity", similarity },
            },
        });

    // ---- Constructor argument guards ----

    [Fact]
    public void ProviderConstructorsRejectANullDatabaseCollectionOrClient()
    {
        var generator = new RecordingEmbeddingGenerator();
        var vector = new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn };
        var fullText = new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.FullText };

        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider((IMongoDatabase)null!, "c", generator, 3, vector));
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider((IMongoClient)null!, "d", "c", generator, 3, vector));
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider((IMongoCollection<BsonDocument>)null!, generator, 3, vector));
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider((IMongoDatabase)null!, "c", fullText));
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider((IMongoClient)null!, "d", "c", fullText));
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGProvider((IMongoCollection<BsonDocument>)null!, fullText));
    }

    [Fact]
    public void ProviderConstructorRejectsANullEmbeddingGenerator()
    {
        var vector = new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn };
        using var client = new MongoClient("mongodb://localhost:1");
        IMongoCollection<BsonDocument> collection = client.GetDatabase("d").GetCollection<BsonDocument>("c");

        Assert.Throws<ArgumentNullException>(
            () => new MongoDBRAGProvider(collection, (IEmbeddingGenerator<string, Embedding<float>>)null!, 3, vector));
    }

    [Fact]
    public void IndexManagerConstructorsRejectANullDatabaseCollectionOrClient()
    {
        var vectorDefinition = new MongoDBVectorSearchIndexDefinition("v", "embedding", 3);

        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGIndexManager((IMongoDatabase)null!, "c", vectorDefinition));
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGIndexManager((IMongoClient)null!, "d", "c", vectorDefinition));
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGIndexManager((IMongoCollection<BsonDocument>)null!, vectorDefinition));
    }

    [Fact]
    public async Task ConnectionStringConstructorsBuildWorkingOwnedObjectsWithoutContactingTheServer()
    {
        // A MongoClient connects lazily, so these construct and dispose with no server (the unreachable port is never used).
        const string connectionString = "mongodb://localhost:1";
        var generator = new RecordingEmbeddingGenerator();
        var vector = new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.VectorAnn };
        var fullText = new MongoDBRAGProviderOptions { SearchMode = MongoDBSearchMode.FullText };
        var vectorDefinition = new MongoDBVectorSearchIndexDefinition("v", "embedding", 3);
        var searchDefinition = new MongoDBSearchIndexDefinition("s", ["text"]);
        using var databaseClient = new MongoClient(connectionString);
        IMongoDatabase database = databaseClient.GetDatabase("d");
        MongoClient? vectorClient = null;
        MongoClient? fullTextClient = null;

        await using var vectorProvider = new MongoDBRAGProvider(
            connectionString, "d", "c", generator, 3, vector, logger: null,
            clientFactory: _ => vectorClient = new MongoClient(connectionString));
        await using var fullTextProvider = new MongoDBRAGProvider(
            connectionString, "d", "c", fullText, logger: null,
            clientFactory: _ => fullTextClient = new MongoClient(connectionString));
        await using var manager = new MongoDBRAGIndexManager(connectionString, "d", "c", vectorDefinition, searchDefinition);
        await using var loggedManager = new MongoDBRAGIndexManager(
            connectionString, "d", "c", vectorDefinition, searchDefinition, logger: null);
        await using var databaseManager = new MongoDBRAGIndexManager(database, "c", vectorDefinition, searchDefinition);

        Assert.Same(vectorDefinition, manager.VectorDefinition);
        Assert.Same(searchDefinition, loggedManager.SearchDefinition);
        Assert.Same(vectorDefinition, databaseManager.VectorDefinition);

        // Each provider owns the client it built and disposes it; a disposed MongoClient refuses any further use.
        Assert.True(vectorProvider.OwnsClient);
        Assert.True(fullTextProvider.OwnsClient);
        await vectorProvider.DisposeAsync();
        await fullTextProvider.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => vectorClient!.GetDatabase("d"));
        Assert.Throws<ObjectDisposedException>(() => fullTextClient!.GetDatabase("d"));
    }

    [Fact]
    public void ContextProviderRejectsANullProvider() =>
        Assert.Throws<ArgumentNullException>(() => new MongoDBRAGContextProvider(null!));
}
