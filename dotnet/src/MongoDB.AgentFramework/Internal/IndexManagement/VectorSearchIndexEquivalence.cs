using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MongoDB.AgentFramework.Internal.IndexManagement;

/// <summary>
/// Pure, non-throwing semantic comparison between an inspected Vector Search index definition and an expected
/// <see cref="MongoDBVectorSearchIndexDefinition"/>. Shared by <see cref="MongoDBMemoryProvider"/>'s existing
/// validate/ensure methods and <see cref="MongoDBRetriever"/>'s Vector Search and Hybrid vector-branch
/// validation, so this
/// comparison is implemented exactly once (docs/spec/features/index-management.md's shared internal index manager
/// requirement). Comparison is order-insensitive over the <c>fields</c> array and tolerates unrelated extra
/// fields/keys the server may add.
/// </summary>
internal static class VectorSearchIndexEquivalence
{
    /// <summary>
    /// Compares <paramref name="definition"/> (an inspected index's <c>latestDefinition</c>/<c>definition</c>
    /// document) against <paramref name="expected"/>. <paramref name="expected"/>'s <see cref="MongoDBVectorSearchIndexDefinition.Similarity"/>
    /// being <see langword="null"/> skips the similarity comparison entirely, matching callers (Hybrid's vector
    /// branch) that intentionally do not require a specific similarity metric.
    /// With <paramref name="filterFieldsOnly"/>, which is what a search asks, only the filter fields are looked at.
    /// </summary>
    public static MongoDBIndexComparison Compare(
        BsonDocument definition, MongoDBVectorSearchIndexDefinition expected, bool filterFieldsOnly = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(expected);

        BsonDocument[] fields = [.. definition.GetValue("fields", new BsonArray())
            .AsBsonArray.Where(static value => value.IsBsonDocument)
            .Select(static value => value.AsBsonDocument)];
        string fieldType = FieldType(expected);
        BsonDocument? vectorField = fields.FirstOrDefault(
            field => field.GetValue("type", "") == fieldType &&
                     field.GetValue("path", "").AsString == expected.VectorFieldName);

        var mismatches = new List<string>();
        if (!filterFieldsOnly && vectorField is null)
        {
            mismatches.Add(
                $"Vector Search index '{expected.IndexName}' does not map configured field " +
                $"'{expected.VectorFieldName}' as type '{fieldType}'.");
        }
        else if (!filterFieldsOnly && vectorField is not null)
        {
            // Only an index that embeds may leave these two out, and then the model decides.
            string dimensions = vectorField.TryGetValue("numDimensions", out BsonValue? declared)
                ? declared.ToInt32().ToString(CultureInfo.InvariantCulture)
                : "default";
            if (expected.VectorDimensions is { } required &&
                dimensions != required.ToString(CultureInfo.InvariantCulture))
            {
                mismatches.Add(
                    $"Vector Search index '{expected.IndexName}' field '{expected.VectorFieldName}' has " +
                    $"{dimensions} dimensions; expected {required}.");
            }

            string similarity = vectorField.GetValue("similarity", "default").AsString;
            if (expected.Similarity is not null && similarity != expected.Similarity)
            {
                mismatches.Add(
                    $"Vector Search index '{expected.IndexName}' field '{expected.VectorFieldName}' has " +
                    $"similarity '{similarity}'; expected '{expected.Similarity}'.");
            }

            string model = vectorField.GetValue("model", "").ToString()!;
            if (expected.AutoEmbedModel is not null && model != expected.AutoEmbedModel)
            {
                mismatches.Add(
                    $"Vector Search index '{expected.IndexName}' embeds field '{expected.VectorFieldName}' with the " +
                    $"model '{model}'; expected '{expected.AutoEmbedModel}'.");
            }
        }

        string[] declaredFilterPaths = [.. fields
            .Where(static field => field.GetValue("type", "") == "filter")
            .Select(static field => field.GetValue("path", "").AsString)];
        foreach (string required in expected.FilterFieldPaths)
        {
            if (!declaredFilterPaths.Contains(required, StringComparer.Ordinal))
            {
                mismatches.Add(
                    $"Vector Search index '{expected.IndexName}' does not map required filter field " +
                    $"'{required}' as type 'filter'.");
            }
        }

        // Extra declared filter fields beyond what is required, or extra top-level definition keys, are
        // compatible differences: they do not prevent the mandatory/scope filter fields this definition requires
        // from working, so they are recorded for visibility rather than treated as actionable.
        string[] extraFilterPaths = [.. declaredFilterPaths
            .Except(expected.FilterFieldPaths, StringComparer.Ordinal)];
        List<string>? compatibleDifferences = extraFilterPaths.Length == 0
            ? null
            : [.. extraFilterPaths.Select(
                path => $"Vector Search index '{expected.IndexName}' declares an additional filter field " +
                    $"'{path}' not required by this definition.")];

        return new MongoDBIndexComparison(mismatches, compatibleDifferences);
    }

    /// <summary>
    /// Checks whether <paramref name="index"/>'s reported <c>type</c> is <c>"vectorSearch"</c>, returning the
    /// actual type when it is not (for a mismatch message) or <see langword="null"/> when it matches.
    /// </summary>
    public static string? CheckIndexType(BsonDocument index)
    {
        string type = index.GetValue("type", "").AsString;
        return string.Equals(type, "vectorSearch", StringComparison.OrdinalIgnoreCase) ? null : type;
    }

    /// <summary>
    /// Checks index type, compares an already-found <paramref name="index"/> against <paramref name="expected"/>,
    /// and (when <paramref name="requireReady"/>) requires <c>READY</c>/queryable status -- throwing
    /// <see cref="MongoDBIndexMismatchException"/>/<see cref="MongoDBIndexNotReadyException"/> on failure. Shared
    /// by <see cref="MongoDBMemoryProvider"/> and <see cref="MongoDBRetriever"/> so this throw-shape is implemented exactly once.
    /// </summary>
    public static MongoDBIndexComparison Validate(
        BsonDocument index, MongoDBVectorSearchIndexDefinition expected, bool requireReady, bool filterFieldsOnly = false)
    {
        if (CheckIndexType(index) is { } actualType)
        {
            throw new MongoDBIndexMismatchException(
                $"Vector Search index '{expected.IndexName}' is not a Vector Search index (found type " +
                $"'{actualType}').");
        }

        // A terminal build failure is checked before comparing definitions (and regardless of requireReady): a
        // failed index never becomes ready on its own, so this is always an actionable, non-transient problem --
        // never something bounded polling should retry until its deadline (see MongoDBIndexFailedException).
        // The check before a search (filterFieldsOnly) lets one pass that still answers from the version before a change that
        // failed.
        if (MongoDBSearchIndexes.Classify(index) == MongoDBIndexStatus.Failed &&
            !(filterFieldsOnly && index.GetValue("queryable", false).ToBoolean()))
        {
            throw new MongoDBIndexFailedException(
                $"Vector Search index '{expected.IndexName}' build failed and requires explicit repair (update " +
                "or recreate); it will never become ready on its own.");
        }

        // A search needs the filter fields in the version that answers it, not in a newer one that is not ready or failed.
        MongoDBIndexComparison[] comparisons = filterFieldsOnly
            ? [.. MongoDBSearchIndexes.GetAnsweringDefinitions(index).Select(definition => Compare(definition, expected, true))]
            : [Compare(MongoDBSearchIndexes.GetDefinition(index), expected)];
        MongoDBIndexComparison comparison = comparisons.FirstOrDefault(static one => !one.IsCompatible) ?? comparisons[0];
        if (!comparison.IsCompatible)
        {
            throw new MongoDBIndexMismatchException(
                $"Vector Search index '{expected.IndexName}' does not match the required definition: " +
                string.Join("; ", comparison.Mismatches));
        }

        if (requireReady && MongoDBSearchIndexes.Classify(index) is not MongoDBIndexStatus.Ready)
        {
            throw new MongoDBIndexNotReadyException($"Vector Search index '{expected.IndexName}' is not queryable.");
        }

        return comparison;
    }

    private static string FieldType(MongoDBVectorSearchIndexDefinition definition) =>
        definition.AutoEmbedModel is null ? "vector" : "autoEmbed";

    /// <summary>
    /// What to report when the server refuses to create an index because of <paramref name="model"/>, or
    /// <see langword="null"/> when it refuses for another reason.
    /// </summary>
    public static MongoDBCapabilityException? UnsupportedModel(MongoException exception, string? model) =>
        model is not null &&
        exception is MongoCommandException { ErrorMessage: { } message } &&
        (message.Contains(model, StringComparison.OrdinalIgnoreCase) ||
         message.Contains("autoEmbed", StringComparison.OrdinalIgnoreCase))
            ? new MongoDBCapabilityException(
                $"The deployment cannot embed with the model '{model}' of AutoEmbedModel: automated embedding has to be " +
                "available there, with that model. See the inner exception.",
                exception)
            : null;

    /// <summary>
    /// Builds the Vector Search index definition document (the <c>fields</c> array only; the caller wraps this in
    /// a <c>CreateSearchIndexModel</c>/passes it to <c>UpdateAsync</c>) for <paramref name="definition"/>. Used by
    /// both create and update so the field shape is derived from <see cref="MongoDBVectorSearchIndexDefinition"/>
    /// exactly once.
    /// </summary>
    public static BsonDocument BuildDefinition(MongoDBVectorSearchIndexDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var field = new BsonDocument("type", FieldType(definition));
        if (definition.AutoEmbedModel is { } model)
        {
            field.Add("modality", "text");
            field.Add("path", definition.VectorFieldName);
            field.Add("model", model);
            field.Add("numDimensions", definition.VectorDimensions ?? 0, definition.VectorDimensions is not null);
            field.Add("similarity", definition.Similarity, definition.Similarity is not null);
        }
        else
        {
            field.Add("path", definition.VectorFieldName);
            field.Add("numDimensions", definition.VectorDimensions!.Value);
            field.Add("similarity", definition.Similarity ?? "cosine");
        }

        var fields = new BsonArray { field };
        fields.AddRange(definition.FilterFieldPaths.Select(
            path => new BsonDocument { { "type", "filter" }, { "path", path } }));
        return new BsonDocument("fields", fields);
    }
}
