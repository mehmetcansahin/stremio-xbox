using System;
using System.Text.Json;

namespace Stremio.Networking;

internal static class JsonCatalogPageLimiter
{
    public static bool TryLimit(
        ReadOnlySpan<byte> utf8,
        int maxItems,
        out byte[]? limited)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        limited = null;
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: false, state: default);
            bool awaitingMetasArray = false;
            int metasArrayDepth = -1;
            int itemCount = 0;
            while (reader.Read())
            {
                if (metasArrayDepth < 0)
                {
                    if (reader.TokenType == JsonTokenType.PropertyName &&
                        reader.ValueTextEquals("metas"u8))
                    {
                        awaitingMetasArray = true;
                        continue;
                    }
                    if (awaitingMetasArray)
                    {
                        awaitingMetasArray = false;
                        if (reader.TokenType == JsonTokenType.StartArray)
                            metasArrayDepth = reader.CurrentDepth;
                    }
                    continue;
                }

                if (reader.TokenType == JsonTokenType.EndObject &&
                    reader.CurrentDepth == metasArrayDepth + 1 &&
                    ++itemCount >= maxItems)
                {
                    int end = checked((int)reader.BytesConsumed);
                    limited = new byte[end + 2];
                    utf8[..end].CopyTo(limited);
                    limited[end] = (byte)']';
                    limited[end + 1] = (byte)'}';
                    return true;
                }
            }
        }
        catch (JsonException)
        {
        }
        return false;
    }
}
