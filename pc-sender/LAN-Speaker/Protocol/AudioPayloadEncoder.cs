using System;
using System.Buffers.Binary;

namespace LanSpeaker.Protocol;

/// <summary>
/// Converts stereo floating-point samples into the big-endian network payload
/// formats (PCM16BE / FLOAT32BE) used by LSPK audio packets (§5.2).
/// </summary>
public static class AudioPayloadEncoder
{
    public const float MinGain = 0f;
    public const float MaxGain = 2f;
    public const float DefaultGain = 1f;

    /// <summary>Clamps software gain to 0..200%; NaN falls back to unity gain.</summary>
    public static float ClampGain(float gain)
    {
        if (float.IsNaN(gain))
        {
            return DefaultGain;
        }

        return Math.Clamp(gain, MinGain, MaxGain);
    }

    /// <summary>Clamps a sample to [-1, 1]; NaN becomes silence and infinities saturate.</summary>
    public static float ClampSample(float sample)
    {
        if (float.IsNaN(sample))
        {
            return 0f;
        }

        if (sample > 1f)
        {
            return 1f;
        }

        if (sample < -1f)
        {
            return -1f;
        }

        return sample == 0f ? 0f : sample;
    }

    /// <summary>
    /// Quantizes a clamped sample to signed 16-bit using a 32768 full-scale mapping:
    /// +1.0 -> 32767, -1.0 -> -32768, 0.5 -> 16384, -0.5 -> -16384.
    /// </summary>
    public static short QuantizePcm16(float sample)
    {
        float clamped = ClampSample(sample);
        int scaled = (int)MathF.Round(clamped * 32768f, MidpointRounding.AwayFromZero);
        if (scaled > short.MaxValue)
        {
            scaled = short.MaxValue;
        }
        else if (scaled < short.MinValue)
        {
            scaled = short.MinValue;
        }

        return (short)scaled;
    }

    public static void WritePcm16BigEndian(short value, Span<byte> destination)
    {
        if (destination.Length < 2)
        {
            throw new ArgumentException("Destination must be at least 2 bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteInt16BigEndian(destination, value);
    }

    public static void WriteFloat32BigEndian(float value, Span<byte> destination)
    {
        if (destination.Length < 4)
        {
            throw new ArgumentException("Destination must be at least 4 bytes.", nameof(destination));
        }

        float normalized = ClampSample(value);
        BinaryPrimitives.WriteInt32BigEndian(destination, BitConverter.SingleToInt32Bits(normalized));
    }

    /// <summary>Encodes interleaved stereo samples as PCM16 big-endian.</summary>
    public static void EncodePcm16BigEndian(ReadOnlySpan<float> samples, Span<byte> destination)
    {
        if (destination.Length < samples.Length * 2)
        {
            throw new ArgumentException($"Destination must be at least {samples.Length * 2} bytes.", nameof(destination));
        }

        for (int i = 0; i < samples.Length; i++)
        {
            short value = QuantizePcm16(samples[i]);
            BinaryPrimitives.WriteInt16BigEndian(destination.Slice(i * 2, 2), value);
        }
    }

    /// <summary>Encodes interleaved stereo samples as IEEE-754 binary32 big-endian.</summary>
    public static void EncodeFloat32BigEndian(ReadOnlySpan<float> samples, Span<byte> destination)
    {
        if (destination.Length < samples.Length * 4)
        {
            throw new ArgumentException($"Destination must be at least {samples.Length * 4} bytes.", nameof(destination));
        }

        for (int i = 0; i < samples.Length; i++)
        {
            float value = ClampSample(samples[i]);
            BinaryPrimitives.WriteInt32BigEndian(destination.Slice(i * 4, 4), BitConverter.SingleToInt32Bits(value));
        }
    }
}
