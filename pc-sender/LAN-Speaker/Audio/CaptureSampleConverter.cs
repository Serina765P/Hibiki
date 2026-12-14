using System;
using System.Buffers.Binary;
using LanSpeaker.Protocol;

namespace LanSpeaker.Audio;

/// <summary>
/// Converts raw little-endian WASAPI capture bytes into interleaved stereo float
/// frames at the capture sample rate. Supported inputs: IEEE float 32/64, PCM
/// 8/16/24/32-bit (including valid-bits-in-container). Mono is duplicated to both
/// channels; more than two channels uses channels 0 and 1 (front L/R) as stereo.
/// No resampling happens here; see <see cref="CapturePipeline"/>.
/// </summary>
public static class CaptureSampleConverter
{
    /// <summary>
    /// Converts <paramref name="data"/> into stereo interleaved floats in
    /// <paramref name="destination"/> and returns the number of samples written
    /// (always even). A trailing partial frame is ignored.
    /// </summary>
    public static int ConvertToStereoFloat(ReadOnlySpan<byte> data, CaptureFormat format, Span<float> destination)
    {
        ArgumentNullException.ThrowIfNull(format);

        int frameBytes = format.FrameBytes;
        int frames = data.Length / frameBytes;
        int samples = frames * ProtocolConstants.Channels;
        if (destination.Length < samples)
        {
            throw new ArgumentException($"Destination must hold at least {samples} samples.", nameof(destination));
        }

        if (frames == 0)
        {
            return 0;
        }

        int channels = format.Channels;
        int bytesPerSample = format.BytesPerSample;
        int outIndex = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            int frameOffset = frame * frameBytes;
            float left = DecodeSample(data.Slice(frameOffset, bytesPerSample), format);
            float right = channels > 1 ? DecodeSample(data.Slice(frameOffset + bytesPerSample, bytesPerSample), format) : left;
            destination[outIndex++] = left;
            destination[outIndex++] = right;
        }

        return samples;
    }

    public static float[] ConvertToStereoFloat(ReadOnlySpan<byte> data, CaptureFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);
        int frames = data.Length / format.FrameBytes;
        var destination = new float[frames * ProtocolConstants.Channels];
        int written = ConvertToStereoFloat(data, format, destination);
        if (written != destination.Length)
        {
            Array.Resize(ref destination, written);
        }

        return destination;
    }

    private static float DecodeSample(ReadOnlySpan<byte> sample, CaptureFormat format)
    {
        if (format.Kind == CaptureSampleKind.Float)
        {
            double value;
            if (format.ContainerBits == 64)
            {
                value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(sample));
            }
            else
            {
                value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(sample));
            }

            if (double.IsNaN(value))
            {
                return 0f;
            }

            if (value > 1.0)
            {
                return 1f;
            }

            if (value < -1.0)
            {
                return -1f;
            }

            return (float)value;
        }

        int raw;
        switch (format.ContainerBits)
        {
            case 8:
                // 8-bit WAV PCM is unsigned.
                raw = sample[0] - 128;
                break;
            case 16:
                raw = BinaryPrimitives.ReadInt16LittleEndian(sample);
                break;
            case 24:
                raw = sample[0] | (sample[1] << 8) | (sample[2] << 16);
                if ((raw & 0x800000) != 0)
                {
                    raw |= unchecked((int)0xFF000000);
                }

                break;
            case 32:
                raw = BinaryPrimitives.ReadInt32LittleEndian(sample);
                break;
            default:
                throw new NotSupportedException($"Unsupported PCM container width {format.ContainerBits} bits.");
        }

        int shift = format.ContainerBits - format.ValidBits;
        if (shift > 0)
        {
            raw >>= shift;
        }

        double scale = 1L << (format.ValidBits - 1);
        return (float)(raw / scale);
    }
}
