using System;
using NAudio.Wave;

namespace LanSpeaker.Audio;

public enum CaptureSampleKind
{
    Float,
    Pcm,
}

/// <summary>
/// Describes the raw little-endian format delivered by WASAPI loopback. Handles
/// both plain <see cref="WaveFormat"/> and <see cref="WaveFormatExtensible"/>
/// explicitly (via its SubFormat GUID), so 32-bit IEEE float mix formats work
/// whether NAudio/Windows exposes them as extensible or standard.
/// </summary>
public sealed record CaptureFormat
{
    /// <summary>KSDATAFORMAT_SUBTYPE_PCM.</summary>
    public static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");

    /// <summary>KSDATAFORMAT_SUBTYPE_IEEE_FLOAT.</summary>
    public static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    private CaptureFormat(CaptureSampleKind kind, int containerBits, int validBits, int channels, int sampleRate)
    {
        Kind = kind;
        ContainerBits = containerBits;
        ValidBits = validBits;
        Channels = channels;
        SampleRate = sampleRate;
    }

    public CaptureSampleKind Kind { get; }
    public int ContainerBits { get; }
    public int ValidBits { get; }
    public int Channels { get; }
    public int SampleRate { get; }
    public int BytesPerSample => ContainerBits / 8;
    public int FrameBytes => BytesPerSample * Channels;
    public bool IsFloat => Kind == CaptureSampleKind.Float;

    public string Description
    {
        get
        {
            string kind = Kind == CaptureSampleKind.Float ? "float" : "PCM";
            string bits = ValidBits == ContainerBits ? $"{ContainerBits}-bit" : $"{ValidBits}-in-{ContainerBits}-bit";
            return $"{bits} {kind}, {Channels} ch, {SampleRate} Hz";
        }
    }

    public static CaptureFormat Create(CaptureSampleKind kind, int containerBits, int validBits, int channels, int sampleRate)
    {
        if (channels < 1 || channels > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Channel count must be in 1..64.");
        }

        if (sampleRate < 8000 || sampleRate > 384000)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be in 8000..384000 Hz.");
        }

        if (kind == CaptureSampleKind.Float)
        {
            if (containerBits is not (32 or 64))
            {
                throw new NotSupportedException($"Unsupported floating-point sample width: {containerBits}-bit.");
            }

            validBits = containerBits;
        }
        else
        {
            if (containerBits is not (8 or 16 or 24 or 32))
            {
                throw new NotSupportedException($"Unsupported PCM sample width: {containerBits}-bit.");
            }

            if (validBits < 1 || validBits > containerBits)
            {
                throw new ArgumentOutOfRangeException(nameof(validBits), validBits, $"Valid bits must be in 1..{containerBits}.");
            }
        }

        return new CaptureFormat(kind, containerBits, validBits, channels, sampleRate);
    }

    /// <summary>
    /// Classifies a NAudio capture wave format. Explicitly resolves
    /// <see cref="WaveFormatExtensible"/> through its SubFormat GUID rather than
    /// assuming a mapping from the Extensible encoding tag.
    /// </summary>
    public static CaptureFormat FromWaveFormat(WaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);

        int bits = format.BitsPerSample;
        if (format is WaveFormatExtensible extensible)
        {
            if (extensible.SubFormat == IeeeFloatSubFormat)
            {
                return Create(CaptureSampleKind.Float, bits, bits, format.Channels, format.SampleRate);
            }

            if (extensible.SubFormat == PcmSubFormat)
            {
                return Create(CaptureSampleKind.Pcm, bits, bits, format.Channels, format.SampleRate);
            }

            throw new NotSupportedException(
                $"Unsupported WASAPI extensible subformat {extensible.SubFormat} ({bits}-bit, {format.Channels} ch, {format.SampleRate} Hz).");
        }

        switch (format.Encoding)
        {
            case WaveFormatEncoding.IeeeFloat:
                return Create(CaptureSampleKind.Float, bits, bits, format.Channels, format.SampleRate);
            case WaveFormatEncoding.Pcm:
                return Create(CaptureSampleKind.Pcm, bits, bits, format.Channels, format.SampleRate);
            default:
                throw new NotSupportedException(
                    $"Unsupported WASAPI capture format {format.Encoding} ({bits}-bit, {format.Channels} ch, {format.SampleRate} Hz).");
        }
    }
}
