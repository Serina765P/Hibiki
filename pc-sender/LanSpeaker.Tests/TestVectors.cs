using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LanSpeaker.Tests;

/// <summary>
/// Loads the repository golden file docs/test-vectors.json from the test output
/// directory (the test project links ../../docs/test-vectors.json via
/// CopyToOutputDirectory, so there is no duplicated copy of the vectors in source).
/// </summary>
public sealed class TestVectors
{
    public static TestVectors Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "test-vectors.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "docs/test-vectors.json was not copied to the test output directory. Check the None/Link item in LanSpeaker.Tests.csproj.",
                path);
        }

        using FileStream stream = File.OpenRead(path);
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
        };
        TestVectors? vectors = JsonSerializer.Deserialize<TestVectors>(stream, options);
        if (vectors is null)
        {
            throw new InvalidDataException("test-vectors.json deserialized to null.");
        }

        return vectors;
    }

    public int ProtocolVersion { get; set; }
    public string Description { get; set; } = string.Empty;
    public VectorConstants Constants { get; set; } = new();
    public List<AudioPacketVector> AudioPackets { get; set; } = new();
    public List<NackPacketVector> NackPackets { get; set; } = new();
    public List<DiscoveryMessageVector> DiscoveryMessages { get; set; } = new();
    public List<ControlMessageVector> ControlMessages { get; set; } = new();

    public AudioPacketVector Audio(string name) => AudioPackets.Single(v => v.Name == name);

    public NackPacketVector Nack(string name) => NackPackets.Single(v => v.Name == name);

    public DiscoveryMessageVector Discovery(string name) => DiscoveryMessages.Single(v => v.Name == name);

    public ControlMessageVector Control(string name) => ControlMessages.Single(v => v.Name == name);

    public static byte[] Hex(string hex) => Convert.FromHexString(hex);

    public static string ToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}

public sealed class VectorConstants
{
    public VectorPorts Ports { get; set; } = new();
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public string AudioMagic { get; set; } = string.Empty;
    public string NackMagic { get; set; } = string.Empty;
    public string DiscoveryMagic { get; set; } = string.Empty;
    public int AudioHeaderBytes { get; set; }
    public int NackHeaderBytes { get; set; }
    public int NackMaxSequences { get; set; }
    public int FlagSilence { get; set; }
    public int FlagRetransmit { get; set; }
    public int RetransmitWindowMs { get; set; }
    public int RetransmitWindowPacketsMusic { get; set; }
    public List<string> ModeOrder { get; set; } = new();
    public List<ModeVector> Modes { get; set; } = new();
    public DiscoveryTimingVector Discovery { get; set; } = new();
    public ControlTimingVector Control { get; set; } = new();
    public NackTimingVector Nack { get; set; } = new();
}

public sealed class VectorPorts
{
    public int DiscoveryUdp { get; set; }
    public int ControlTcp { get; set; }
    public int AudioUdp { get; set; }
}

public sealed class ModeVector
{
    public string Name { get; set; } = string.Empty;
    public int Id { get; set; }
    public int FormatId { get; set; }
    public string Format { get; set; } = string.Empty;
    public int PacketMs { get; set; }
    public int FrameCount { get; set; }
    public int InitialTargetMs { get; set; }
    public int TargetMinMs { get; set; }
    public int TargetMaxMs { get; set; }
    public int MaxBufferMs { get; set; }
    public bool NackEnabled { get; set; }
    public int PayloadBytes { get; set; }
    public int PacketsPerSecond { get; set; }
    public int BitrateBps { get; set; }
}

public sealed class DiscoveryTimingVector
{
    public int RequestIntervalMs { get; set; }
    public int DeviceExpiryMs { get; set; }
    public int MaxDatagramBytes { get; set; }
}

public sealed class ControlTimingVector
{
    public int MaxLineBytes { get; set; }
    public int HandshakeTimeoutMs { get; set; }
    public int HeartbeatIntervalMs { get; set; }
    public int IdleTimeoutMs { get; set; }
    public int StatsIntervalMs { get; set; }
    public int ModeSwitchTimeoutMs { get; set; }
}

public sealed class NackTimingVector
{
    public int MaxAttemptsPerPacket { get; set; }
    public int RetryIntervalMs { get; set; }
}

public sealed class AudioPacketVector
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Mode { get; set; } = string.Empty;
    public int ModeId { get; set; }
    public string Format { get; set; } = string.Empty;
    public int FormatId { get; set; }
    public int Flags { get; set; }
    public uint SessionId { get; set; }
    public uint Sequence { get; set; }
    public ulong TimestampUs { get; set; }
    public int FrameCount { get; set; }
    public int PayloadLength { get; set; }
    public string HeaderHex { get; set; } = string.Empty;
    public string PayloadHex { get; set; } = string.Empty;
    public string PacketHex { get; set; } = string.Empty;
    public int PacketBytes { get; set; }
}

public sealed class NackPacketVector
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Mode { get; set; } = string.Empty;
    public int ModeId { get; set; }
    public int RequestId { get; set; }
    public int Count { get; set; }
    public uint SessionId { get; set; }
    public List<uint> Sequences { get; set; } = new();
    public string HeaderHex { get; set; } = string.Empty;
    public string PacketHex { get; set; } = string.Empty;
    public int PacketBytes { get; set; }
}

public sealed class DiscoveryMessageVector
{
    public string Name { get; set; } = string.Empty;
    public string Direction { get; set; } = string.Empty;
    public string Line { get; set; } = string.Empty;
}

public sealed class ControlMessageVector
{
    public string Name { get; set; } = string.Empty;
    public string Direction { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Line { get; set; } = string.Empty;
}
