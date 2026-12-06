using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LinKit.Json;

/// <summary>
/// Converts a <see cref="JsonNode"/> into a <see cref="JsonDocument"/> without the
/// <c>ToJsonString()</c> + re-parse round trip (which allocated a UTF-16 string plus its UTF-8 copy for every
/// conversion).
/// </summary>
internal static class JsonNodeAdapter
{
    public static JsonDocument ToDocument(JsonNode? node)
    {
        if (node is null)
            return JsonDocument.Parse("null");

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            node.WriteTo(writer);
        }

        // The document keeps a reference to the buffer's memory, so it stays valid for the document's lifetime.
        return JsonDocument.Parse(buffer.WrittenMemory);
    }
}
