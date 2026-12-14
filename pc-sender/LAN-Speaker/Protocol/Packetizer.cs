using System;

namespace LanSpeaker.Protocol;

/// <summary>
/// Turns one packet worth of stereo 48 kHz float samples into a wire-ready LSPK
/// packet (or a silence keepalive packet). No compression is performed and the
/// sequence/timestamp values are supplied by the caller.
/// </summary>
public static class Packetizer
{
    /// <summary>
    /// Encodes <paramref name="stereoFrames"/> (exactly <c>frameCount * 2</c> samples)
    /// into a payload, applying gain and mute, and reports whether the payload is
    /// silent. <paramref name="audioIncomplete"/> sets SILENCE because the capture
    /// queue could not supply a full packet.
    /// </summary>
    public static byte[] BuildPayload(
        ModeSpec spec,
        ReadOnlySpan<float> stereoFrames,
        float gain,
        bool muted,
        bool audioIncomplete,
        out byte flags)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (stereoFrames.Length != spec.SamplesPerPacket)
        {
            throw new ArgumentException(
                $"Expected {spec.SamplesPerPacket} stereo samples for mode {spec.Name}, got {stereoFrames.Length}.",
                nameof(stereoFrames));
        }

        float effectiveGain = muted ? 0f : AudioPayloadEncoder.ClampGain(gain);
        var payload = new byte[spec.PayloadBytes];

        if (effectiveGain == 0f)
        {
            // Muted or zero gain: always emit an all-zero payload (keepalive cadence).
            flags = ProtocolConstants.FlagSilence;
            return payload;
        }

        bool anyNonZero = false;
        if (spec.Format == AudioFormat.Float32)
        {
            for (int i = 0; i < stereoFrames.Length; i++)
            {
                float value = AudioPayloadEncoder.ClampSample(stereoFrames[i] * effectiveGain);
                if (value != 0f)
                {
                    anyNonZero = true;
                }

                AudioPayloadEncoder.WriteFloat32BigEndian(value, payload.AsSpan(i * 4, 4));
            }
        }
        else
        {
            for (int i = 0; i < stereoFrames.Length; i++)
            {
                float value = AudioPayloadEncoder.ClampSample(stereoFrames[i] * effectiveGain);
                short quantized = AudioPayloadEncoder.QuantizePcm16(value);
                if (quantized != 0)
                {
                    anyNonZero = true;
                }

                AudioPayloadEncoder.WritePcm16BigEndian(quantized, payload.AsSpan(i * 2, 2));
            }
        }

        bool silent = audioIncomplete || !anyNonZero;
        flags = silent ? ProtocolConstants.FlagSilence : (byte)0;
        return payload;
    }

    /// <summary>
    /// Builds a main audio packet. <paramref name="stereoFrames"/> must contain
    /// exactly one packet of interleaved stereo samples; the caller is responsible
    /// for zero-padding an underrun and setting <paramref name="audioIncomplete"/>.
    /// </summary>
    public static AudioPacket BuildPacket(
        ModeSpec spec,
        uint sessionId,
        uint sequence,
        ulong timestampUs,
        ReadOnlySpan<float> stereoFrames,
        float gain = AudioPayloadEncoder.DefaultGain,
        bool muted = false,
        bool audioIncomplete = false)
    {
        byte[] payload = BuildPayload(spec, stereoFrames, gain, muted, audioIncomplete, out byte flags);
        return AudioPacket.Create(spec, sessionId, sequence, timestampUs, flags, payload);
    }
}
