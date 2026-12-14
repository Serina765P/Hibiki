using System;
using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LanSpeaker.Protocol;

/// <summary>Shared strict JSON field helpers for discovery and control messages.</summary>
internal static class JsonWire
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 32,
    };

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Parses a single JSON object; malformed JSON maps to <c>badJson</c>.</summary>
    public static JsonDocument ParseDocument(ReadOnlySpan<byte> utf8, string context, int maxBytes)
    {
        if (utf8.Length > maxBytes)
        {
            throw ProtocolFormatException.BadMessage($"{context}: message exceeds {maxBytes} bytes ({utf8.Length} bytes).");
        }

        if (utf8.Length == 0)
        {
            throw ProtocolFormatException.BadJson($"{context}: empty JSON message.");
        }

        // UTF-8 must be valid and BOM-free (§1). JsonDocument defers some UTF-8
        // validation errors until GetString(), so validate strictly up front.
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
        {
            throw ProtocolFormatException.BadJson($"{context}: UTF-8 BOM is not allowed.");
        }

        try
        {
            _ = StrictUtf8.GetCharCount(utf8);
        }
        catch (DecoderFallbackException)
        {
            throw ProtocolFormatException.BadJson($"{context}: invalid UTF-8.");
        }

        try
        {
            return JsonDocument.Parse(utf8.ToArray(), DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw ProtocolFormatException.BadJson($"{context}: invalid JSON ({ex.Message}).");
        }
    }

    public static JsonElement RequireObject(JsonDocument document, string context)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw ProtocolFormatException.BadMessage($"{context}: message must be a JSON object.");
        }

        return document.RootElement;
    }

    public static string RequireType(JsonElement root, string context)
    {
        if (!root.TryGetProperty("type", out JsonElement value) || value.ValueKind != JsonValueKind.String)
        {
            throw ProtocolFormatException.BadMessage($"{context}: missing required string field 'type'.");
        }

        string? type = ReadText(value, "type", context);
        if (string.IsNullOrEmpty(type))
        {
            throw ProtocolFormatException.BadMessage($"{context}: field 'type' must not be empty.");
        }

        return type;
    }

    private static string? ReadText(JsonElement value, string name, string context)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            throw ProtocolFormatException.BadJson($"{context}: field '{name}' contains an invalid string.");
        }
    }

    public static JsonElement RequireProperty(JsonElement root, string name, string context)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
        {
            throw ProtocolFormatException.BadMessage($"{context}: missing required field '{name}'.");
        }

        return value;
    }

    public static bool TryGetOptionalProperty(JsonElement root, string name, out JsonElement value) =>
        root.TryGetProperty(name, out value);

    public static string RequireString(JsonElement root, string name, string context, int minLength = 0, int maxLength = int.MaxValue)
    {
        JsonElement value = RequireProperty(root, name, context);
        return ReadString(value, name, context, minLength, maxLength);
    }

    public static string? OptionalString(JsonElement root, string name, string context, int minLength = 0, int maxLength = int.MaxValue)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        return ReadString(value, name, context, minLength, maxLength);
    }

    private static string ReadString(JsonElement value, string name, string context, int minLength, int maxLength)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw ProtocolFormatException.BadMessage($"{context}: field '{name}' must be a string.");
        }

        string? text = ReadText(value, name, context);
        if (text is null)
        {
            throw ProtocolFormatException.BadMessage($"{context}: field '{name}' must be a string.");
        }

        if (text.Length < minLength || text.Length > maxLength)
        {
            string range = maxLength == int.MaxValue ? $"at least {minLength}" : $"{minLength}..{maxLength}";
            throw ProtocolFormatException.BadMessage(
                $"{context}: field '{name}' length {text.Length} is outside the allowed range ({range} characters).");
        }

        return text;
    }

    public static int RequireInt32(JsonElement root, string name, string context)
    {
        JsonElement value = RequireProperty(root, name, context);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
        {
            throw ProtocolFormatException.BadMessage($"{context}: field '{name}' must be an integer.");
        }

        return result;
    }

    public static uint RequireUInt32(JsonElement root, string name, string context, uint min, uint max)
    {
        JsonElement value = RequireProperty(root, name, context);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt32(out uint result) || result < min || result > max)
        {
            throw ProtocolFormatException.BadMessage($"{context}: field '{name}' must be an integer in {min}..{max}.");
        }

        return result;
    }

    public static long RequireInt64(JsonElement root, string name, string context, long min, long max)
    {
        JsonElement value = RequireProperty(root, name, context);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long result) || result < min || result > max)
        {
            throw ProtocolFormatException.BadMessage($"{context}: field '{name}' must be an integer in {min}..{max}.");
        }

        return result;
    }

    public static bool RequireBool(JsonElement root, string name, string context)
    {
        JsonElement value = RequireProperty(root, name, context);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw ProtocolFormatException.BadMessage($"{context}: field '{name}' must be a boolean."),
        };
    }

    public static double RequireNonNegativeNumber(JsonElement root, string name, string context)
    {
        JsonElement value = RequireProperty(root, name, context);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double result) || !double.IsFinite(result) || result < 0)
        {
            throw ProtocolFormatException.BadMessage($"{context}: field '{name}' must be a non-negative number.");
        }

        return result;
    }

    /// <summary>Runs <paramref name="write"/> against a fresh compact UTF-8 JSON buffer.</summary>
    public static string WriteJson(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static byte[] EncodeUtf8(string text) => Encoding.UTF8.GetBytes(text);
}
