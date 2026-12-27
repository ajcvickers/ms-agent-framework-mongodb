using MongoDB.Bson;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// Translates a bounded <see cref="MongoDBSearchFilter"/> into a complete Vector Search match filter or a complete
/// Search compound filter. Translation is either complete for the whole filter tree or it fails with an actionable
/// <see cref="MongoDBRetrievalException"/>; it never emits a partially translated filter.
/// </summary>
internal static class RAGFilterTranslator
{
    /// <summary>
    /// Translates <paramref name="filter"/> into a <c>$vectorSearch.filter</c> match document, or <see langword="null"/>
    /// when there is no effective filter.
    /// </summary>
    public static BsonDocument? TranslateVectorFilter(MongoDBSearchFilter? filter) =>
        filter is null ? null : TranslateVectorClause(filter);

    /// <summary>
    /// Translates <paramref name="filter"/> into a <c>$search</c> compound <c>filter</c> array, or <see langword="null"/>
    /// when there is no effective filter.
    /// </summary>
    public static BsonArray? TranslateSearchFilter(MongoDBSearchFilter? filter)
    {
        if (filter is null)
        {
            return null;
        }

        // A top-level AND flattens into multiple filter-array entries because `compound.filter` already ANDs its
        // entries; this avoids an unnecessary nested `compound` wrapper for the common mandatory-filter case.
        if (filter is MongoDBSearchFilter.LogicalFilter { Operator: MongoDBSearchFilter.LogicalOperator.And } and)
        {
            return [.. and.Operands.Select(TranslateSearchClause)];
        }

        return [TranslateSearchClause(filter)];
    }

    /// <summary>
    /// Translates filters that all have to hold, or returns <see langword="null"/> when there are none. They are translated
    /// side by side rather than combined into one filter, so that the nesting limit applies to each as it was made.
    /// </summary>
    public static BsonDocument? TranslateVectorFilters(IReadOnlyList<MongoDBSearchFilter> filters) => filters.Count switch
    {
        0 => null,
        1 => TranslateVectorClause(filters[0]),
        _ => new BsonDocument("$and", new BsonArray(filters.Select(TranslateVectorClause))),
    };

    /// <inheritdoc cref="TranslateVectorFilters" />
    public static BsonArray? TranslateSearchFilters(IReadOnlyList<MongoDBSearchFilter> filters) =>
        filters.Count == 0 ? null : [.. filters.SelectMany(static filter => TranslateSearchFilter(filter)!)];

    /// <summary>
    /// The filters as an aggregation <c>$match</c>, to apply to what <c>$search</c> found, or <see langword="null"/> when
    /// none of them excludes anything. <c>$search</c> excludes nothing for a filter over a field that the index does not
    /// map for filtering, so an exclusion cannot be left to it. (A filter that only includes finds nothing then.)
    /// </summary>
    public static BsonDocument? TranslateExclusionGuard(IReadOnlyList<MongoDBSearchFilter> filters) =>
        filters.Any(Excludes) ? TranslateVectorFilters(filters) : null;

    private static bool Excludes(MongoDBSearchFilter filter) => filter switch
    {
        MongoDBSearchFilter.EqualityFilter equality => equality.Negate,
        MongoDBSearchFilter.MembershipFilter membership => membership.Negate,
        MongoDBSearchFilter.LogicalFilter logical => logical.Operands.Any(Excludes),
        _ => false,
    };

    private static BsonDocument TranslateVectorClause(MongoDBSearchFilter filter) => filter switch
    {
        MongoDBSearchFilter.EqualityFilter equality => new BsonDocument(
            equality.FieldPath,
            new BsonDocument(equality.Negate ? "$ne" : "$eq", equality.Value)),
        MongoDBSearchFilter.MembershipFilter membership => new BsonDocument(
            membership.FieldPath,
            new BsonDocument(membership.Negate ? "$nin" : "$in", new BsonArray(membership.Values))),
        MongoDBSearchFilter.RangeFilter range => new BsonDocument(range.FieldPath, VectorRangeOperators(range)),
        MongoDBSearchFilter.LogicalFilter { Operator: MongoDBSearchFilter.LogicalOperator.And } and => new BsonDocument(
            "$and",
            new BsonArray(and.Operands.Select(TranslateVectorClause))),
        MongoDBSearchFilter.LogicalFilter { Operator: MongoDBSearchFilter.LogicalOperator.Or } or => new BsonDocument(
            "$or",
            new BsonArray(or.Operands.Select(TranslateVectorClause))),
        _ => throw new MongoDBRetrievalException(
            $"Filter node '{filter.GetType().Name}' has no Vector Search translation."),
    };

    private static BsonDocument VectorRangeOperators(MongoDBSearchFilter.RangeFilter range)
    {
        var bounds = new BsonDocument();
        if (range.Minimum is { } minimum)
        {
            bounds.Add(range.MinimumInclusive ? "$gte" : "$gt", minimum);
        }

        if (range.Maximum is { } maximum)
        {
            bounds.Add(range.MaximumInclusive ? "$lte" : "$lt", maximum);
        }

        return bounds;
    }

    private static BsonDocument TranslateSearchClause(MongoDBSearchFilter filter) => filter switch
    {
        MongoDBSearchFilter.EqualityFilter { Negate: false } equality => SearchEquals(equality),
        MongoDBSearchFilter.EqualityFilter { Negate: true } equality => MustNot(SearchEquals(equality)),
        MongoDBSearchFilter.MembershipFilter { Negate: false } membership => SearchIn(membership),
        MongoDBSearchFilter.MembershipFilter { Negate: true } membership => MustNot(SearchIn(membership)),
        MongoDBSearchFilter.RangeFilter range => SearchRange(range),
        MongoDBSearchFilter.LogicalFilter { Operator: MongoDBSearchFilter.LogicalOperator.And } and => new BsonDocument(
            "compound",
            new BsonDocument("filter", new BsonArray(and.Operands.Select(TranslateSearchClause)))),
        MongoDBSearchFilter.LogicalFilter { Operator: MongoDBSearchFilter.LogicalOperator.Or } or => new BsonDocument(
            "compound",
            new BsonDocument
            {
                { "should", new BsonArray(or.Operands.Select(TranslateSearchClause)) },
                { "minimumShouldMatch", 1 },
            }),
        _ => throw new MongoDBRetrievalException(
            $"Filter node '{filter.GetType().Name}' has no Search translation."),
    };

    private static BsonDocument SearchEquals(MongoDBSearchFilter.EqualityFilter equality) => new(
        "equals",
        new BsonDocument { { "path", equality.FieldPath }, { "value", equality.Value } });

    private static BsonDocument SearchIn(MongoDBSearchFilter.MembershipFilter membership) => new(
        "in",
        new BsonDocument { { "path", membership.FieldPath }, { "value", new BsonArray(membership.Values) } });

    private static BsonDocument SearchRange(MongoDBSearchFilter.RangeFilter range)
    {
        var document = new BsonDocument { { "path", range.FieldPath } };
        if (range.Minimum is { } minimum)
        {
            document.Add(range.MinimumInclusive ? "gte" : "gt", minimum);
        }

        if (range.Maximum is { } maximum)
        {
            document.Add(range.MaximumInclusive ? "lte" : "lt", maximum);
        }

        return new BsonDocument("range", document);
    }

    private static BsonDocument MustNot(BsonDocument clause) =>
        new("compound", new BsonDocument("mustNot", new BsonArray { clause }));
}
