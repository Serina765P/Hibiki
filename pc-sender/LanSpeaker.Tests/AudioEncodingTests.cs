using System;
using System.Buffers.Binary;
using System.Linq;
using LanSpeaker.Core;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class AudioEncodingTests
{
    private static readonly TestVectors Vectors = TestVectors.Load();

    // ---- PCM16 / float32 network byte conversion ---------------------------

    [Theory]
    [InlineData(0f, 0)]
    [InlineData(1f, 32767)]
    [InlineData(-1f, -32768)]
    [InlineData(0.5f, 16384)]
    [InlineData(-0.5f, -16384)]
    [InlineData(0.25f, 8192)]
    [InlineData(-0.25f, -8192)]
    [InlineData(0.125f, 4096)]
    [InlineData(0.75f, 24576)]
    [InlineData(1.5f, 32767)]
    [InlineData(-1.5f, -32768)]
    [InlineData(float.NaN, 0)]
    [InlineData(float.PositiveInfinity, 32767)]
    [InlineData(float.NegativeInfinity, -32768)]
    [InlineData(1f / 65536f, 1)]
    [InlineData(-1f / 65536f, -1)]
    public void QuantizePcm16_MapsAndClampsDeterministically(float sample, int expected)
    {
        Assert.Equal((short)expected, AudioPayloadEncoder.QuantizePcm16(sample));
    }

    [Fact]
    public void EncodePcm16BigEndian_UsesBigEndianInterleavedSamples()
    {
        float[] samples = { 0f, 1f, -1f, 0.5f, -0.5f, 0.25f, -0.25f, 0.125f };
        var bytes = new byte[samples.Length * 2];

        AudioPayloadEncoder.EncodePcm16BigEndian(samples, bytes);

        Assert.Equal("00007fff80004000c0002000e0001000", TestVectors.ToHex(bytes));
        Assert.Equal(new byte[] { 0x7F, 0xFF }, bytes[2..4]);   // +1.0 -> 7FFF big-endian
        Assert.Equal(new byte[] { 0x80, 0x00 }, bytes[4..6]);   // -1.0 -> 8000 big-endian
        Assert.Equal(new byte[] { 0x40, 0x00 }, bytes[6..8]);   // +0.5 -> 4000
        Assert.Equal(new byte[] { 0xC0, 0x00 }, bytes[8..10]);  // -0.5 -> C000
        Assert.Equal(new byte[] { 0x20, 0x00 }, bytes[10..12]); // +0.25 -> 2000
        Assert.Equal(new byte[] { 0xE0, 0x00 }, bytes[12..14]); // -0.25 -> E000
        Assert.Equal(new byte[] { 0x10, 0x00 }, bytes[14..16]); // +0.125 -> 1000
    }

    [Fact]
    public void EncodeFloat32BigEndian_UsesIeee754BigEndianInterleavedSamples()
    {
        float[] samples = { 0f, 0.5f, -0.5f, 1f, -1f, 0.25f, -0.25f, 0.125f };
        var bytes = new byte[samples.Length * 4];

        AudioPayloadEncoder.EncodeFloat32BigEndian(samples, bytes);

        Assert.Equal("000000003f000000bf0000003f800000bf8000003e800000be8000003e000000", TestVectors.ToHex(bytes));
        Assert.Equal(0x3F800000, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(12, 4)));  // 1.0f
        Assert.Equal(unchecked((int)0xBF800000), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4))); // -1.0f
    }

    [Fact]
    public void Encoders_ClampSaturationAndNormalizeNegativeZero()
    {
        var pcm = new byte[8];
        AudioPayloadEncoder.EncodePcm16BigEndian(new[] { 2f, -2f, float.NaN, -0.0f }, pcm);
        Assert.Equal("7fff800000000000", TestVectors.ToHex(pcm));

        var flt = new byte[16];
        AudioPayloadEncoder.EncodeFloat32BigEndian(new[] { 2f, -2f, float.NaN, -0.0f }, flt);
        Assert.Equal("3f800000bf8000000000000000000000", TestVectors.ToHex(flt));
    }

    [Fact]
    public void Encoders_RejectTooSmallDestination()
    {
        Assert.Throws<ArgumentException>(() => AudioPayloadEncoder.EncodePcm16BigEndian(new float[4], new byte[7]));
        Assert.Throws<ArgumentException>(() => AudioPayloadEncoder.EncodeFloat32BigEndian(new float[4], new byte[15]));
        Assert.Throws<ArgumentException>(() => AudioPayloadEncoder.WritePcm16BigEndian(1, new byte[1]));
        Assert.Throws<ArgumentException>(() => AudioPayloadEncoder.WriteFloat32BigEndian(1f, new byte[3]));
    }

    [Fact]
    public void ClampGain_EnforcesZeroToTwoHundredPercentRange()
    {
        Assert.Equal(0f, AudioPayloadEncoder.ClampGain(-1f));
        Assert.Equal(0f, AudioPayloadEncoder.ClampGain(0f));
        Assert.Equal(0.5f, AudioPayloadEncoder.ClampGain(0.5f));
        Assert.Equal(1f, AudioPayloadEncoder.ClampGain(1f));
        Assert.Equal(2f, AudioPayloadEncoder.ClampGain(2f));
        Assert.Equal(2f, AudioPayloadEncoder.ClampGain(5f));
        Assert.Equal(1f, AudioPayloadEncoder.ClampGain(float.NaN));
        Assert.Equal(2f, AudioPayloadEncoder.ClampGain(float.PositiveInfinity));
        Assert.Equal(0f, AudioPayloadEncoder.ClampGain(float.NegativeInfinity));
    }

    [Fact]
    public void VectorPayloads_DecodeToFloatsAndReEncodeByteExact()
    {
        foreach (AudioPacketVector v in Vectors.AudioPackets)
        {
            ModeSpec spec = ModeSpecs.Get(AudioPacket.Parse(TestVectors.Hex(v.PacketHex)).Mode);
            byte[] payload = TestVectors.Hex(v.PayloadHex);
            int sampleCount = spec.SamplesPerPacket;
            var samples = new float[sampleCount];

            if (spec.Format == AudioFormat.Pcm16)
            {
                Assert.Equal(sampleCount * 2, payload.Length);
                for (int i = 0; i < sampleCount; i++)
                {
                    short raw = BinaryPrimitives.ReadInt16BigEndian(payload.AsSpan(i * 2, 2));
                    samples[i] = raw / 32768f;
                }

                var reencoded = new byte[payload.Length];
                AudioPayloadEncoder.EncodePcm16BigEndian(samples, reencoded);
                Assert.Equal(v.PayloadHex, TestVectors.ToHex(reencoded));
            }
            else
            {
                Assert.Equal(sampleCount * 4, payload.Length);
                for (int i = 0; i < sampleCount; i++)
                {
                    int bits = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(i * 4, 4));
                    samples[i] = BitConverter.Int32BitsToSingle(bits);
                }

                var reencoded = new byte[payload.Length];
                AudioPayloadEncoder.EncodeFloat32BigEndian(samples, reencoded);
                Assert.Equal(v.PayloadHex, TestVectors.ToHex(reencoded));
            }
        }
    }

    // ---- Packetizer ---------------------------------------------------------

    [Fact]
    public void Packetizer_BuildsWireReadyPacketsForAllThreeModes()
    {
        foreach (ModeSpec spec in ModeSpecs.All)
        {
            var samples = new float[spec.SamplesPerPacket];
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = (i % 4) switch
                {
                    0 => 0.5f,
                    1 => -0.5f,
                    2 => 0.25f,
                    _ => -0.25f,
                };
            }

            uint session = 0xDEADBEEFu;
            uint sequence = 0x01020304u;
            ulong timestamp = 123_456_789ul;
            AudioPacket packet = Packetizer.BuildPacket(spec, session, sequence, timestamp, samples, gain: 1f, muted: false, audioIncomplete: false);

            Assert.Equal(spec.Mode, packet.Mode);
            Assert.Equal(spec.Format, packet.Format);
            Assert.Equal(spec.ModeId, packet.ModeId);
            Assert.Equal(spec.FormatId, packet.FormatId);
            Assert.Equal(0, packet.Flags);
            Assert.Equal(session, packet.SessionId);
            Assert.Equal(sequence, packet.Sequence);
            Assert.Equal(timestamp, packet.TimestampUs);
            Assert.Equal(spec.FrameCount, packet.FrameCount);
            Assert.Equal(spec.PayloadBytes, packet.PayloadLength);
            Assert.Equal(spec.PacketBytes, packet.PacketBytes);

            byte[] bytes = packet.ToBytes();
            Assert.Equal(spec.PacketBytes, bytes.Length);
            Assert.Equal(spec.PacketBytes, ProtocolConstants.AudioHeaderBytes + spec.PayloadBytes);
            Assert.Equal(spec == ModeSpecs.Low ? 988 : spec == ModeSpecs.Balanced ? 1948 : 7708, bytes.Length);

            AudioPacket parsed = AudioPacket.Parse(bytes);
            Assert.Equal(packet.Mode, parsed.Mode);
            Assert.Equal(packet.Sequence, parsed.Sequence);
            Assert.Equal(packet.Payload.ToArray(), parsed.Payload.ToArray());
            Assert.False(parsed.IsSilence);
            Assert.False(parsed.IsRetransmit);

            // Header byte layout: magic/version/mode/format/flags/session/seq/timestamp/frameCount/payloadLength.
            Assert.Equal("LSPK"u8.ToArray(), bytes[..4]);
            Assert.Equal(1, bytes[4]);
            Assert.Equal(spec.ModeId, bytes[5]);
            Assert.Equal(spec.FormatId, bytes[6]);
            Assert.Equal(0, bytes[7]);
            Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, bytes[8..12]);
            Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, bytes[12..16]);
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x07, 0x5B, 0xCD, 0x15 }, bytes[16..24]);
            Assert.Equal((ushort)spec.FrameCount, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(24, 2)));
            Assert.Equal((ushort)spec.PayloadBytes, BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(26, 2)));

            // First frame interleaved: L=0.5, R=-0.5 big-endian.
            string expectedPrefix = spec.Format == AudioFormat.Pcm16 ? "4000c000" : "3f000000bf000000";
            Assert.Equal(expectedPrefix, TestVectors.ToHex(bytes.AsSpan(28, spec.Format == AudioFormat.Pcm16 ? 4 : 8)));
        }
    }

    [Fact]
    public void Packetizer_InterleavesLeftAndRightChannels()
    {
        ModeSpec low = ModeSpecs.Low;
        var samples = new float[low.SamplesPerPacket];
        samples[0] = 0.5f;   // L0
        samples[1] = -0.5f;  // R0
        samples[2] = 0.25f;  // L1
        samples[3] = -0.25f; // R1

        AudioPacket packet = Packetizer.BuildPacket(low, 1, 0, 0, samples);
        byte[] payload = packet.Payload.ToArray();

        Assert.Equal("4000c0002000e000", TestVectors.ToHex(payload.AsSpan(0, 8)));
        Assert.All(payload[8..], b => Assert.Equal(0, b));
        Assert.False(packet.IsSilence); // non-zero content => not a silence packet
    }

    [Fact]
    public void Packetizer_AllZeroSamples_SetsSilenceFlagAndZeroPayload()
    {
        foreach (ModeSpec spec in ModeSpecs.All)
        {
            AudioPacket packet = Packetizer.BuildPacket(spec, 1, 0, 0, new float[spec.SamplesPerPacket]);

            Assert.True(packet.IsSilence);
            Assert.Equal(ProtocolConstants.FlagSilence, packet.Flags);
            Assert.False(packet.IsRetransmit);
            Assert.All(packet.Payload.ToArray(), b => Assert.Equal(0, b));
            Assert.Equal(spec.PayloadBytes, packet.PayloadLength);
        }
    }

    [Fact]
    public void Packetizer_NegativeZeroOnlyPayload_IsSilent()
    {
        ModeSpec low = ModeSpecs.Low;
        var samples = Enumerable.Repeat(-0.0f, low.SamplesPerPacket).ToArray();
        AudioPacket packet = Packetizer.BuildPacket(low, 1, 0, 0, samples);

        Assert.True(packet.IsSilence);
        Assert.All(packet.Payload.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Packetizer_TinyPcmSampleRoundingToZero_IsMarkedSilent()
    {
        ModeSpec low = ModeSpecs.Low;
        var samples = new float[low.SamplesPerPacket];
        samples[0] = 0.000001f; // quantizes to 0
        AudioPacket pcmPacket = Packetizer.BuildPacket(low, 1, 0, 0, samples);
        Assert.True(pcmPacket.IsSilence);
        Assert.All(pcmPacket.Payload.ToArray(), b => Assert.Equal(0, b));

        ModeSpec music = ModeSpecs.Music;
        var musicSamples = new float[music.SamplesPerPacket];
        musicSamples[0] = 0.000001f; // float payload preserves it
        AudioPacket floatPacket = Packetizer.BuildPacket(music, 1, 0, 0, musicSamples);
        Assert.False(floatPacket.IsSilence);
        Assert.NotEqual(0, Math.Abs(BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(floatPacket.Payload.Span[..4]))));
    }

    [Fact]
    public void Packetizer_GainIsAppliedBeforeEncodingAndClamped()
    {
        ModeSpec low = ModeSpecs.Low;
        var samples = new float[low.SamplesPerPacket];
        samples[0] = 0.5f;
        samples[1] = -0.5f;
        samples[2] = 0.25f;
        samples[3] = -0.25f;

        // 50% gain: 0.5 -> 0.25 -> 0x2000; -0.5 -> -0.25 -> 0xE000.
        AudioPacket half = Packetizer.BuildPacket(low, 1, 0, 0, samples, gain: 0.5f);
        Assert.Equal("2000e0001000f000", TestVectors.ToHex(half.Payload.Span[..8]));
        Assert.False(half.IsSilence);

        // 200% gain: 0.25 -> 0.5 -> 0x4000; 0.5 -> 1.0 -> 0x7FFF (clamped).
        AudioPacket doubled = Packetizer.BuildPacket(low, 1, 0, 0, samples, gain: 2.0f);
        Assert.Equal("7fff80004000c000", TestVectors.ToHex(doubled.Payload.Span[..8]));

        // 200% gain on a signal of 0.75 clips to +1.0.
        var loud = new float[low.SamplesPerPacket];
        loud[0] = 0.75f;
        loud[1] = -0.75f;
        AudioPacket clipped = Packetizer.BuildPacket(low, 1, 0, 0, loud, gain: 2.0f);
        Assert.Equal("7fff8000", TestVectors.ToHex(clipped.Payload.Span[..4]));

        // Gain above 200% is clamped to 200%; negative gain clamps to 0 (silence).
        AudioPacket beyond = Packetizer.BuildPacket(low, 1, 0, 0, samples, gain: 10f);
        Assert.Equal(TestVectors.ToHex(doubled.Payload.Span[..8]), TestVectors.ToHex(beyond.Payload.Span[..8]));
        AudioPacket negative = Packetizer.BuildPacket(low, 1, 0, 0, samples, gain: -2f);
        Assert.True(negative.IsSilence);
        Assert.All(negative.Payload.ToArray(), b => Assert.Equal(0, b));

        // NaN gain behaves as unity.
        AudioPacket nanGain = Packetizer.BuildPacket(low, 1, 0, 0, samples, gain: float.NaN);
        Assert.Equal("4000c0002000e000", TestVectors.ToHex(nanGain.Payload.Span[..8]));
    }

    [Fact]
    public void Packetizer_FloatGainAndMute()
    {
        ModeSpec music = ModeSpecs.Music;
        var samples = new float[music.SamplesPerPacket];
        samples[0] = 0.5f;
        samples[1] = -0.25f;
        samples[2] = 0.75f;

        AudioPacket doubled = Packetizer.BuildPacket(music, 1, 0, 0, samples, gain: 2.0f);
        float[] values = DecodeFloats(doubled);
        Assert.Equal(1.0f, values[0]);
        Assert.Equal(-0.5f, values[1]);
        Assert.Equal(1.0f, values[2]); // clamped
        Assert.False(doubled.IsSilence);

        AudioPacket muted = Packetizer.BuildPacket(music, 1, 0, 0, samples, gain: 2.0f, muted: true);
        Assert.True(muted.IsSilence);
        Assert.Equal(ProtocolConstants.FlagSilence, muted.Flags);
        Assert.All(muted.Payload.ToArray(), b => Assert.Equal(0, b));

        AudioPacket zeroGain = Packetizer.BuildPacket(music, 1, 0, 0, samples, gain: 0f);
        Assert.True(zeroGain.IsSilence);
        Assert.All(zeroGain.Payload.ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void Packetizer_IncompleteCapture_SetsSilenceFlagWhileKeepingProvidedSamples()
    {
        ModeSpec low = ModeSpecs.Low;
        var samples = new float[low.SamplesPerPacket];
        samples[0] = 0.5f;
        samples[1] = -0.5f;

        AudioPacket packet = Packetizer.BuildPacket(low, 1, 0, 0, samples, audioIncomplete: true);

        Assert.True(packet.IsSilence);
        Assert.Equal(ProtocolConstants.FlagSilence, packet.Flags);
        Assert.Equal("4000c000", TestVectors.ToHex(packet.Payload.Span[..4]));
        Assert.All(packet.Payload.Span[4..].ToArray(), b => Assert.Equal(0, b));

        // Even a fully non-zero payload is flagged SILENCE when capture was incomplete,
        // while the same samples without underrun are not silent.
        var full = Enumerable.Repeat(0.5f, low.SamplesPerPacket).ToArray();
        AudioPacket flagged = Packetizer.BuildPacket(low, 1, 0, 0, full, audioIncomplete: true);
        Assert.True(flagged.IsSilence);
        AudioPacket normal = Packetizer.BuildPacket(low, 1, 0, 0, full);
        Assert.False(normal.IsSilence);
        Assert.Equal(flagged.Payload.ToArray(), normal.Payload.ToArray());
    }

    [Fact]
    public void Packetizer_RejectsWrongSampleCount()
    {
        ModeSpec low = ModeSpecs.Low;
        Assert.Throws<ArgumentException>(() => Packetizer.BuildPacket(low, 1, 0, 0, new float[low.SamplesPerPacket - 2]));
        Assert.Throws<ArgumentException>(() => Packetizer.BuildPacket(low, 1, 0, 0, new float[low.SamplesPerPacket + 2]));
        Assert.Throws<ArgumentException>(() => Packetizer.BuildPayload(low, new float[10], 1f, false, false, out _));
    }

    [Fact]
    public void Packetizer_MusicPacketMatchesVectorHeaderLayout()
    {
        AudioPacketVector v = Vectors.Audio("music_float32_stereo");
        AudioPacket vectorPacket = AudioPacket.Parse(TestVectors.Hex(v.PacketHex));
        ModeSpec music = ModeSpecs.Music;

        var samples = new float[music.SamplesPerPacket];
        for (int i = 0; i < music.FrameCount; i++)
        {
            (samples[i * 2], samples[i * 2 + 1]) = VectorFloatPair(i);
        }

        AudioPacket built = Packetizer.BuildPacket(music, v.SessionId, v.Sequence, v.TimestampUs, samples);
        Assert.Equal(v.PacketHex, TestVectors.ToHex(built.ToBytes()));
        Assert.Equal(vectorPacket.Payload.ToArray(), built.Payload.ToArray());
        Assert.Equal(v.HeaderHex, TestVectors.ToHex(built.ToBytes().AsSpan(0, 28)));
    }

    private static (float Left, float Right) VectorFloatPair(int frame)
    {
        float[] cycle = { 0.0f, 0.5f, -0.5f, 1.0f, -1.0f, 0.25f, -0.25f, 0.125f };
        return (cycle[frame % cycle.Length], cycle[(frame * 3 + 1) % cycle.Length]);
    }

    [Fact]
    public void Packetizer_PcmVectorPayloadReconstructsFromQuantizedPattern()
    {
        AudioPacketVector v = Vectors.Audio("balanced_pcm16_stereo");
        AudioPacket vectorPacket = AudioPacket.Parse(TestVectors.Hex(v.PacketHex));
        ModeSpec balanced = ModeSpecs.Balanced;

        var samples = new float[balanced.SamplesPerPacket];
        for (int frame = 0; frame < balanced.FrameCount; frame++)
        {
            int left = ((frame * 131) % 65536) - 32768;
            int right = ((frame * 257 + 1000) % 65536) - 32768;
            samples[frame * 2] = left / 32768f;
            samples[frame * 2 + 1] = right / 32768f;
        }

        AudioPacket built = Packetizer.BuildPacket(balanced, v.SessionId, v.Sequence, v.TimestampUs, samples);
        Assert.Equal(v.PacketHex, TestVectors.ToHex(built.ToBytes()));
        Assert.Equal(vectorPacket.Payload.ToArray(), built.Payload.ToArray());
    }

    // ---- SendSequence / SendCursor -----------------------------------------

    [Fact]
    public void SendSequence_StartsAtZeroResetsAndWrapsAt32Bits()
    {
        var sequence = new SendSequence();
        Assert.Equal(0u, sequence.Next);
        Assert.Equal(0u, sequence.Take());
        Assert.Equal(1u, sequence.Next);
        Assert.Equal(1u, sequence.Take());
        Assert.Equal(2u, sequence.Take());
        sequence.Reset();
        Assert.Equal(0u, sequence.Next);
        Assert.Equal(0u, sequence.Take());

        var nearMax = new SendSequence(0xFFFFFFFEu);
        Assert.Equal(0xFFFFFFFEu, nearMax.Take());
        Assert.Equal(0xFFFFFFFFu, nearMax.Take());
        Assert.Equal(0u, nearMax.Take());
        Assert.Equal(1u, nearMax.Take());
        Assert.Equal(2u, nearMax.Next);

        var max = new SendSequence(uint.MaxValue);
        Assert.Equal(uint.MaxValue, max.Take());
        Assert.Equal(0u, max.Take());
    }

    [Fact]
    public void SendCursor_StartPauseResumeAndFailedSwitchPreserveSequence()
    {
        var cursor = new SendCursor(AudioMode.Low);
        Assert.False(cursor.Running);
        Assert.False(cursor.CanSend);

        cursor.Start(AudioMode.Balanced);
        Assert.True(cursor.Running);
        Assert.False(cursor.Paused);
        Assert.True(cursor.CanSend);
        Assert.Equal(AudioMode.Balanced, cursor.Mode);
        Assert.Equal(0u, cursor.NextSequence);

        Assert.Equal(0u, cursor.TakeSequence());
        Assert.Equal(1u, cursor.TakeSequence());
        Assert.Equal(2u, cursor.PeekSequence());

        // PC-initiated pause: no sequence consumed, nothing may be sent.
        cursor.Pause();
        Assert.True(cursor.Paused);
        Assert.False(cursor.CanSend);
        Assert.Equal(2u, cursor.NextSequence);
        Assert.Throws<InvalidOperationException>(() => cursor.TakeSequence());

        // Rejected switch: resume old mode without resetting sequence.
        cursor.Resume();
        Assert.False(cursor.Paused);
        Assert.Equal(AudioMode.Balanced, cursor.Mode);
        Assert.Equal(2u, cursor.TakeSequence());
        Assert.Equal(3u, cursor.NextSequence);
    }

    [Fact]
    public void SendCursor_SuccessfulSwitchResetsSequenceAndStaysPausedUntilResume()
    {
        var cursor = new SendCursor(AudioMode.Balanced);
        cursor.Start(AudioMode.Balanced);
        Assert.Equal(0u, cursor.TakeSequence());
        Assert.Equal(1u, cursor.TakeSequence());
        Assert.Equal(2u, cursor.TakeSequence());

        cursor.SwitchModeAndPause(AudioMode.Music);
        Assert.Equal(AudioMode.Music, cursor.Mode);
        Assert.True(cursor.Running);
        Assert.True(cursor.Paused);
        Assert.Equal(0u, cursor.NextSequence);
        Assert.False(cursor.CanSend);

        cursor.Resume();
        Assert.False(cursor.Paused);
        Assert.Equal(0u, cursor.TakeSequence());
        Assert.Equal(1u, cursor.TakeSequence());

        // Changing modes again resets per protocol (including music -> music re-apply).
        cursor.SwitchModeAndPause(AudioMode.Music);
        cursor.Resume();
        Assert.Equal(0u, cursor.TakeSequence());
    }

    [Fact]
    public void SendCursor_StartResetsPreviousStateAndStopDisablesSending()
    {
        var cursor = new SendCursor(AudioMode.Low);
        cursor.Start(AudioMode.Low);
        cursor.TakeSequence();
        cursor.Pause();

        // A new session starts fresh at sequence 0 even if previously paused mid-switch.
        cursor.Start(AudioMode.Music);
        Assert.Equal(AudioMode.Music, cursor.Mode);
        Assert.Equal(0u, cursor.NextSequence);
        Assert.False(cursor.Paused);
        Assert.Equal(0u, cursor.TakeSequence());

        cursor.Stop();
        Assert.False(cursor.Running);
        Assert.False(cursor.CanSend);
        Assert.Throws<InvalidOperationException>(() => cursor.TakeSequence());

        cursor.Resume();
        Assert.False(cursor.Running);
        Assert.False(cursor.CanSend);
    }

    private static float[] DecodeFloats(AudioPacket packet)
    {
        var values = new float[packet.PayloadLength / 4];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(packet.Payload.Span.Slice(i * 4, 4)));
        }

        return values;
    }
}
