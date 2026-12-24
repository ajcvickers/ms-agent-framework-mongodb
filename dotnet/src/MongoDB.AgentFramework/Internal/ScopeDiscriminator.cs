using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// The hash of an authorization scope that every History and Session Store document carries: SHA-256, in lowercase hex,
/// of the dimensions as canonical JSON. Python writes the same value, and it is part of stored document ids, so its
/// input must never change.
/// </summary>
internal static class ScopeDiscriminator
{
    public static string Create(string? tenantId, string applicationId, string agentId, string? userId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(
            stream,
            new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("dimensions");
            writer.WriteStartObject();
            // WriteString writes a null value as JSON null.
            writer.WriteString("agent_id", agentId);
            writer.WriteString("application_id", applicationId);
            writer.WriteString("tenant_id", tenantId);
            writer.WriteString("user_id", userId);
            writer.WriteEndObject();
            writer.WriteNumber("version", 1);
            writer.WriteEndObject();
        }

        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }
}
