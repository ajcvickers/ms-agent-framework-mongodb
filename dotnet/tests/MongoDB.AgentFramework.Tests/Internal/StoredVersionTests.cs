using MongoDB.AgentFramework.Internal;
using MongoDB.Bson;

namespace MongoDB.AgentFramework.Tests.Internal;

public sealed class StoredVersionTests
{
    [Fact]
    public void TheSupportedVersionIsAccepted() =>
        StoredVersion.Require(new BsonDocument("schema_version", 6), 6, "A document", "Delete it.");

    [Fact]
    public void ANewerVersionSaysToUpdateThePackage() =>
        Assert.Equal(
            "A document has schema_version 7, but this version of MongoDB.AgentFramework reads 6. " +
            "A newer version of the package wrote it: update the package.",
            Message(new BsonDocument("schema_version", 7)));

    [Fact]
    public void AnOlderVersionSaysWhatToDoWithTheDocument() =>
        Assert.Equal(
            "A document has schema_version 5, but this version of MongoDB.AgentFramework reads 6. " +
            "An older version of the package wrote it, and there is no migration. Delete it.",
            Message(new BsonDocument("schema_version", 5)));

    [Fact]
    public void AMissingVersionOrAnotherTypeIsNoVersion()
    {
        const string Expected =
            "A document has no valid schema_version; this version of MongoDB.AgentFramework reads 6. Delete it.";
        Assert.Equal(Expected, Message([]));
        Assert.Equal(Expected, Message(new BsonDocument("schema_version", 6L)));
        Assert.Equal(Expected, Message(new BsonDocument("schema_version", 6.0)));
        Assert.Equal(Expected, Message(new BsonDocument("schema_version", BsonNull.Value)));
    }

    private static string Message(BsonDocument document) =>
        Assert.Throws<MongoDBMappingException>(() => StoredVersion.Require(document, 6, "A document", "Delete it.")).Message;
}
