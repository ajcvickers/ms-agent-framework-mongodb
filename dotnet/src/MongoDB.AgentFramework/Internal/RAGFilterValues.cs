using MongoDB.Bson;

namespace MongoDB.AgentFramework.Internal;

internal static class RAGFilterValues
{
    public static BsonValue ToBsonValue(object value, string paramName)
    {
        if (value is null)
        {
            throw new ArgumentException($"{paramName} must not contain a null value.");
        }

        return value switch
        {
            string text => new BsonString(text),
            bool flag => new BsonBoolean(flag),
            int int32 => new BsonInt32(int32),
            long int64 => new BsonInt64(int64),
            double float64 => new BsonDouble(float64),
            DateTime dateTime => new BsonDateTime(dateTime.ToUniversalTime()),
            DateTimeOffset dateTimeOffset => new BsonDateTime(dateTimeOffset.UtcDateTime),
            ObjectId objectId => new BsonObjectId(objectId),
            Guid guid => new BsonBinaryData(guid, GuidRepresentation.Standard),
            _ => throw new ArgumentException(
                $"{paramName} type '{value.GetType().Name}' is not a supported filter value type."),
        };
    }
}
