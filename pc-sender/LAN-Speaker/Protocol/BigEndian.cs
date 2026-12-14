using System;
using System.Buffers.Binary;

namespace LanSpeaker.Protocol;

/// <summary>Big-endian (network byte order) primitives used by audio and NACK packets.</summary>
internal static class BigEndian
{
    public static ushort ReadUInt16(ReadOnlySpan<byte> buffer, int offset) =>
        BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(offset, 2));

    public static uint ReadUInt32(ReadOnlySpan<byte> buffer, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(offset, 4));

    public static ulong ReadUInt64(ReadOnlySpan<byte> buffer, int offset) =>
        BinaryPrimitives.ReadUInt64BigEndian(buffer.Slice(offset, 8));

    public static void WriteUInt16(Span<byte> buffer, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16BigEndian(buffer.Slice(offset, 2), value);

    public static void WriteUInt32(Span<byte> buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(offset, 4), value);

    public static void WriteUInt64(Span<byte> buffer, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64BigEndian(buffer.Slice(offset, 8), value);
}
