using System.Security.Cryptography;

namespace MongoDB.AgentFramework.Tests.Persistence;

/// <summary>
/// A fixed, deterministic (never randomly regenerated) 32-byte test signing key satisfying
/// <see cref="MongoDBCheckpointStoreOptions.ContinuationTokenSigningKey"/>'s minimum-length requirement,
/// shared by every test that only needs *a* valid key rather than testing key validation itself. Deterministic
/// so token/signature assertions across test runs are reproducible; never used outside this test project.
/// </summary>
internal static class CheckpointStoreTestSigningKey
{
    public static byte[] Bytes { get; } = SHA256.HashData("mongodb-agentframework-checkpoint-store-tests"u8.ToArray());
}
