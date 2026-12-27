using MongoDB.Bson;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// Whether a document is one that a filter would find, as the server's <c>$match</c> decides it. It is for a document that
/// is about to be written, which no search can be asked about yet.
/// </summary>
internal static class RAGFilterMatcher
{
    public static bool Matches(BsonDocument document, MongoDBSearchFilter filter) => filter switch
    {
        MongoDBSearchFilter.EqualityFilter equality =>
            ValuesAt(document, equality.FieldPath).Any(value => Same(value, equality.Value)) != equality.Negate,
        MongoDBSearchFilter.MembershipFilter membership =>
            ValuesAt(document, membership.FieldPath).Any(value => membership.Values.Any(wanted => Same(value, wanted))) !=
            membership.Negate,
        // Each bound can be met by a different element of an array.
        MongoDBSearchFilter.RangeFilter range =>
            (range.Minimum is not { } minimum || ValuesAt(document, range.FieldPath).Any(value =>
                Comparable(value, minimum) && value.CompareTo(minimum) >= (range.MinimumInclusive ? 0 : 1))) &&
            (range.Maximum is not { } maximum || ValuesAt(document, range.FieldPath).Any(value =>
                Comparable(value, maximum) && value.CompareTo(maximum) <= (range.MaximumInclusive ? 0 : -1))),
        MongoDBSearchFilter.LogicalFilter { Operator: MongoDBSearchFilter.LogicalOperator.And } and =>
            and.Operands.All(operand => Matches(document, operand)),
        MongoDBSearchFilter.LogicalFilter or => or.Operands.Any(operand => Matches(document, operand)),
        _ => false,
    };

    // What a filter value is compared with: what is at the path, and each element where that or a step to it is an array.
    private static IEnumerable<BsonValue> ValuesAt(BsonDocument document, string path)
    {
        IEnumerable<BsonValue> current = [document];
        foreach (string segment in path.Split('.'))
        {
            current = current.SelectMany(Elements).OfType<BsonDocument>()
                .Where(element => element.Contains(segment))
                .Select(element => element[segment]);
        }

        return current.SelectMany(Elements);

        static IEnumerable<BsonValue> Elements(BsonValue value) => value is BsonArray array ? array : [value];
    }

    private static bool Comparable(BsonValue value, BsonValue other) =>
        value.IsNumeric && other.IsNumeric || value.BsonType == other.BsonType;

    private static bool Same(BsonValue value, BsonValue wanted) =>
        value.IsNumeric && wanted.IsNumeric ? value.CompareTo(wanted) == 0 : value.Equals(wanted);
}
