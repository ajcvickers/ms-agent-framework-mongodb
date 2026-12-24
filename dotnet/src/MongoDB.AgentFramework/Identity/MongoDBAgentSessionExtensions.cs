using System.Text.Json;
using Microsoft.Agents.AI;

namespace MongoDB.AgentFramework;

/// <summary>Sets and reads the <see cref="MongoDBSessionIdentity"/> of an agent session.</summary>
public static class MongoDBAgentSessionExtensions
{
    private const string StateKey = "mongodb_session_identity";

    /// <summary>
    /// Says whose conversation the session is, for every MongoDB provider of the agents that run with it. It replaces an
    /// identity set before.
    /// </summary>
    /// <remarks>
    /// The identity is part of the session's state, so it is serialized with the session.
    /// <see cref="MongoDBAgentSessionStore"/> replaces the stored user and tenant with its caller's when it loads a session. After
    /// restoring a session any other way, call this again with the authenticated caller's identity, or whoever wrote the
    /// stored session decides whose data is read.
    /// </remarks>
    public static void SetMongoDBIdentity(this AgentSession session, MongoDBSessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(identity);
        session.StateBag.SetValue(StateKey, identity);
    }

    /// <summary>Gets the identity set on the session, or <see langword="null"/> when there is none.</summary>
    /// <exception cref="MongoDBConfigurationException">The session holds an identity that cannot be read.</exception>
    public static MongoDBSessionIdentity? GetMongoDBIdentity(this AgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        try
        {
            return session.StateBag.TryGetValue(StateKey, out MongoDBSessionIdentity? identity) ? identity : null;
        }
        catch (Exception exception) when (
            exception is JsonException or InvalidOperationException or NotSupportedException
                or MongoDBConfigurationException)
        {
            throw new MongoDBConfigurationException(
                "The session's stored MongoDB identity cannot be read. Call session.SetMongoDBIdentity(...) to replace it.",
                exception);
        }
    }

    /// <summary>The identity a provider's framework hook needs. Nothing is guessed when it is missing.</summary>
    internal static MongoDBSessionIdentity RequireMongoDBIdentity(this AgentSession? session, string feature) =>
        session?.GetMongoDBIdentity() ??
        throw new MongoDBConfigurationException(
            $"MongoDB {feature} cannot tell whose conversation this is: the run has no session with an identity. Call " +
            "session.SetMongoDBIdentity(new MongoDBSessionIdentity(sessionId, userId)) before the run, or load the " +
            "session through MongoDBAgentSessionStore.");
}
