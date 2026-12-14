using System;
using System.Buffers.Binary;
using System.Linq;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class AudioPacketTests
{
    private static readonly TestVectors Vectors = TestVectors.Load();

    [Fact]
    public void AllAudioVectors_ParseHeaderPlusPayload_AndRebuildByteExact()
    {
        foreach (AudioPacketVector v in Vectors.AudioPackets)
        {
            byte[] header = TestVectors.Hex(v.HeaderHex);
            byte[] payload = TestVectors.Hex(v.PayloadHex);
            byte[] packet = TestVectors.Hex(v.PacketHex);

            Assert.Equal(28, header.Length);
            Assert.Equal(v.PayloadLength, payload.Length);
            Assert.Equal(v.PacketBytes, packet.Length);
            Assert.Equal(28 + v.PayloadLength, v.PacketBytes);
            Assert.Equal(header, packet[..28]);
            Assert.Equal(payload, packet[28..]);

            // "headerHex + payloadHex" parses into all fields.
            AudioPacket fromParts = AudioPacket.Parse(header.Concat(payload).ToArray());
            AudioPacket fromPacket = AudioPacket.Parse(packet);
            AssertSamePacket(fromParts, fromPacket);
            AssertPacketMatchesVector(fromParts, v);

            // Re-serialization is byte-exact.
            Assert.Equal(packet, fromParts.ToBytes());
            Assert.Equal(packet, fromPacket.ToBytes());

            // Rebuilding from parsed fields (Create) is byte-exact too.
            AudioPacket rebuilt = AudioPacket.Create(
                ModeSpecs.Get(fromParts.Mode),
                fromParts.SessionId,
                fromParts.Sequence,
                fromParts.TimestampUs,
                fromParts.Flags,
                fromParts.Payload.Span);
            Assert.Equal(packet, rebuilt.ToBytes());
            Assert.Equal(v.HeaderHex, TestVectors.ToHex(rebuilt.ToBytes().AsSpan(0, 28)));
            Assert.Equal(v.PayloadHex, TestVectors.ToHex(rebuilt.Payload.Span));
        }
    }

    private static void AssertSamePacket(AudioPacket a, AudioPacket b)
    {
        Assert.Equal(a.Mode, b.Mode);
        Assert.Equal(a.Format, b.Format);
        Assert.Equal(a.Version, b.Version);
        Assert.Equal(a.Flags, b.Flags);
        Assert.Equal(a.SessionId, b.SessionId);
        Assert.Equal(a.Sequence, b.Sequence);
        Assert.Equal(a.TimestampUs, b.TimestampUs);
        Assert.Equal(a.FrameCount, b.FrameCount);
        Assert.Equal(a.PayloadLength, b.PayloadLength);
        Assert.Equal(a.Payload.ToArray(), b.Payload.ToArray());
    }

    private static void AssertPacketMatchesVector(AudioPacket packet, AudioPacketVector v)
    {
        Assert.Equal(ProtocolConstants.ProtocolVersion, packet.Version);
        Assert.Equal(v.Mode, packet.Spec.Name);
        Assert.Equal(v.ModeId, packet.ModeId);
        Assert.Equal((int)packet.Mode, v.ModeId);
        Assert.Equal(v.Format, packet.Spec.FormatName);
        Assert.Equal(v.FormatId, packet.FormatId);
        Assert.Equal((int)packet.Format, v.FormatId);
        Assert.Equal((byte)v.Flags, packet.Flags);
        Assert.Equal(v.SessionId, packet.SessionId);
        Assert.Equal(v.Sequence, packet.Sequence);
        Assert.Equal(v.TimestampUs, packet.TimestampUs);
        Assert.Equal(v.FrameCount, packet.FrameCount);
        Assert.Equal(v.PayloadLength, packet.PayloadLength);
        Assert.Equal(v.PacketBytes, packet.PacketBytes);
        Assert.Equal(v.PayloadHex, TestVectors.ToHex(packet.Payload.Span));
        Assert.Equal((v.Flags & 1) != 0, packet.IsSilence);
        Assert.Equal((v.Flags & 2) != 0, packet.IsRetransmit);
    }

    [Fact]
    public void LowSilenceHeartbeatVector_IsZeroPayloadWithSilenceFlag()
    {
        AudioPacketVector v = Vectors.Audio("low_silence_heartbeat");
        AudioPacket packet = AudioPacket.Parse(TestVectors.Hex(v.PacketHex));

        Assert.Equal(AudioMode.Low, packet.Mode);
        Assert.Equal(AudioFormat.Pcm16, packet.Format);
        Assert.True(packet.IsSilence);
        Assert.False(packet.IsRetransmit);
        Assert.Equal(0x12345678u, packet.SessionId);
        Assert.Equal(0u, packet.Sequence);
        Assert.Equal(1_000_000ul, packet.TimestampUs);
        Assert.Equal(240, packet.FrameCount);
        Assert.Equal(960, packet.PayloadLength);
        Assert.Equal(988, packet.PacketBytes);
        Assert.All(packet.Payload.ToArray(), b => Assert.Equal(0, b));
        Assert.Equal("4c53504b01000101123456780000000000000000000f424000f003c0", TestVectors.ToHex(packet.ToBytes().AsSpan(0, 28)));
    }

    [Fact]
    public void BalancedVector_SessionIdAboveIntMax_IsUnsigned()
    {
        AudioPacketVector v = Vectors.Audio("balanced_pcm16_stereo");
        AudioPacket packet = AudioPacket.Parse(TestVectors.Hex(v.PacketHex));

        Assert.Equal(0xF1234567u, packet.SessionId);
        Assert.Equal(4_045_620_583u, packet.SessionId);
        Assert.True(packet.SessionId > int.MaxValue);
        Assert.Equal(77u, packet.Sequence);
        Assert.Equal(250_000ul, packet.TimestampUs);
        Assert.Equal(AudioMode.Balanced, packet.Mode);
        // Header bytes 8..11 are 0xF1 0x23 0x45 0x67 big-endian.
        Assert.Equal(new byte[] { 0xF1, 0x23, 0x45, 0x67 }, packet.ToBytes()[8..12]);
        Assert.Equal(1948, packet.PacketBytes);
    }

    [Fact]
    public void MusicVector_UsesFloat32AndLargeTimestamp()
    {
        AudioPacketVector v = Vectors.Audio("music_float32_stereo");
        AudioPacket packet = AudioPacket.Parse(TestVectors.Hex(v.PacketHex));

        Assert.Equal(AudioMode.Music, packet.Mode);
        Assert.Equal(AudioFormat.Float32, packet.Format);
        Assert.Equal(2, packet.FormatId);
        Assert.Equal(1600u, packet.Sequence);
        Assert.Equal(9_000_000_000ul, packet.TimestampUs);
        Assert.True(packet.TimestampUs > uint.MaxValue);
        Assert.Equal(960, packet.FrameCount);
        Assert.Equal(7680, packet.PayloadLength);
        Assert.Equal(7708, packet.PacketBytes);
        Assert.False(packet.IsSilence);
        Assert.False(packet.IsRetransmit);

        // First float sample is 0.0, second 0.5 -> 00000000 3f000000 big-endian.
        Assert.Equal("000000003f000000", TestVectors.ToHex(packet.Payload.Span[..8]));
    }

    [Fact]
    public void MusicRetransmitVector_CarriesRetransmitFlag()
    {
        AudioPacketVector v = Vectors.Audio("music_float32_retransmit");
        AudioPacket packet = AudioPacket.Parse(TestVectors.Hex(v.PacketHex));

        Assert.Equal(AudioMode.Music, packet.Mode);
        Assert.Equal(2, packet.Flags);
        Assert.True(packet.IsRetransmit);
        Assert.False(packet.IsSilence);
        Assert.Equal(1599u, packet.Sequence);
        Assert.Equal(8_980_000_000ul, packet.TimestampUs);
        Assert.Equal(0x2Au, packet.SessionId);
        Assert.Equal(v.PayloadHex, TestVectors.ToHex(packet.Payload.Span));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(27)]
    public void TruncatedHeader_IsRejected(int length)
    {
        byte[] packet = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        byte[] truncated = packet[..length];

        Assert.False(AudioPacket.TryParse(truncated, out AudioPacket? parsed, out string? error));
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<ProtocolFormatException>(() => AudioPacket.Parse(truncated));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void BadMagic_IsRejected(int offset)
    {
        byte[] packet = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        packet[offset] ^= 0x01;

        AssertRejected(packet, "magic");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(255)]
    public void BadVersion_IsRejected(int version)
    {
        byte[] packet = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        packet[4] = (byte)version;

        AssertRejected(packet, "version");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(255)]
    public void UnknownModeId_IsRejected(int modeId)
    {
        byte[] packet = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        packet[5] = (byte)modeId;

        AssertRejected(packet, "mode");
    }

    [Fact]
    public void FormatNotMatchingMode_IsRejected()
    {
        byte[] low = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        low[6] = (byte)AudioFormat.Float32;
        AssertRejected(low, "format");

        byte[] music = TestVectors.Hex(Vectors.Audio("music_float32_stereo").PacketHex);
        music[6] = (byte)AudioFormat.Pcm16;
        AssertRejected(music, "format");

        byte[] bad = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        bad[6] = 3;
        AssertRejected(bad, "format");
    }

    [Fact]
    public void FrameCountMismatch_IsRejected()
    {
        byte[] packet = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24, 2), 239);

        AssertRejected(packet, "frameCount");
    }

    [Fact]
    public void PayloadLengthMismatch_IsRejected()
    {
        byte[] packet = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26, 2), 959);
        AssertRejected(packet, "payloadLength");

        byte[] other = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        BinaryPrimitives.WriteUInt16BigEndian(other.AsSpan(26, 2), 961);
        AssertRejected(other, "payloadLength");
    }

    [Fact]
    public void WrongTotalLength_IsRejected()
    {
        byte[] packet = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);

        byte[] extra = packet.Concat(new byte[] { 0x00 }).ToArray();
        AssertRejected(extra, "length");

        byte[] shortPacket = packet[..^1];
        AssertRejected(shortPacket, "length");

        byte[] headerOnly = packet[..28];
        AssertRejected(headerOnly, "length");

        byte[] empty = Array.Empty<byte>();
        Assert.False(AudioPacket.TryParse(empty, out _, out _));
    }

    [Fact]
    public void UnknownFlagBits_AreIgnoredAndPreserved()
    {
        byte[] original = TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex);
        byte[] withUnknown = (byte[])original.Clone();
        withUnknown[7] = 0x07; // SILENCE | RETRANSMIT | unknown bit 2

        AudioPacket parsed = AudioPacket.Parse(withUnknown);
        Assert.Equal(0x07, parsed.Flags);
        Assert.True(parsed.IsSilence);
        Assert.True(parsed.IsRetransmit);
        Assert.Equal(withUnknown, parsed.ToBytes());

        byte[] highBit = (byte[])original.Clone();
        highBit[7] = 0x80;
        AudioPacket parsedHigh = AudioPacket.Parse(highBit);
        Assert.Equal(0x80, parsedHigh.Flags);
        Assert.False(parsedHigh.IsSilence);
        Assert.False(parsedHigh.IsRetransmit);
        Assert.Equal(highBit, parsedHigh.ToBytes());
    }

    [Fact]
    public void Create_RejectsReservedFlagBitsAndWrongPayloadLength()
    {
        ModeSpec low = ModeSpecs.Low;
        byte[] payload = new byte[low.PayloadBytes];

        Assert.Throws<ArgumentOutOfRangeException>(() => AudioPacket.Create(low, 1, 0, 0, 0x04, payload));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioPacket.Create(low, 1, 0, 0, 0x80, payload));
        Assert.Throws<ArgumentException>(() => AudioPacket.Create(low, 1, 0, 0, 0, new byte[low.PayloadBytes - 1]));
        Assert.Throws<ArgumentException>(() => AudioPacket.Create(low, 1, 0, 0, 0, new byte[low.PayloadBytes + 1]));

        AudioPacket ok = AudioPacket.Create(low, 1, 0, 0, 0x03, payload);
        Assert.Equal(3, ok.Flags);
        Assert.Equal(988, ok.PacketBytes);
        Assert.Equal(0u, ok.Sequence);
    }

    [Fact]
    public void Create_SupportsBoundaryValuesAndRollover()
    {
        ModeSpec music = ModeSpecs.Music;
        byte[] payload = new byte[music.PayloadBytes];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        AudioPacket packet = AudioPacket.Create(music, uint.MaxValue, uint.MaxValue, ulong.MaxValue, 0x02, payload);
        byte[] bytes = packet.ToBytes();

        Assert.Equal(7708, bytes.Length);
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, bytes[8..12]);   // sessionId
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, bytes[12..16]);  // sequence
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }, bytes[16..24]);
        Assert.Equal(new byte[] { 0x03, 0xC0 }, bytes[24..26]);              // 960
        Assert.Equal(new byte[] { 0x1E, 0x00 }, bytes[26..28]);              // 7680
        Assert.Equal(bytes[28..], payload);

        AudioPacket reparsed = AudioPacket.Parse(bytes);
        Assert.Equal(uint.MaxValue, reparsed.SessionId);
        Assert.Equal(uint.MaxValue, reparsed.Sequence);
        Assert.Equal(ulong.MaxValue, reparsed.TimestampUs);
        Assert.Equal(0x02, reparsed.Flags);

        // The next sequence after 0xFFFFFFFF wraps to 0 (32-bit counter).
        SendSequence sequence = new(uint.MaxValue);
        Assert.Equal(uint.MaxValue, sequence.Take());
        Assert.Equal(0u, sequence.Next);
        Assert.Equal(0u, sequence.Take());
        Assert.Equal(1u, sequence.Next);
    }

    [Fact]
    public void AsRetransmit_OrsFlagWithoutTouchingOriginalOrOtherFields()
    {
        AudioPacketVector v = Vectors.Audio("music_float32_stereo");
        AudioPacket original = AudioPacket.Parse(TestVectors.Hex(v.PacketHex));
        AudioPacket retransmit = original.AsRetransmit();

        Assert.Equal(0x02, retransmit.Flags);
        Assert.True(retransmit.IsRetransmit);
        Assert.False(original.IsRetransmit);
        Assert.Equal(0x00, original.Flags);

        Assert.Equal(original.Mode, retransmit.Mode);
        Assert.Equal(original.Format, retransmit.Format);
        Assert.Equal(original.SessionId, retransmit.SessionId);
        Assert.Equal(original.Sequence, retransmit.Sequence);
        Assert.Equal(original.TimestampUs, retransmit.TimestampUs);
        Assert.Equal(original.FrameCount, retransmit.FrameCount);
        Assert.Equal(original.PayloadLength, retransmit.PayloadLength);
        Assert.Equal(original.Payload.ToArray(), retransmit.Payload.ToArray());

        byte[] originalBytes = original.ToBytes();
        byte[] retransmitBytes = retransmit.ToBytes();
        Assert.Equal(original.ToBytes(), originalBytes); // original serialization unchanged
        Assert.Equal(originalBytes.Length, retransmitBytes.Length);
        for (int i = 0; i < originalBytes.Length; i++)
        {
            if (i == 7)
            {
                Assert.Equal(0x02, retransmitBytes[i]);
            }
            else
            {
                Assert.Equal(originalBytes[i], retransmitBytes[i]);
            }
        }

        // Idempotent on an already-retransmitted packet.
        Assert.Equal(0x02, retransmit.AsRetransmit().Flags);
        // Silence + retransmit = 0x03.
        AudioPacket silence = AudioPacket.Parse(TestVectors.Hex(Vectors.Audio("low_silence_heartbeat").PacketHex));
        Assert.Equal(0x03, silence.AsRetransmit().Flags);
    }

    [Fact]
    public void WriteTo_AndWriteHeader_AreByteExact()
    {
        AudioPacketVector v = Vectors.Audio("music_float32_retransmit");
        byte[] expected = TestVectors.Hex(v.PacketHex);
        AudioPacket packet = AudioPacket.Parse(expected);

        var destination = new byte[packet.PacketBytes];
        packet.WriteTo(destination);
        Assert.Equal(expected, destination);

        var header = new byte[28];
        packet.WriteHeader(header);
        Assert.Equal(expected[..28], header);

        var overrideFlags = new byte[28];
        packet.WriteHeader(overrideFlags, 0x00);
        Assert.Equal(0x00, overrideFlags[7]);
        Assert.Equal(expected[..7], overrideFlags[..7]);
        Assert.Equal(expected[8..28], overrideFlags[8..28]);

        Assert.Throws<ArgumentException>(() => packet.WriteTo(new byte[packet.PacketBytes - 1]));
        Assert.Throws<ArgumentException>(() => packet.WriteHeader(new byte[27]));
    }

    [Fact]
    public void AllVectorPacketSizes_AreExact()
    {
        Assert.Equal(988, AudioPacket.Parse(TestVectors.Hex(Vectors.Audio("low_silence_heartbeat").PacketHex)).PacketBytes);
        Assert.Equal(988, AudioPacket.Parse(TestVectors.Hex(Vectors.Audio("low_pcm16_stereo").PacketHex)).PacketBytes);
        Assert.Equal(1948, AudioPacket.Parse(TestVectors.Hex(Vectors.Audio("balanced_pcm16_stereo").PacketHex)).PacketBytes);
        Assert.Equal(7708, AudioPacket.Parse(TestVectors.Hex(Vectors.Audio("music_float32_stereo").PacketHex)).PacketBytes);
        Assert.Equal(7708, AudioPacket.Parse(TestVectors.Hex(Vectors.Audio("music_float32_retransmit").PacketHex)).PacketBytes);
    }

    private static void AssertRejected(byte[] datagram, string expectedMessageFragment)
    {
        Assert.False(AudioPacket.TryParse(datagram, out AudioPacket? packet, out string? error));
        Assert.Null(packet);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains(expectedMessageFragment, error, StringComparison.OrdinalIgnoreCase);

        ProtocolFormatException ex = Assert.Throws<ProtocolFormatException>(() => AudioPacket.Parse(datagram));
        Assert.Equal(ProtocolErrorCodes.BadMessage, ex.ErrorCode);
    }
}
