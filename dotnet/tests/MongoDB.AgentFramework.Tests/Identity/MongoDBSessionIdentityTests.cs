using Microsoft.Agents.AI;

namespace MongoDB.AgentFramework.Tests.Identity;

/// <summary>The identity value itself, and setting it on and reading it from a session. No server is involved.</summary>
public sealed class MongoDBSessionIdentityTests
{
    [Fact]
    public void TheUserAndTheTenantAreOptional()
    {
        var identity = new MongoDBSessionIdentity("conversation");

        Assert.Equal("conversation", identity.SessionId);
        Assert.Null(identity.UserId);
        Assert.Null(identity.TenantId);
    }

    // A session id is opaque: two ids that differ only in whitespace are two conversations.
    [Fact]
    public void TheSessionIdIsKeptAsGivenAndTheUserAndTenantAreTrimmed()
    {
        var identity = new MongoDBSessionIdentity(" conversation ", " user ", " tenant ");

        Assert.Equal(" conversation ", identity.SessionId);
        Assert.Equal("user", identity.UserId);
        Assert.Equal("tenant", identity.TenantId);
        Assert.Equal(new MongoDBSessionIdentity(" conversation ", "user", "tenant"), identity);
        Assert.NotEqual(new MongoDBSessionIdentity("conversation", "user", "tenant"), identity);
    }

    // A blank user or tenant is a bug in the caller, not "no user": reading it as none would widen the scope.
    [Theory]
    [InlineData("", null, null, "sessionId")]
    [InlineData(" ", null, null, "sessionId")]
    [InlineData("s", "", null, "userId")]
    [InlineData("s", " ", null, "userId")]
    [InlineData("s", null, "", "tenantId")]
    [InlineData("s", null, " ", "tenantId")]
    public void ABlankValueIsRejected(string sessionId, string? userId, string? tenantId, string expectedName)
    {
        MongoDBConfigurationException exception = Assert.Throws<MongoDBConfigurationException>(
            () => new MongoDBSessionIdentity(sessionId, userId, tenantId));

        Assert.Contains(expectedName, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANullSessionIdIsRejected() =>
        Assert.Throws<MongoDBConfigurationException>(() => new MongoDBSessionIdentity(null!));

    [Fact]
    public void ASessionStartsWithoutAnIdentity() => Assert.Null(new TestSession().GetMongoDBIdentity());

    [Fact]
    public void TheLastIdentitySetIsTheSessionsIdentity()
    {
        var session = new TestSession();

        session.SetMongoDBIdentity(new MongoDBSessionIdentity("first", "alice", "a"));
        session.SetMongoDBIdentity(new MongoDBSessionIdentity("second", "bob"));

        Assert.Equal(new MongoDBSessionIdentity("second", "bob"), session.GetMongoDBIdentity());
    }

    [Theory]
    [InlineData("conversation", null, null)]
    [InlineData(" conversation ", "user", "tenant")]
    public void TheIdentitySurvivesTheSessionBeingSerialized(string sessionId, string? userId, string? tenantId)
    {
        var session = new TestSession();
        var identity = new MongoDBSessionIdentity(sessionId, userId, tenantId);
        session.SetMongoDBIdentity(identity);

        var restored = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        Assert.Equal(identity, restored.GetMongoDBIdentity());
    }

    [Fact]
    public void AStoredIdentityThatCannotBeReadIsReportedAndCanBeReplaced()
    {
        var session = new TestSession();
        session.StateBag.SetValue("mongodb_session_identity", new { SessionId = new[] { "not text" } });
        session = new TestSession(AgentSessionStateBag.Deserialize(session.StateBag.Serialize()));

        MongoDBConfigurationException exception =
            Assert.Throws<MongoDBConfigurationException>(() => session.GetMongoDBIdentity());
        Assert.Contains("SetMongoDBIdentity", exception.Message, StringComparison.Ordinal);

        session.SetMongoDBIdentity(new MongoDBSessionIdentity("s"));
        Assert.Equal(new MongoDBSessionIdentity("s"), session.GetMongoDBIdentity());
    }

    [Fact]
    public void NullArgumentsAreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new TestSession().SetMongoDBIdentity(null!));
        Assert.Throws<ArgumentNullException>(() => ((AgentSession)null!).SetMongoDBIdentity(new("s")));
        Assert.Throws<ArgumentNullException>(() => ((AgentSession)null!).GetMongoDBIdentity());
    }

    private sealed class TestSession : AgentSession
    {
        public TestSession()
        {
        }

        public TestSession(AgentSessionStateBag stateBag)
            : base(stateBag)
        {
        }
    }
}
