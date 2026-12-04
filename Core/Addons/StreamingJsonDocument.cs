using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stremio.Networking;

/// <summary>
/// Minimal JSON tree built directly with <see cref="Utf8JsonReader"/>.
/// The Xbox NativeAOT runtime can stall inside JsonDocument.Parse for addon
/// payloads, while the forward-only reader is reliable. This wrapper exposes
/// only the JsonElement-shaped operations needed by the addon protocol parser.
/// </summary>
internal sealed class StreamingJsonDocument : IDisposable
{
    /// <summary>
    /// The most values one document may hold. A 16 MiB response at this
    /// density averages 8 bytes per value; the densest real payload, the
    /// account library, averages about 19.
    /// </summary>
    public const int MaximumValues = 2_000_000;

    private StreamingJsonDocument(StreamingJsonElement rootElement)
    {
        RootElement = rootElement;
    }

    public StreamingJsonElement RootElement { get; }

    public static StreamingJsonDocument Parse(string json)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(
            utf8,
            new JsonReaderOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        if (!reader.Read())
            throw new JsonException("JSON input is empty.");

        int remainingValues = MaximumValues;
        StreamingJsonElement root = StreamingJsonElement.ParseValue(ref reader, utf8, ref remainingValues);
        if (reader.Read())
            throw new JsonException("JSON input contains multiple root values.");
        return new StreamingJsonDocument(root);
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// One value of a <see cref="StreamingJsonDocument"/>. Every element of a
/// document refers to its slice of the one parsed UTF-8 buffer, so the raw
/// text of a subtree is not copied until it is asked for.
/// </summary>
internal sealed class StreamingJsonElement
{
    private static readonly StreamingJsonElement Missing = Literal(JsonValueKind.Undefined, []);
    private static readonly StreamingJsonElement TrueLiteral = Literal(JsonValueKind.True, "true"u8.ToArray());
    private static readonly StreamingJsonElement FalseLiteral = Literal(JsonValueKind.False, "false"u8.ToArray());
    private static readonly StreamingJsonElement NullLiteral = Literal(JsonValueKind.Null, "null"u8.ToArray());
    public static StreamingJsonElement EmptyObject { get; } = Literal(JsonValueKind.Object, "{}"u8.ToArray());

    // Null for an object without properties or an array without items.
    private readonly Dictionary<string, StreamingJsonElement>? properties;
    private readonly List<StreamingJsonElement>? items;
    private readonly string? stringValue;
    private readonly byte[] source;
    private readonly int start;
    private readonly int length;

    private StreamingJsonElement(
        JsonValueKind valueKind,
        byte[] source,
        int start,
        int length,
        string? stringValue,
        Dictionary<string, StreamingJsonElement>? properties,
        List<StreamingJsonElement>? items)
    {
        ValueKind = valueKind;
        this.source = source;
        this.start = start;
        this.length = length;
        this.stringValue = stringValue;
        this.properties = properties;
        this.items = items;
    }

    public JsonValueKind ValueKind { get; }

    public string? GetString() =>
        ValueKind == JsonValueKind.String ? stringValue : null;

    public string GetRawText() => Encoding.UTF8.GetString(source, start, length);

    /// <summary>The value's JSON text as it appears in the parsed document.</summary>
    public ReadOnlyMemory<byte> GetRawUtf8() => new(source, start, length);

    public bool TryGetProperty(
        string propertyName,
        out StreamingJsonElement element)
    {
        if (properties is not null &&
            properties.TryGetValue(propertyName, out StreamingJsonElement? found))
        {
            element = found;
            return true;
        }

        element = Missing;
        return false;
    }

    public IEnumerable<StreamingJsonElement> EnumerateArray() =>
        items ?? (IEnumerable<StreamingJsonElement>)Array.Empty<StreamingJsonElement>();

    public IEnumerable<StreamingJsonProperty> EnumerateObject()
    {
        if (properties is null)
            yield break;
        foreach (KeyValuePair<string, StreamingJsonElement> property in properties)
            yield return new StreamingJsonProperty(property.Key, property.Value);
    }

    public void WriteTo(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        switch (ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (StreamingJsonProperty property in EnumerateObject())
                    property.WriteTo(writer);
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (StreamingJsonElement item in EnumerateArray())
                    item.WriteTo(writer);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(stringValue);
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(source.AsSpan(start, length), skipInputValidation: false);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw new InvalidOperationException("Cannot write an undefined JSON value.");
        }
    }

    public bool TryGetInt32(out int value)
    {
        value = default;
        return ValueKind == JsonValueKind.Number &&
            int.TryParse(source.AsSpan(start, length), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    public bool TryGetInt64(out long value)
    {
        value = default;
        return ValueKind == JsonValueKind.Number &&
            long.TryParse(source.AsSpan(start, length), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    public bool TryGetDouble(out double value)
    {
        value = default;
        return ValueKind == JsonValueKind.Number &&
            double.TryParse(source.AsSpan(start, length), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    internal static StreamingJsonElement ParseValue(
        ref Utf8JsonReader reader,
        byte[] utf8,
        ref int remainingValues)
    {
        if (--remainingValues < 0)
            throw new JsonException("JSON input has too many values.");
        int start = checked((int)reader.TokenStartIndex);
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                Dictionary<string, StreamingJsonElement>? values = null;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        throw new JsonException("Expected a JSON property name.");
                    string name = reader.GetString() ?? string.Empty;
                    if (!reader.Read())
                        throw new JsonException("JSON property is missing its value.");
                    StreamingJsonElement value = ParseValue(ref reader, utf8, ref remainingValues);
                    values ??= new Dictionary<string, StreamingJsonElement>(StringComparer.Ordinal);
                    values[name] = value;
                }
                if (reader.TokenType != JsonTokenType.EndObject)
                    throw new JsonException("JSON object is incomplete.");
                return new StreamingJsonElement(
                    JsonValueKind.Object,
                    utf8,
                    start,
                    checked((int)reader.BytesConsumed) - start,
                    stringValue: null,
                    values,
                    items: null);
            }
            case JsonTokenType.StartArray:
            {
                List<StreamingJsonElement>? values = null;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    StreamingJsonElement value = ParseValue(ref reader, utf8, ref remainingValues);
                    (values ??= []).Add(value);
                }
                if (reader.TokenType != JsonTokenType.EndArray)
                    throw new JsonException("JSON array is incomplete.");
                return new StreamingJsonElement(
                    JsonValueKind.Array,
                    utf8,
                    start,
                    checked((int)reader.BytesConsumed) - start,
                    stringValue: null,
                    properties: null,
                    values);
            }
            case JsonTokenType.String:
                return new StreamingJsonElement(
                    JsonValueKind.String,
                    utf8,
                    start,
                    checked((int)reader.BytesConsumed) - start,
                    reader.GetString(),
                    properties: null,
                    items: null);
            case JsonTokenType.Number:
                return new StreamingJsonElement(
                    JsonValueKind.Number,
                    utf8,
                    start,
                    checked((int)reader.BytesConsumed) - start,
                    stringValue: null,
                    properties: null,
                    items: null);
            case JsonTokenType.True:
                return TrueLiteral;
            case JsonTokenType.False:
                return FalseLiteral;
            case JsonTokenType.Null:
                return NullLiteral;
            default:
                throw new JsonException($"Unexpected JSON token {reader.TokenType}.");
        }
    }

    private static StreamingJsonElement Literal(JsonValueKind kind, byte[] text) =>
        new(kind, text, 0, text.Length, stringValue: null, properties: null, items: null);
}

internal readonly record struct StreamingJsonProperty(
    string Name,
    StreamingJsonElement Value)
{
    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WritePropertyName(Name);
        Value.WriteTo(writer);
    }
}
