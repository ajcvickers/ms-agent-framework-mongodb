using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;

namespace MongoDB.AgentFramework;

/// <summary>Sets and reads the <see cref="MongoDBSessionIdentity"/> of an agent session.</summary>
public static class MongoDBAgentSessionExtensions
{
    private const string StateKey = "mongodb_session_identity";

    // The identity objects that SetMongoDBIdentity was given. One read back from stored state is a new object, so it is
    // not here. A table rather than a property, which the stored state could claim to have.
    private static readonly ConditionalWeakTable<MongoDBSessionIdentity, object> Set = new();

    /// <summary>
    /// Says whose conversation the session is, for every MongoDB provider of the agents that run with it. It replaces an
    /// identity set before.
    /// </summary>
    /// <remarks>
    /// The identity is part of the session's state, so it is serialized with the session, but a provider does not act on
    /// one that was only read back: whoever wrote the stored session would decide whose data is read.
    /// <see cref="MongoDBAgentSessionStore"/> sets it, with its caller's user and tenant, on every session it loads. After
    /// restoring a session any other way, call this again with the authenticated caller's identity, or set the provider
    /// options' <c>TrustStoredIdentity</c> where only you can write the stored state.
    /// </remarks>
    public static void SetMongoDBIdentity(this AgentSession session, MongoDBSessionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(identity);
        Set.GetValue(identity, static _ => new object());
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
                or ArgumentException)
        {
            throw new InvalidOperationException(
                "The session's stored MongoDB identity cannot be read. Call session.SetMongoDBIdentity(...) to replace it.",
                exception);
        }
    }

    /// <summary>
    /// The identity a provider's framework hook needs. Nothing is guessed when it is missing, and one that only came back
    /// with stored state is used only when <paramref name="trustStored"/> says so.
    /// </summary>
    internal static MongoDBSessionIdentity RequireMongoDBIdentity(
        this AgentSession? session,
        string feature,
        bool trustStored)
    {
        MongoDBSessionIdentity identity = session?.GetMongoDBIdentity() ??
            throw new InvalidOperationException(
                $"MongoDB {feature} cannot tell whose conversation this is: the run has no session with an identity. Call " +
                "session.SetMongoDBIdentity(new MongoDBSessionIdentity(sessionId, userId)) before the run, or load the " +
                "session through MongoDBAgentSessionStore.");
        if (!trustStored && !Set.TryGetValue(identity, out _))
        {
            throw new InvalidOperationException(
                $"MongoDB {feature} does not act on the identity of a restored session: it came with the stored state, not " +
                "from your application. Call session.SetMongoDBIdentity(...) with the authenticated caller's identity, " +
                "load the session through MongoDBAgentSessionStore, or set TrustStoredIdentity on the options if only " +
                "your application can write that state.");
        }

        return identity;
    }
}
