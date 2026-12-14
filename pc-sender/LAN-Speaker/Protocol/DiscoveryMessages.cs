using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LanSpeaker.Protocol;

/// <summary>Base type for UDP discovery datagrams (§3).</summary>
public abstract record DiscoveryMessage
{
    public abstract string Type { get; }
}

public sealed record DiscoveryRequest(string DeviceId, string DeviceName, string RequestId) : DiscoveryMessage
{
    public override string Type => "discover";
}

public sealed record DiscoveryAnnounce(
    string DeviceId,
    string DeviceName,
    int ControlPort,
    int AudioPort,
    string State,
    IReadOnlyList<string> Modes,
    string RequestId) : DiscoveryMessage
{
    public override string Type => "announce";

    public bool IsStreaming => string.Equals(State, ProtocolConstants.StateStreaming, StringComparison.Ordinal);

    // Records compare list properties by reference; compare the modes by content
    // so parsed/round-tripped announces are value-equal.
    public bool Equals(DiscoveryAnnounce? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return string.Equals(DeviceId, other.DeviceId, StringComparison.Ordinal)
            && string.Equals(DeviceName, other.DeviceName, StringComparison.Ordinal)
            && ControlPort == other.ControlPort
            && AudioPort == other.AudioPort
            && string.Equals(State, other.State, StringComparison.Ordinal)
            && string.Equals(RequestId, other.RequestId, StringComparison.Ordinal)
            && Modes is not null
            && other.Modes is not null
            && Modes.SequenceEqual(other.Modes, StringComparer.Ordinal);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(DeviceId, StringComparer.Ordinal);
        hash.Add(DeviceName, StringComparer.Ordinal);
        hash.Add(ControlPort);
        hash.Add(AudioPort);
        hash.Add(State, StringComparer.Ordinal);
        hash.Add(RequestId, StringComparer.Ordinal);
        if (Modes is not null)
        {
            foreach (string mode in Modes)
            {
                hash.Add(mode, StringComparer.Ordinal);
            }
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Parsing/serialization for discovery JSON datagrams. The PC must silently ignore
/// malformed announcements, so all parse failures are reported as exceptions that
/// the discovery client catches and drops.
/// </summary>
public static class DiscoveryMessageCodec
{
    private const string Context = "discovery";

    public static DiscoveryMessage Parse(ReadOnlySpan<byte> datagram)
    {
        using JsonDocument document = JsonWire.ParseDocument(datagram, Context, ProtocolConstants.DiscoveryMaxDatagramBytes);
        JsonElement root = JsonWire.RequireObject(document, Context);
        ValidateMagic(root);
        string type = JsonWire.RequireType(root, Context);
        switch (type)
        {
            case ProtocolConstants.DiscoverType:
                return ParseRequestBody(root);
            case ProtocolConstants.AnnounceType:
                return ParseAnnounceBody(root);
            default:
                throw ProtocolFormatException.BadMessage($"discovery: unknown message type '{type}'.");
        }
    }

    public static DiscoveryRequest ParseRequest(ReadOnlySpan<byte> datagram)
    {
        using JsonDocument document = JsonWire.ParseDocument(datagram, Context, ProtocolConstants.DiscoveryMaxDatagramBytes);
        JsonElement root = JsonWire.RequireObject(document, Context);
        ValidateMagic(root);
        RequireType(root, ProtocolConstants.DiscoverType);
        return ParseRequestBody(root);
    }

    public static DiscoveryAnnounce ParseAnnounce(ReadOnlySpan<byte> datagram)
    {
        if (!TryParseAnnounce(datagram, out DiscoveryAnnounce? announce, out string? error))
        {
            throw ProtocolFormatException.BadMessage(error ?? "Invalid discovery announce.");
        }

        return announce!;
    }

    public static bool TryParseAnnounce(ReadOnlySpan<byte> datagram, out DiscoveryAnnounce? announce, out string? error)
    {
        try
        {
            using JsonDocument document = JsonWire.ParseDocument(datagram, Context, ProtocolConstants.DiscoveryMaxDatagramBytes);
            JsonElement root = JsonWire.RequireObject(document, Context);
            ValidateMagic(root);
            RequireType(root, ProtocolConstants.AnnounceType);
            announce = ParseAnnounceBody(root);
            error = null;
            return true;
        }
        catch (ProtocolFormatException ex)
        {
            announce = null;
            error = ex.Message;
            return false;
        }
    }

    public static bool TryParseRequest(ReadOnlySpan<byte> datagram, out DiscoveryRequest? request, out string? error)
    {
        try
        {
            request = ParseRequest(datagram);
            error = null;
            return true;
        }
        catch (ProtocolFormatException ex)
        {
            request = null;
            error = ex.Message;
            return false;
        }
    }

    private static void ValidateMagic(JsonElement root)
    {
        string magic = JsonWire.RequireString(root, "magic", Context, 1, 64);
        if (!string.Equals(magic, ProtocolConstants.DiscoveryMagic, StringComparison.Ordinal))
        {
            throw ProtocolFormatException.BadMessage($"discovery: bad magic '{magic}'.");
        }
    }

    private static void RequireType(JsonElement root, string expected)
    {
        string type = JsonWire.RequireType(root, Context);
        if (!string.Equals(type, expected, StringComparison.Ordinal))
        {
            throw ProtocolFormatException.BadMessage($"discovery: expected type '{expected}', got '{type}'.");
        }
    }

    private static void RequireProtocolVersion(JsonElement root)
    {
        int version = JsonWire.RequireInt32(root, "protocolVersion", Context);
        if (version != ProtocolConstants.ProtocolVersion)
        {
            throw ProtocolFormatException.BadMessage($"discovery: unsupported protocolVersion {version} (expected {ProtocolConstants.ProtocolVersion}).");
        }
    }

    private static DiscoveryRequest ParseRequestBody(JsonElement root)
    {
        RequireProtocolVersion(root);
        string deviceId = JsonWire.RequireString(root, "deviceId", Context, ProtocolConstants.DeviceIdMinLength, ProtocolConstants.DeviceIdMaxLength);
        string deviceName = JsonWire.RequireString(root, "deviceName", Context, ProtocolConstants.DeviceNameMinLength, ProtocolConstants.DeviceNameMaxLength);
        string requestId = JsonWire.RequireString(root, "requestId", Context, ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength);
        return new DiscoveryRequest(deviceId, deviceName, requestId);
    }

    private static DiscoveryAnnounce ParseAnnounceBody(JsonElement root)
    {
        RequireProtocolVersion(root);
        string deviceId = JsonWire.RequireString(root, "deviceId", Context, ProtocolConstants.DeviceIdMinLength, ProtocolConstants.DeviceIdMaxLength);
        string deviceName = JsonWire.RequireString(root, "deviceName", Context, ProtocolConstants.DeviceNameMinLength, ProtocolConstants.DeviceNameMaxLength);

        int controlPort = JsonWire.RequireInt32(root, "controlPort", Context);
        if (controlPort != ProtocolConstants.ControlTcpPort)
        {
            throw ProtocolFormatException.BadMessage($"discovery: controlPort must be {ProtocolConstants.ControlTcpPort}, got {controlPort}.");
        }

        int audioPort = JsonWire.RequireInt32(root, "audioPort", Context);
        if (audioPort != ProtocolConstants.AudioUdpPort)
        {
            throw ProtocolFormatException.BadMessage($"discovery: audioPort must be {ProtocolConstants.AudioUdpPort}, got {audioPort}.");
        }

        string state = JsonWire.RequireString(root, "state", Context);
        if (!IsValidState(state))
        {
            throw ProtocolFormatException.BadMessage($"discovery: state must be '{ProtocolConstants.StateListening}' or '{ProtocolConstants.StateStreaming}', got '{state}'.");
        }

        JsonElement modesElement = JsonWire.RequireProperty(root, "modes", Context);
        if (modesElement.ValueKind != JsonValueKind.Array)
        {
            throw ProtocolFormatException.BadMessage("discovery: field 'modes' must be an array of strings.");
        }

        var modes = new List<string>();
        foreach (JsonElement item in modesElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw ProtocolFormatException.BadMessage("discovery: field 'modes' must contain only strings.");
            }

            string? mode = item.GetString();
            if (mode is null)
            {
                throw ProtocolFormatException.BadMessage("discovery: field 'modes' must contain only strings.");
            }

            modes.Add(mode);
        }

        if (modes.Count == 0)
        {
            throw ProtocolFormatException.BadMessage("discovery: field 'modes' must not be empty.");
        }

        foreach (string required in ModeSpecs.ModeNames)
        {
            if (!modes.Contains(required, StringComparer.Ordinal))
            {
                throw ProtocolFormatException.BadMessage($"discovery: field 'modes' must include all v1 modes ('low', 'balanced', 'music'); missing '{required}'.");
            }
        }

        string requestId = JsonWire.RequireString(root, "requestId", Context, ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength);
        return new DiscoveryAnnounce(deviceId, deviceName, controlPort, audioPort, state, modes, requestId);
    }

    public static bool IsValidState(string? state) =>
        string.Equals(state, ProtocolConstants.StateListening, StringComparison.Ordinal) ||
        string.Equals(state, ProtocolConstants.StateStreaming, StringComparison.Ordinal);

    /// <summary>Re-validates a programmatically constructed announce before it is stored.</summary>
    internal static bool IsValidAnnounce(DiscoveryAnnounce? announce)
    {
        if (announce is null)
        {
            return false;
        }

        if (!IsValidText(announce.DeviceId, 1, ProtocolConstants.DeviceIdMaxLength) ||
            !IsValidText(announce.DeviceName, 1, ProtocolConstants.DeviceNameMaxLength) ||
            !IsValidText(announce.RequestId, 1, ProtocolConstants.RequestIdMaxLength) ||
            announce.ControlPort != ProtocolConstants.ControlTcpPort ||
            announce.AudioPort != ProtocolConstants.AudioUdpPort ||
            !IsValidState(announce.State) ||
            announce.Modes is null ||
            announce.Modes.Count == 0)
        {
            return false;
        }

        foreach (string mode in announce.Modes)
        {
            if (mode is null)
            {
                return false;
            }
        }

        foreach (string required in ModeSpecs.ModeNames)
        {
            if (!announce.Modes.Contains(required, StringComparer.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidText(string? value, int min, int max) =>
        value is not null && value.Length >= min && value.Length <= max;

    // ---- Builders ---------------------------------------------------------

    public static string BuildDiscoverLine(string deviceId, string deviceName, string requestId)
    {
        ValidateRequestFields(deviceId, deviceName, requestId);
        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("magic", ProtocolConstants.DiscoveryMagic);
            writer.WriteString("type", ProtocolConstants.DiscoverType);
            writer.WriteNumber("protocolVersion", ProtocolConstants.ProtocolVersion);
            writer.WriteString("deviceId", deviceId);
            writer.WriteString("deviceName", deviceName);
            writer.WriteString("requestId", requestId);
            writer.WriteEndObject();
        });
    }

    public static byte[] BuildDiscoverBytes(string deviceId, string deviceName, string requestId)
    {
        string line = BuildDiscoverLine(deviceId, deviceName, requestId);
        byte[] bytes = Encoding.UTF8.GetBytes(line);
        EnsureDatagramSize(bytes.Length);
        return bytes;
    }

    public static string BuildAnnounceLine(DiscoveryAnnounce announce)
    {
        if (!IsValidAnnounce(announce))
        {
            throw new ArgumentException("Discovery announce payload is invalid.", nameof(announce));
        }

        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("magic", ProtocolConstants.DiscoveryMagic);
            writer.WriteString("type", ProtocolConstants.AnnounceType);
            writer.WriteNumber("protocolVersion", ProtocolConstants.ProtocolVersion);
            writer.WriteString("deviceId", announce.DeviceId);
            writer.WriteString("deviceName", announce.DeviceName);
            writer.WriteNumber("controlPort", announce.ControlPort);
            writer.WriteNumber("audioPort", announce.AudioPort);
            writer.WriteString("state", announce.State);
            writer.WriteStartArray("modes");
            foreach (string mode in announce.Modes)
            {
                writer.WriteStringValue(mode);
            }

            writer.WriteEndArray();
            writer.WriteString("requestId", announce.RequestId);
            writer.WriteEndObject();
        });
    }

    public static byte[] BuildAnnounceBytes(DiscoveryAnnounce announce)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(BuildAnnounceLine(announce));
        EnsureDatagramSize(bytes.Length);
        return bytes;
    }

    private static void ValidateRequestFields(string deviceId, string deviceName, string requestId)
    {
        if (!IsValidText(deviceId, ProtocolConstants.DeviceIdMinLength, ProtocolConstants.DeviceIdMaxLength))
        {
            throw new ArgumentException($"deviceId must be {ProtocolConstants.DeviceIdMinLength}..{ProtocolConstants.DeviceIdMaxLength} characters.", nameof(deviceId));
        }

        if (!IsValidText(deviceName, ProtocolConstants.DeviceNameMinLength, ProtocolConstants.DeviceNameMaxLength))
        {
            throw new ArgumentException($"deviceName must be {ProtocolConstants.DeviceNameMinLength}..{ProtocolConstants.DeviceNameMaxLength} characters.", nameof(deviceName));
        }

        if (!IsValidText(requestId, ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength))
        {
            throw new ArgumentException($"requestId must be {ProtocolConstants.RequestIdMinLength}..{ProtocolConstants.RequestIdMaxLength} characters.", nameof(requestId));
        }
    }

    private static void EnsureDatagramSize(int byteCount)
    {
        if (byteCount > ProtocolConstants.DiscoveryMaxDatagramBytes)
        {
            throw new ArgumentException($"Discovery datagram is {byteCount} bytes, exceeding the {ProtocolConstants.DiscoveryMaxDatagramBytes}-byte limit.");
        }
    }
}
