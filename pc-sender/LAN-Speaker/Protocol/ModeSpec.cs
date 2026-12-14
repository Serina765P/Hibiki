using System;
using System.Collections.Generic;

namespace LanSpeaker.Protocol;

/// <summary>Audio mode. Numeric values are the wire mode IDs (0=low, 1=balanced, 2=music).</summary>
public enum AudioMode
{
    Low = 0,
    Balanced = 1,
    Music = 2,
}

/// <summary>Payload encoding. Numeric values are the wire format IDs (1=PCM16BE, 2=FLOAT32BE).</summary>
public enum AudioFormat
{
    Pcm16 = 1,
    Float32 = 2,
}

/// <summary>Immutable per-mode parameters from the protocol table (§2).</summary>
public sealed class ModeSpec
{
    internal ModeSpec(
        AudioMode mode,
        string name,
        AudioFormat format,
        int packetMs,
        int frameCount,
        int initialTargetMs,
        int targetMinMs,
        int targetMaxMs,
        int maxBufferMs,
        bool nackEnabled)
    {
        Mode = mode;
        Name = name;
        Format = format;
        PacketMs = packetMs;
        FrameCount = frameCount;
        InitialTargetMs = initialTargetMs;
        TargetMinMs = targetMinMs;
        TargetMaxMs = targetMaxMs;
        MaxBufferMs = maxBufferMs;
        NackEnabled = nackEnabled;

        BytesPerSample = format == AudioFormat.Float32 ? 4 : 2;
        PayloadBytes = checked(frameCount * ProtocolConstants.Channels * BytesPerSample);
        PacketsPerSecond = 1000 / packetMs;
        BitrateBps = checked(PayloadBytes * 8 * PacketsPerSecond);
        SamplesPerPacket = frameCount * ProtocolConstants.Channels;
        PacketBytes = ProtocolConstants.AudioHeaderBytes + PayloadBytes;
    }

    public AudioMode Mode { get; }
    public string Name { get; }
    public byte ModeId => (byte)Mode;
    public AudioFormat Format { get; }
    public byte FormatId => (byte)Format;
    public string FormatName => Format == AudioFormat.Float32 ? "float32" : "pcm16";
    public int PacketMs { get; }
    public int FrameCount { get; }
    public int PayloadBytes { get; }
    public int PacketsPerSecond { get; }
    public int BitrateBps { get; }
    public int InitialTargetMs { get; }
    public int TargetMinMs { get; }
    public int TargetMaxMs { get; }
    public int MaxBufferMs { get; }
    public bool NackEnabled { get; }
    public int BytesPerSample { get; }
    public int SamplesPerPacket { get; }
    public int PacketBytes { get; }

    /// <summary>Duration of one packet in microseconds.</summary>
    public long PacketUs => PacketMs * 1000L;

    public override string ToString() => Name;
}

/// <summary>The three frozen mode parameter sets.</summary>
public static class ModeSpecs
{
    public static readonly ModeSpec Low = new(
        AudioMode.Low, "low", AudioFormat.Pcm16,
        packetMs: 5, frameCount: 240,
        initialTargetMs: 20, targetMinMs: 15, targetMaxMs: 25, maxBufferMs: 40,
        nackEnabled: false);

    public static readonly ModeSpec Balanced = new(
        AudioMode.Balanced, "balanced", AudioFormat.Pcm16,
        packetMs: 10, frameCount: 480,
        initialTargetMs: 60, targetMinMs: 50, targetMaxMs: 80, maxBufferMs: 120,
        nackEnabled: false);

    public static readonly ModeSpec Music = new(
        AudioMode.Music, "music", AudioFormat.Float32,
        packetMs: 20, frameCount: 960,
        initialTargetMs: 320, targetMinMs: 300, targetMaxMs: 400, maxBufferMs: 600,
        nackEnabled: true);

    public static IReadOnlyList<ModeSpec> All { get; } = new[] { Low, Balanced, Music };

    public static IReadOnlyList<AudioMode> ModeOrder { get; } = new[] { AudioMode.Low, AudioMode.Balanced, AudioMode.Music };

    public static IReadOnlyList<string> ModeNames { get; } = new[] { "low", "balanced", "music" };

    public static ModeSpec Get(AudioMode mode) => mode switch
    {
        AudioMode.Low => Low,
        AudioMode.Balanced => Balanced,
        AudioMode.Music => Music,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown audio mode."),
    };

    public static ModeSpec FromModeId(byte modeId) => modeId switch
    {
        0 => Low,
        1 => Balanced,
        2 => Music,
        _ => throw new ArgumentOutOfRangeException(nameof(modeId), modeId, "Unknown audio mode id."),
    };

    public static bool TryFromModeId(int modeId, out ModeSpec? spec)
    {
        switch (modeId)
        {
            case 0: spec = Low; return true;
            case 1: spec = Balanced; return true;
            case 2: spec = Music; return true;
            default: spec = null; return false;
        }
    }

    public static bool TryParseName(string? name, out AudioMode mode)
    {
        switch (name)
        {
            case "low": mode = AudioMode.Low; return true;
            case "balanced": mode = AudioMode.Balanced; return true;
            case "music": mode = AudioMode.Music; return true;
            default: mode = default; return false;
        }
    }

    public static bool IsValidName(string? name) => TryParseName(name, out _);

    public static string NameOf(AudioMode mode) => Get(mode).Name;

    public static AudioFormat FormatOf(AudioMode mode) => Get(mode).Format;

    public static string FormatNameOf(AudioMode mode) => Get(mode).FormatName;

    public static bool IsFormatValidFor(AudioMode mode, AudioFormat format) => Get(mode).Format == format;

    public static bool TryParseFormatName(string? name, out AudioFormat format)
    {
        switch (name)
        {
            case "pcm16": format = AudioFormat.Pcm16; return true;
            case "float32": format = AudioFormat.Float32; return true;
            default: format = default; return false;
        }
    }

    public static int PacketBytesOf(AudioMode mode) => Get(mode).PacketBytes;

    public static int PayloadBytesOf(AudioMode mode) => Get(mode).PayloadBytes;

    public static int FrameCountOf(AudioMode mode) => Get(mode).FrameCount;
}
