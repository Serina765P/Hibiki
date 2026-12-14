using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace LanSpeaker.Protocol;

/// <summary>Base type for all TCP control-channel NDJSON messages (Appendix A).</summary>
public abstract record ControlMessage
{
    public abstract string Type { get; }
}

public sealed record HelloMessage(int ProtocolVersion, string DeviceId, string DeviceName, uint SessionId, AudioMode PreferredMode) : ControlMessage
{
    public override string Type => "hello";
}

public sealed record HelloAckMessage(
    int ProtocolVersion,
    string DeviceId,
    string DeviceName,
    uint SessionId,
    AudioMode Mode,
    int UdpAudioPort,
    int SampleRate,
    int Channels,
    AudioFormat Format) : ControlMessage
{
    public override string Type => "helloAck";
}

/// <summary><c>setMode</c> is bidirectional. <see cref="Mode"/> stays a raw string so
/// an invalid mode can be rejected with <c>modeChanged(ok:false, error:"invalidMode")</c>
/// instead of tearing down the connection.</summary>
public sealed record SetModeMessage(string RequestId, string Mode) : ControlMessage
{
    public override string Type => "setMode";
}

public sealed record ModeChangedMessage(string RequestId, AudioMode Mode, bool Ok, string? Error) : ControlMessage
{
    public override string Type => "modeChanged";
}

public sealed record HeartbeatMessage(long Seq, long ClientTimeMs) : ControlMessage
{
    public override string Type => "heartbeat";
}

public sealed record StatsMessage(
    AudioMode Mode,
    bool Playing,
    double BufferMs,
    double LatencyMs,
    double JitterMs,
    long PacketsReceived,
    long PacketsLost,
    long PacketsRecovered,
    long NackRequests,
    long Underruns) : ControlMessage
{
    public override string Type => "stats";
}

public sealed record ByeMessage(string? Reason) : ControlMessage
{
    public override string Type => "bye";
}

public sealed record ErrorMessage(string Code, string Message, string? RequestId) : ControlMessage
{
    public override string Type => "error";
}

/// <summary>
/// Parses, validates and serializes every control message in Appendix A. Unknown
/// fields are ignored; missing or mistyped required fields are rejected with the
/// matching protocol error code (<c>badJson</c> / <c>badMessage</c>).
/// </summary>
public static class ControlMessageCodec
{
    private const string Context = "control";

    public static ControlMessage Parse(ReadOnlySpan<byte> line)
    {
        if (!TryParse(line, out ControlMessage? message, out ProtocolFormatException? error))
        {
            throw error!;
        }

        return message!;
    }

    public static ControlMessage Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    public static bool TryParse(ReadOnlySpan<byte> line, out ControlMessage? message, out ProtocolFormatException? error)
    {
        try
        {
            message = ParseCore(line);
            error = null;
            return true;
        }
        catch (ProtocolFormatException ex)
        {
            message = null;
            error = ex;
            return false;
        }
    }

    public static bool TryParse(string json, out ControlMessage? message, out ProtocolFormatException? error) =>
        TryParse(Encoding.UTF8.GetBytes(json), out message, out error);

    private static ControlMessage ParseCore(ReadOnlySpan<byte> line)
    {
        using JsonDocument document = JsonWire.ParseDocument(line, Context, ProtocolConstants.ControlMaxLineBytes);
        JsonElement root = JsonWire.RequireObject(document, Context);
        string type = JsonWire.RequireType(root, Context);
        string ctx = $"control.{type}";

        switch (type)
        {
            case "hello":
                return ParseHello(root, ctx);
            case "helloAck":
                return ParseHelloAck(root, ctx);
            case "setMode":
                return ParseSetMode(root, ctx);
            case "modeChanged":
                return ParseModeChanged(root, ctx);
            case "heartbeat":
                return ParseHeartbeat(root, ctx);
            case "stats":
                return ParseStats(root, ctx);
            case "bye":
                return ParseBye(root, ctx);
            case "error":
                return ParseError(root, ctx);
            default:
                throw ProtocolFormatException.BadMessage($"control: unknown message type '{type}'.");
        }
    }

    private static HelloMessage ParseHello(JsonElement root, string ctx)
    {
        int protocolVersion = JsonWire.RequireInt32(root, "protocolVersion", ctx);
        string deviceId = JsonWire.RequireString(root, "deviceId", ctx, 1, ProtocolConstants.DeviceIdMaxLength);
        string deviceName = JsonWire.RequireString(root, "deviceName", ctx, 1, ProtocolConstants.DeviceNameMaxLength);
        uint sessionId = JsonWire.RequireUInt32(root, "sessionId", ctx, ProtocolConstants.SessionIdMin, ProtocolConstants.SessionIdMax);
        string preferredModeName = JsonWire.RequireString(root, "preferredMode", ctx);
        if (!ModeSpecs.TryParseName(preferredModeName, out AudioMode preferredMode))
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'preferredMode' is not a valid mode ('low', 'balanced', 'music').");
        }

        return new HelloMessage(protocolVersion, deviceId, deviceName, sessionId, preferredMode);
    }

    private static HelloAckMessage ParseHelloAck(JsonElement root, string ctx)
    {
        int protocolVersion = JsonWire.RequireInt32(root, "protocolVersion", ctx);
        string deviceId = JsonWire.RequireString(root, "deviceId", ctx, 1, ProtocolConstants.DeviceIdMaxLength);
        string deviceName = JsonWire.RequireString(root, "deviceName", ctx, 1, ProtocolConstants.DeviceNameMaxLength);
        uint sessionId = JsonWire.RequireUInt32(root, "sessionId", ctx, ProtocolConstants.SessionIdMin, ProtocolConstants.SessionIdMax);
        string modeName = JsonWire.RequireString(root, "mode", ctx);
        if (!ModeSpecs.TryParseName(modeName, out AudioMode mode))
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'mode' is not a valid mode ('low', 'balanced', 'music').");
        }

        int udpAudioPort = JsonWire.RequireInt32(root, "udpAudioPort", ctx);
        if (udpAudioPort < 1 || udpAudioPort > 65535)
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'udpAudioPort' must be in 1..65535.");
        }

        int sampleRate = JsonWire.RequireInt32(root, "sampleRate", ctx);
        if (sampleRate != ProtocolConstants.SampleRate)
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'sampleRate' must be {ProtocolConstants.SampleRate}.");
        }

        int channels = JsonWire.RequireInt32(root, "channels", ctx);
        if (channels != ProtocolConstants.Channels)
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'channels' must be {ProtocolConstants.Channels}.");
        }

        string formatName = JsonWire.RequireString(root, "format", ctx);
        if (!ModeSpecs.TryParseFormatName(formatName, out AudioFormat format))
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'format' must be 'pcm16' or 'float32'.");
        }

        if (format != ModeSpecs.FormatOf(mode))
        {
            throw ProtocolFormatException.BadMessage(
                $"{ctx}: field 'format' ({formatName}) does not match mode '{modeName}' (expected '{ModeSpecs.FormatNameOf(mode)}').");
        }

        return new HelloAckMessage(protocolVersion, deviceId, deviceName, sessionId, mode, udpAudioPort, sampleRate, channels, format);
    }

    private static SetModeMessage ParseSetMode(JsonElement root, string ctx)
    {
        string requestId = JsonWire.RequireString(root, "requestId", ctx, ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength);
        JsonElement modeElement = JsonWire.RequireProperty(root, "mode", ctx);
        if (modeElement.ValueKind != JsonValueKind.String)
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'mode' must be a string.");
        }

        string mode = modeElement.GetString() ?? string.Empty;
        return new SetModeMessage(requestId, mode);
    }

    private static ModeChangedMessage ParseModeChanged(JsonElement root, string ctx)
    {
        string requestId = JsonWire.RequireString(root, "requestId", ctx, ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength);
        string modeName = JsonWire.RequireString(root, "mode", ctx);
        if (!ModeSpecs.TryParseName(modeName, out AudioMode mode))
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'mode' is not a valid mode ('low', 'balanced', 'music').");
        }

        bool ok = JsonWire.RequireBool(root, "ok", ctx);
        string? error = JsonWire.OptionalString(root, "error", ctx, 1, 64);
        if (ok)
        {
            if (error is not null)
            {
                throw ProtocolFormatException.BadMessage($"{ctx}: field 'error' must not be present when 'ok' is true.");
            }
        }
        else
        {
            if (error is null)
            {
                throw ProtocolFormatException.BadMessage($"{ctx}: field 'error' is required when 'ok' is false.");
            }

            if (!ModeSwitchErrorCodes.IsValid(error))
            {
                throw ProtocolFormatException.BadMessage(
                    $"{ctx}: field 'error' must be one of '{ModeSwitchErrorCodes.InvalidMode}', '{ModeSwitchErrorCodes.SwitchInProgress}', '{ModeSwitchErrorCodes.InternalError}'.");
            }
        }

        return new ModeChangedMessage(requestId, mode, ok, error);
    }

    private static HeartbeatMessage ParseHeartbeat(JsonElement root, string ctx)
    {
        long seq = JsonWire.RequireInt64(root, "seq", ctx, 1, long.MaxValue);
        long clientTimeMs = JsonWire.RequireInt64(root, "clientTimeMs", ctx, 0, long.MaxValue);
        return new HeartbeatMessage(seq, clientTimeMs);
    }

    private static StatsMessage ParseStats(JsonElement root, string ctx)
    {
        string modeName = JsonWire.RequireString(root, "mode", ctx);
        if (!ModeSpecs.TryParseName(modeName, out AudioMode mode))
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'mode' is not a valid mode ('low', 'balanced', 'music').");
        }

        bool playing = JsonWire.RequireBool(root, "playing", ctx);
        double bufferMs = JsonWire.RequireNonNegativeNumber(root, "bufferMs", ctx);
        double latencyMs = JsonWire.RequireNonNegativeNumber(root, "latencyMs", ctx);
        double jitterMs = JsonWire.RequireNonNegativeNumber(root, "jitterMs", ctx);
        long packetsReceived = JsonWire.RequireInt64(root, "packetsReceived", ctx, 0, long.MaxValue);
        long packetsLost = JsonWire.RequireInt64(root, "packetsLost", ctx, 0, long.MaxValue);
        long packetsRecovered = JsonWire.RequireInt64(root, "packetsRecovered", ctx, 0, long.MaxValue);
        long nackRequests = JsonWire.RequireInt64(root, "nackRequests", ctx, 0, long.MaxValue);
        long underruns = JsonWire.RequireInt64(root, "underruns", ctx, 0, long.MaxValue);

        return new StatsMessage(mode, playing, bufferMs, latencyMs, jitterMs, packetsReceived, packetsLost, packetsRecovered, nackRequests, underruns);
    }

    private static ByeMessage ParseBye(JsonElement root, string ctx)
    {
        string? reason = JsonWire.OptionalString(root, "reason", ctx, ProtocolConstants.ByeReasonMinLength, ProtocolConstants.ByeReasonMaxLength);
        return new ByeMessage(reason);
    }

    private static ErrorMessage ParseError(JsonElement root, string ctx)
    {
        string code = JsonWire.RequireString(root, "code", ctx, 1, 64);
        if (!ProtocolErrorCodes.IsValid(code))
        {
            throw ProtocolFormatException.BadMessage($"{ctx}: field 'code' is not a known error code ('{code}').");
        }

        string message = JsonWire.RequireString(root, "message", ctx, ProtocolConstants.ErrorMessageMinLength, ProtocolConstants.ErrorMessageMaxLength);
        string? requestId = JsonWire.OptionalString(root, "requestId", ctx, ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength);
        return new ErrorMessage(code, message, requestId);
    }

    /// <summary>Serializes a message to a compact single-line JSON string (no newline).</summary>
    public static string Serialize(ControlMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message switch
        {
            HelloMessage m => SerializeHello(m),
            HelloAckMessage m => SerializeHelloAck(m),
            SetModeMessage m => SerializeSetMode(m),
            ModeChangedMessage m => SerializeModeChanged(m),
            HeartbeatMessage m => SerializeHeartbeat(m),
            StatsMessage m => SerializeStats(m),
            ByeMessage m => SerializeBye(m),
            ErrorMessage m => SerializeError(m),
            _ => throw new ArgumentException($"Unsupported control message type {message.GetType().Name}.", nameof(message)),
        };
    }

    /// <summary>Serializes a message and appends the NDJSON newline as UTF-8 bytes.</summary>
    public static byte[] SerializeUtf8Line(ControlMessage message)
    {
        string json = Serialize(message);
        byte[] payload = Encoding.UTF8.GetBytes(json);
        var line = new byte[payload.Length + 1];
        payload.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        return line;
    }

    private static string SerializeHello(HelloMessage m)
    {
        EnsureProtocolVersion(m.ProtocolVersion);
        EnsureText(m.DeviceId, nameof(m.DeviceId), ProtocolConstants.DeviceIdMinLength, ProtocolConstants.DeviceIdMaxLength);
        EnsureText(m.DeviceName, nameof(m.DeviceName), ProtocolConstants.DeviceNameMinLength, ProtocolConstants.DeviceNameMaxLength);
        EnsureSessionId(m.SessionId);
        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "hello");
            writer.WriteNumber("protocolVersion", m.ProtocolVersion);
            writer.WriteString("deviceId", m.DeviceId);
            writer.WriteString("deviceName", m.DeviceName);
            writer.WriteNumber("sessionId", m.SessionId);
            writer.WriteString("preferredMode", ModeSpecs.NameOf(m.PreferredMode));
            writer.WriteEndObject();
        });
    }

    private static string SerializeHelloAck(HelloAckMessage m)
    {
        EnsureProtocolVersion(m.ProtocolVersion);
        EnsureText(m.DeviceId, nameof(m.DeviceId), ProtocolConstants.DeviceIdMinLength, ProtocolConstants.DeviceIdMaxLength);
        EnsureText(m.DeviceName, nameof(m.DeviceName), ProtocolConstants.DeviceNameMinLength, ProtocolConstants.DeviceNameMaxLength);
        EnsureSessionId(m.SessionId);
        ModeSpec spec = ModeSpecs.Get(m.Mode);
        if (m.Format != spec.Format)
        {
            throw new ArgumentException($"Format {m.Format} does not match mode {spec.Name}.", nameof(m));
        }

        if (m.UdpAudioPort < 1 || m.UdpAudioPort > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(m), "UdpAudioPort must be in 1..65535.");
        }

        if (m.SampleRate != ProtocolConstants.SampleRate)
        {
            throw new ArgumentOutOfRangeException(nameof(m), $"SampleRate must be {ProtocolConstants.SampleRate}.");
        }

        if (m.Channels != ProtocolConstants.Channels)
        {
            throw new ArgumentOutOfRangeException(nameof(m), $"Channels must be {ProtocolConstants.Channels}.");
        }

        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "helloAck");
            writer.WriteNumber("protocolVersion", m.ProtocolVersion);
            writer.WriteString("deviceId", m.DeviceId);
            writer.WriteString("deviceName", m.DeviceName);
            writer.WriteNumber("sessionId", m.SessionId);
            writer.WriteString("mode", ModeSpecs.NameOf(m.Mode));
            writer.WriteNumber("udpAudioPort", m.UdpAudioPort);
            writer.WriteNumber("sampleRate", m.SampleRate);
            writer.WriteNumber("channels", m.Channels);
            writer.WriteString("format", ModeSpecs.FormatNameOf(m.Mode));
            writer.WriteEndObject();
        });
    }

    private static string SerializeSetMode(SetModeMessage m)
    {
        EnsureText(m.RequestId, nameof(m.RequestId), ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength);
        if (!ModeSpecs.TryParseName(m.Mode, out _))
        {
            throw new ArgumentException($"Cannot request invalid mode '{m.Mode}'.", nameof(m));
        }

        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "setMode");
            writer.WriteString("requestId", m.RequestId);
            writer.WriteString("mode", m.Mode);
            writer.WriteEndObject();
        });
    }

    private static string SerializeModeChanged(ModeChangedMessage m)
    {
        EnsureText(m.RequestId, nameof(m.RequestId), ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength);
        ModeSpec spec = ModeSpecs.Get(m.Mode);
        if (m.Ok)
        {
            if (m.Error is not null)
            {
                throw new ArgumentException("A successful modeChanged must not carry an error.", nameof(m));
            }
        }
        else
        {
            if (m.Error is null || !ModeSwitchErrorCodes.IsValid(m.Error))
            {
                throw new ArgumentException("A failed modeChanged must carry a valid error code.", nameof(m));
            }
        }

        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "modeChanged");
            writer.WriteString("requestId", m.RequestId);
            writer.WriteString("mode", spec.Name);
            writer.WriteBoolean("ok", m.Ok);
            if (m.Error is not null)
            {
                writer.WriteString("error", m.Error);
            }

            writer.WriteEndObject();
        });
    }

    private static string SerializeHeartbeat(HeartbeatMessage m)
    {
        if (m.Seq < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(m), "Heartbeat seq must be >= 1.");
        }

        if (m.ClientTimeMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(m), "Heartbeat clientTimeMs must be >= 0.");
        }

        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "heartbeat");
            writer.WriteNumber("seq", m.Seq);
            writer.WriteNumber("clientTimeMs", m.ClientTimeMs);
            writer.WriteEndObject();
        });
    }

    private static string SerializeStats(StatsMessage m)
    {
        ModeSpec spec = ModeSpecs.Get(m.Mode);
        EnsureNonNegativeFinite(m.BufferMs, nameof(m.BufferMs));
        EnsureNonNegativeFinite(m.LatencyMs, nameof(m.LatencyMs));
        EnsureNonNegativeFinite(m.JitterMs, nameof(m.JitterMs));
        EnsureNonNegative(m.PacketsReceived, nameof(m.PacketsReceived));
        EnsureNonNegative(m.PacketsLost, nameof(m.PacketsLost));
        EnsureNonNegative(m.PacketsRecovered, nameof(m.PacketsRecovered));
        EnsureNonNegative(m.NackRequests, nameof(m.NackRequests));
        EnsureNonNegative(m.Underruns, nameof(m.Underruns));
        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "stats");
            writer.WriteString("mode", spec.Name);
            writer.WriteBoolean("playing", m.Playing);
            writer.WriteNumber("bufferMs", m.BufferMs);
            writer.WriteNumber("latencyMs", m.LatencyMs);
            writer.WriteNumber("jitterMs", m.JitterMs);
            writer.WriteNumber("packetsReceived", m.PacketsReceived);
            writer.WriteNumber("packetsLost", m.PacketsLost);
            writer.WriteNumber("packetsRecovered", m.PacketsRecovered);
            writer.WriteNumber("nackRequests", m.NackRequests);
            writer.WriteNumber("underruns", m.Underruns);
            writer.WriteEndObject();
        });
    }

    private static string SerializeBye(ByeMessage m)
    {
        if (m.Reason is not null)
        {
            EnsureText(m.Reason, nameof(m.Reason), ProtocolConstants.ByeReasonMinLength, ProtocolConstants.ByeReasonMaxLength);
        }

        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "bye");
            if (m.Reason is not null)
            {
                writer.WriteString("reason", m.Reason);
            }

            writer.WriteEndObject();
        });
    }

    private static string SerializeError(ErrorMessage m)
    {
        if (!ProtocolErrorCodes.IsValid(m.Code))
        {
            throw new ArgumentException($"Unknown error code '{m.Code}'.", nameof(m));
        }

        EnsureText(m.Message, nameof(m.Message), ProtocolConstants.ErrorMessageMinLength, ProtocolConstants.ErrorMessageMaxLength);
        if (m.RequestId is not null)
        {
            EnsureText(m.RequestId, nameof(m.RequestId), ProtocolConstants.RequestIdMinLength, ProtocolConstants.RequestIdMaxLength);
        }

        return JsonWire.WriteJson(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "error");
            writer.WriteString("code", m.Code);
            writer.WriteString("message", m.Message);
            if (m.RequestId is not null)
            {
                writer.WriteString("requestId", m.RequestId);
            }

            writer.WriteEndObject();
        });
    }

    // ---- Builders ---------------------------------------------------------

    public static HelloMessage BuildHello(string deviceId, string deviceName, uint sessionId, AudioMode preferredMode) =>
        new(ProtocolConstants.ProtocolVersion, deviceId, deviceName, sessionId, preferredMode);

    public static HelloAckMessage BuildHelloAck(string deviceId, string deviceName, uint sessionId, AudioMode mode, int udpAudioPort = ProtocolConstants.AudioUdpPort) =>
        new(ProtocolConstants.ProtocolVersion, deviceId, deviceName, sessionId, mode, udpAudioPort, ProtocolConstants.SampleRate, ProtocolConstants.Channels, ModeSpecs.FormatOf(mode));

    public static SetModeMessage BuildSetMode(string requestId, AudioMode mode) =>
        new(requestId, ModeSpecs.NameOf(mode));

    public static ModeChangedMessage BuildModeChangedOk(string requestId, AudioMode mode) =>
        new(requestId, mode, true, null);

    public static ModeChangedMessage BuildModeChangedRejected(string requestId, AudioMode currentMode, string errorCode)
    {
        if (!ModeSwitchErrorCodes.IsValid(errorCode))
        {
            throw new ArgumentException($"Invalid mode-switch error code '{errorCode}'.", nameof(errorCode));
        }

        return new ModeChangedMessage(requestId, currentMode, false, errorCode);
    }

    public static HeartbeatMessage BuildHeartbeat(long seq, long clientTimeMs) => new(seq, clientTimeMs);

    public static StatsMessage BuildStats(
        AudioMode mode,
        bool playing,
        double bufferMs,
        double latencyMs,
        double jitterMs,
        long packetsReceived,
        long packetsLost,
        long packetsRecovered,
        long nackRequests,
        long underruns) =>
        new(mode, playing, bufferMs, latencyMs, jitterMs, packetsReceived, packetsLost, packetsRecovered, nackRequests, underruns);

    public static ByeMessage BuildBye(string? reason = null) => new(reason);

    public static ErrorMessage BuildError(string code, string message, string? requestId = null) => new(code, message, requestId);

    /// <summary>
    /// Normalizes untrusted/diagnostic text into a valid 1..200 character
    /// <c>error.message</c>, preserving as much detail as possible.
    /// </summary>
    public static string NormalizeErrorText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "Protocol error.";
        }

        string collapsed = text.Trim();
        if (collapsed.Length <= ProtocolConstants.ErrorMessageMaxLength)
        {
            return collapsed;
        }

        return collapsed.Substring(0, ProtocolConstants.ErrorMessageMaxLength - 3) + "...";
    }

    // ---- Validation helpers for serialization ----------------------------

    private static void EnsureProtocolVersion(int version)
    {
        if (version != ProtocolConstants.ProtocolVersion)
        {
            throw new ArgumentOutOfRangeException(nameof(version), version, $"Protocol version must be {ProtocolConstants.ProtocolVersion}.");
        }
    }

    private static void EnsureSessionId(uint sessionId)
    {
        if (sessionId < ProtocolConstants.SessionIdMin || sessionId > ProtocolConstants.SessionIdMax)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionId), sessionId, "sessionId must be in 1..4294967295.");
        }
    }

    private static void EnsureText(string? value, string name, int minLength, int maxLength)
    {
        if (value is null || value.Length < minLength || value.Length > maxLength)
        {
            throw new ArgumentException($"Field '{name}' must be {minLength}..{maxLength} characters.", name);
        }
    }

    private static void EnsureNonNegativeFinite(double value, string name)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(name, value, $"Field '{name}' must be a non-negative finite number.");
        }
    }

    private static void EnsureNonNegative(long value, string name)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(name, value, $"Field '{name}' must be >= 0.");
        }
    }
}
