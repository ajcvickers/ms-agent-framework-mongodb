using MongoDB.Bson;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// The comparison category a leaf <see cref="MongoDBSearchFilter"/> node uses, needed (independently of the field
/// path) to check operator/mapping compatibility against a Search index's static field-mapping definitions.
/// </summary>
internal enum FilterOperatorCategory
{
    /// <summary>An equality or inequality comparison (<see cref="MongoDBSearchFilter.Equal"/>/<see cref="MongoDBSearchFilter.NotEqual"/>).</summary>
    Equality,

    /// <summary>A membership or non-membership comparison (<see cref="MongoDBSearchFilter.In"/>/<see cref="MongoDBSearchFilter.NotIn"/>).</summary>
    Membership,

    /// <summary>A numeric or date range comparison (<see cref="MongoDBSearchFilter.Range(string, double?, double?, bool, bool)"/>).</summary>
    Range,
}

/// <summary>
/// The BSON value category of a leaf filter's value or values, needed to check compatibility against a Search index's
/// per-field mapping <c>type</c>: a string value requires a <c>token</c>-mapped field, never a <c>string</c>-mapped one,
/// since <c>string</c> fields are full-text analyzed and are not exact-match compatible.
/// </summary>
internal enum FilterValueCategory
{
    /// <summary>A string value, compatible only with a Search <c>token</c> mapping (not <c>string</c>).</summary>
    String,

    /// <summary>A boolean value, compatible with a Search <c>boolean</c> mapping.</summary>
    Boolean,

    /// <summary>A numeric value (32/64-bit integer or double), compatible with a Search <c>number</c> mapping.</summary>
    Number,

    /// <summary>A date/time value, compatible with a Search <c>date</c> mapping.</summary>
    Date,

    /// <summary>An <see cref="ObjectId"/> value, compatible with a Search <c>objectId</c> mapping.</summary>
    ObjectId,

    /// <summary>A UUID (binary subtype 4) value, compatible with a Search <c>uuid</c> mapping.</summary>
    Uuid,
}

/// <summary>Computes the <see cref="FilterValueCategory"/> of a concrete <see cref="BsonValue"/>.</summary>
internal static class BsonValueCategories
{
    /// <summary>
    /// Categorizes <paramref name="value"/>. Every BSON type <see cref="RAGFilterValues.ToBsonValue"/> can ever
    /// produce is covered; any other type (unreachable through the public <see cref="MongoDBSearchFilter"/> API
    /// today, but defended against for any future internal construction path) throws
    /// <see cref="MongoDBConfigurationException"/> rather than silently miscategorizing it.
    /// </summary>
    public static FilterValueCategory Of(BsonValue value) => value switch
    {
        BsonString => FilterValueCategory.String,
        BsonBoolean => FilterValueCategory.Boolean,
        BsonInt32 or BsonInt64 or BsonDouble => FilterValueCategory.Number,
        BsonDateTime => FilterValueCategory.Date,
        BsonObjectId => FilterValueCategory.ObjectId,
        BsonBinaryData { SubType: BsonBinarySubType.UuidStandard } =>
            FilterValueCategory.Uuid,
        _ => throw new MongoDBConfigurationException(
            $"Filter values of BSON type '{value.BsonType}' are not supported."),
    };

}

/// <summary>
/// A single field path, the operator category a mandatory filter uses against it, and the BSON value category of the
/// value(s) compared against it.
/// </summary>
internal readonly record struct FilterFieldReference(
    string FieldPath,
    FilterOperatorCategory Category,
    FilterValueCategory ValueCategory);

/// <summary>
/// Extracts an immutable, de-duplicated list of the field paths, operator categories, and value categories a
/// <see cref="MongoDBSearchFilter"/> tree references, used by Hybrid's capability validation to check that every
/// mandatory-filter field is actually configured (as a Vector Search <c>filter</c> field, and as an
/// operator-and-value-type-compatible Search mapping) rather than only translatable.
/// </summary>
internal static class RAGFilterFieldReferences
{
    public static IReadOnlyList<FilterFieldReference> Enumerate(MongoDBSearchFilter? filter)
    {
        if (filter is null)
        {
            return [];
        }

        var references = new List<FilterFieldReference>();
        Collect(filter, references);
        return [.. references.Distinct()];
    }

    private static void Collect(MongoDBSearchFilter filter, List<FilterFieldReference> references)
    {
        switch (filter)
        {
            case MongoDBSearchFilter.EqualityFilter equality:
                references.Add(new FilterFieldReference(
                    equality.FieldPath, FilterOperatorCategory.Equality, BsonValueCategories.Of(equality.Value)));
                break;
            case MongoDBSearchFilter.MembershipFilter membership:
                references.Add(new FilterFieldReference(
                    membership.FieldPath, FilterOperatorCategory.Membership, BsonValueCategories.Of(membership.Values[0])));
                break;
            case MongoDBSearchFilter.RangeFilter range:
                // RangeFilter's constructor guarantees Minimum and Maximum share the same value category when
                // both are present, so whichever bound exists (at least one is guaranteed) determines the
                // category.
                references.Add(new FilterFieldReference(
                    range.FieldPath,
                    FilterOperatorCategory.Range,
                    BsonValueCategories.Of(range.Minimum ?? range.Maximum!)));
                break;
            case MongoDBSearchFilter.LogicalFilter logical:
                foreach (MongoDBSearchFilter operand in logical.Operands)
                {
                    Collect(operand, references);
                }

                break;
        }
    }
}
