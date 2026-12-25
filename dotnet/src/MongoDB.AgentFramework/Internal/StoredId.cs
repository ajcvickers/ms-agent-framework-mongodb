using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MongoDB.AgentFramework.Internal;

/// <summary>
/// Makes the id of a stored document from the values that identify it: SHA-256, in lowercase hex, of the values, each as
/// its UTF-8 length (four bytes, big-endian) and its UTF-8 bytes. Because of the lengths, no value can pass for the end of
/// one and the start of another. Ids in existing databases depend on this, so it must never change.
/// </summary>
internal static class StoredId
{
    public static string Create(params string[] values) => Hash(Frame(values));

    public static string Hash(byte[] framed) => Convert.ToHexString(SHA256.HashData(framed)).ToLowerInvariant();

    public static byte[] Frame(params string[] values)
    {
        using var stream = new MemoryStream();
        foreach (string value in values)
        {
            Write(stream, value);
        }

        return stream.ToArray();
    }

    public static void Write(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
    }
}
