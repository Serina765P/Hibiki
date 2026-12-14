using System;
using System.Buffers.Binary;
using System.Linq;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class NackPacketTests
{
    private static readonly TestVectors Vectors = TestVectors.Load();

    [Fact]
    public void AllNackVectors_ParseAndRebuildByteExact()
    {
        foreach (NackPacketVector v in Vectors.NackPackets)
        {
            byte[] header = TestVectors.Hex(v.HeaderHex);
            byte[] packet = TestVectors.Hex(v.PacketHex);
            Assert.Equal(16, header.Length);
            Assert.Equal(v.PacketBytes, packet.Length);
            Assert.Equal(16 + 4 * v.Count, v.PacketBytes);
            Assert.Equal(header, packet[..16]);

            NackPacket parsed = NackPacket.Parse(packet);
            Assert.Equal(ProtocolConstants.ProtocolVersion, parsed.Version);
            Assert.Equal((byte)2, parsed.ModeId);
            Assert.Equal(v.ModeId, parsed.ModeId);
            Assert.Equal(v.Mode, "music");
            Assert.Equal(v.SessionId, parsed.SessionId);
            Assert.Equal((ushort)v.RequestId, parsed.RequestId);
            Assert.Equal(0, parsed.Reserved);
            Assert.Equal(v.Count, parsed.Count);
            Assert.Equal(v.Sequences, parsed.Sequences);

            // Byte-exact rebuild from parsed fields.
            Assert.Equal(packet, parsed.ToBytes());
            Assert.Equal(v.HeaderHex, TestVectors.ToHex(parsed.ToBytes().AsSpan(0, 16)));

            // Byte-exact rebuild through Create().
            NackPacket created = NackPacket.Create(v.SessionId, (ushort)v.RequestId, v.Sequences.ToArray());
            Assert.Equal(packet, created.ToBytes());
            Assert.Equal(header, created.ToBytes()[..16]);
        }
    }

    [Fact]
    public void SingleVector_FieldsAreExact()
    {
        NackPacketVector v = Vectors.Nack("nack_music_single");
        NackPacket nack = NackPacket.Parse(TestVectors.Hex(v.PacketHex));

        Assert.Equal(0x12345678u, nack.SessionId);
        Assert.Equal((ushort)7, nack.RequestId);
        Assert.Equal(1, nack.Count);
        Assert.Equal(new uint[] { 42 }, nack.Sequences);
        Assert.Equal(20, nack.PacketBytes);
        Assert.Equal("4c534e4b010200011234567800070000", TestVectors.ToHex(nack.ToBytes().AsSpan(0, 16)));
        Assert.Equal("4c534e4b0102000112345678000700000000002a", TestVectors.ToHex(nack.ToBytes()));
    }

    [Fact]
    public void MultipleVector_FieldsAreExact()
    {
        NackPacketVector v = Vectors.Nack("nack_music_multiple");
        NackPacket nack = NackPacket.Parse(TestVectors.Hex(v.PacketHex));

        Assert.Equal(42u, nack.SessionId);
        Assert.Equal((ushort)65535, nack.RequestId);
        Assert.Equal(4, nack.Count);
        Assert.Equal(new uint[] { 1598, 1599, 1601, 1602 }, nack.Sequences);
        Assert.Equal(32, nack.PacketBytes);
        // Header: magic, version=1, mode=2, count=4, session=42, requestId=0xFFFF, reserved=0.
        Assert.Equal("4c534e4b010200040000002affff0000", TestVectors.ToHex(nack.ToBytes().AsSpan(0, 16)));
    }

    [Fact]
    public void MaxSequences64_IsAccepted()
    {
        uint[] sequences = Enumerable.Range(1000, 64).Select(i => (uint)i).ToArray();
        NackPacket nack = NackPacket.Create(0xCAFEBABE, 1234, sequences);
        byte[] bytes = nack.ToBytes();

        Assert.Equal(64, nack.Count);
        Assert.Equal(272, bytes.Length);
        Assert.Equal(272, ProtocolConstants.MaxNackPacketBytes);

        NackPacket parsed = NackPacket.Parse(bytes);
        Assert.Equal(sequences, parsed.Sequences);
        Assert.Equal(bytes, parsed.ToBytes());
        Assert.Equal(0xCAFEBABE, parsed.SessionId);
        Assert.Equal((ushort)1234, parsed.RequestId);
    }

    [Fact]
    public void UnsortedSequences_AreAcceptedAndPreservedInOrder()
    {
        uint[] sequences = { 500, 1, 0xFFFFFFFF, 42 };
        NackPacket nack = NackPacket.Create(7, 0, sequences);
        NackPacket parsed = NackPacket.Parse(nack.ToBytes());

        Assert.Equal(sequences, parsed.Sequences);
        Assert.Equal(nack.ToBytes(), parsed.ToBytes());
    }

    [Fact]
    public void BoundaryValues_RoundTrip()
    {
        NackPacket nack = NackPacket.Create(uint.MaxValue, ushort.MaxValue, new uint[] { 0, uint.MaxValue });
        byte[] bytes = nack.ToBytes();
        NackPacket parsed = NackPacket.Parse(bytes);

        Assert.Equal(uint.MaxValue, parsed.SessionId);
        Assert.Equal(ushort.MaxValue, parsed.RequestId);
        Assert.Equal(0, parsed.Reserved);
        Assert.Equal(new uint[] { 0, uint.MaxValue }, parsed.Sequences);
        Assert.Equal(bytes, parsed.ToBytes());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void BadMagic_IsRejected(int offset)
    {
        byte[] packet = TestVectors.Hex(Vectors.Nack("nack_music_single").PacketHex);
        packet[offset] ^= 0x01;
        AssertRejected(packet, "magic");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(255)]
    public void BadVersion_IsRejected(int version)
    {
        byte[] packet = BuildNack(version: version, modeId: 2, count: 1, sessionId: 1, requestId: 1, reserved: 0, sequences: new uint[] { 5 });
        AssertRejected(packet, "version");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(255)]
    public void BadMode_IsRejected(int modeId)
    {
        byte[] packet = BuildNack(version: 1, modeId: modeId, count: 1, sessionId: 1, requestId: 1, reserved: 0, sequences: new uint[] { 5 });
        AssertRejected(packet, "mode");
    }

    [Fact]
    public void CountZero_IsRejected()
    {
        byte[] packet = BuildNack(version: 1, modeId: 2, count: 0, sessionId: 1, requestId: 1, reserved: 0, sequences: Array.Empty<uint>());
        Assert.Equal(16, packet.Length);
        AssertRejected(packet, "count");
    }

    [Fact]
    public void CountAbove64_IsRejected()
    {
        uint[] sequences = Enumerable.Range(0, 65).Select(i => (uint)i).ToArray();
        byte[] packet = BuildNack(version: 1, modeId: 2, count: 65, sessionId: 1, requestId: 1, reserved: 0, sequences: sequences);
        Assert.Equal(16 + 4 * 65, packet.Length);
        AssertRejected(packet, "count");
    }

    [Fact]
    public void CountLengthMismatch_IsRejected()
    {
        // Header claims 2 sequences, body carries 1.
        byte[] tooShort = BuildNack(version: 1, modeId: 2, count: 2, sessionId: 1, requestId: 1, reserved: 0, sequences: new uint[] { 5 });
        AssertRejected(tooShort, "length");

        // Header claims 1 sequence, body carries 2.
        byte[] tooLong = BuildNack(version: 1, modeId: 2, count: 1, sessionId: 1, requestId: 1, reserved: 0, sequences: new uint[] { 5, 6 });
        AssertRejected(tooLong, "length");

        // Extra trailing byte.
        byte[] withExtra = TestVectors.Hex(Vectors.Nack("nack_music_single").PacketHex).Concat(new byte[] { 0x00 }).ToArray();
        AssertRejected(withExtra, "length");

        // Truncated sequence list.
        byte[] truncated = TestVectors.Hex(Vectors.Nack("nack_music_multiple").PacketHex)[..^2];
        AssertRejected(truncated, "length");
    }

    [Fact]
    public void ReservedNonZero_IsRejected()
    {
        byte[] packet = BuildNack(version: 1, modeId: 2, count: 1, sessionId: 1, requestId: 1, reserved: 1, sequences: new uint[] { 5 });
        AssertRejected(packet, "reserved");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    public void ShorterThanHeader_IsRejected(int length)
    {
        byte[] packet = TestVectors.Hex(Vectors.Nack("nack_music_multiple").PacketHex)[..length];
        Assert.False(NackPacket.TryParse(packet, out NackPacket? parsed, out string? error));
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Throws<ProtocolFormatException>(() => NackPacket.Parse(packet));
    }

    [Fact]
    public void Create_RejectsInvalidSequenceCounts()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NackPacket.Create(1, 0, Array.Empty<uint>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => NackPacket.Create(1, 0, Enumerable.Range(0, 65).Select(i => (uint)i).ToArray()));
    }

    [Fact]
    public void MaxPacketSize_Is272Bytes()
    {
        NackPacket nack = NackPacket.Create(1, 0, Enumerable.Range(0, 64).Select(i => (uint)i).ToArray());
        Assert.Equal(272, nack.ToBytes().Length);
        Assert.Equal(16 + 4 * 64, NackPacket.Parse(nack.ToBytes()).PacketBytes);
        Assert.Equal(272, ProtocolConstants.NackHeaderBytes + 4 * ProtocolConstants.NackMaxSequences);
    }

    private static byte[] BuildNack(int version, int modeId, int count, uint sessionId, ushort requestId, ushort reserved, uint[] sequences)
    {
        var packet = new byte[16 + 4 * sequences.Length];
        ProtocolConstants.NackMagicBytes.CopyTo(packet);
        packet[4] = (byte)version;
        packet[5] = (byte)modeId;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), (ushort)count);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), sessionId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12, 2), requestId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14, 2), reserved);
        for (int i = 0; i < sequences.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16 + 4 * i, 4), sequences[i]);
        }

        return packet;
    }

    private static void AssertRejected(byte[] datagram, string expectedMessageFragment)
    {
        Assert.False(NackPacket.TryParse(datagram, out NackPacket? packet, out string? error));
        Assert.Null(packet);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains(expectedMessageFragment, error, StringComparison.OrdinalIgnoreCase);

        ProtocolFormatException ex = Assert.Throws<ProtocolFormatException>(() => NackPacket.Parse(datagram));
        Assert.Equal(ProtocolErrorCodes.BadMessage, ex.ErrorCode);
    }
}
