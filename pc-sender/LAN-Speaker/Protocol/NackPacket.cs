using System;
using System.Collections.Generic;

namespace LanSpeaker.Protocol;

/// <summary>
/// Immutable LSNK NACK datagram (§6.1): 16-byte header plus 1..64 big-endian
/// audio sequence numbers. NACKs are only meaningful in music mode.
/// </summary>
public sealed class NackPacket
{
    private readonly uint[] _sequences;

    private NackPacket(byte version, byte modeId, uint sessionId, ushort requestId, ushort reserved, uint[] sequences)
    {
        Version = version;
        ModeId = modeId;
        SessionId = sessionId;
        RequestId = requestId;
        Reserved = reserved;
        _sequences = sequences;
    }

    public byte Version { get; }
    public byte ModeId { get; }
    public uint SessionId { get; }
    public ushort RequestId { get; }
    public ushort Reserved { get; }
    public IReadOnlyList<uint> Sequences => _sequences;
    public int Count => _sequences.Length;
    public int PacketBytes => ProtocolConstants.NackHeaderBytes + 4 * _sequences.Length;

    /// <summary>Builds a music-mode NACK datagram for the given sequences.</summary>
    public static NackPacket Create(uint sessionId, ushort requestId, ReadOnlySpan<uint> sequences)
    {
        if (sequences.Length < 1 || sequences.Length > ProtocolConstants.NackMaxSequences)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sequences),
                sequences.Length,
                $"A NACK must carry 1..{ProtocolConstants.NackMaxSequences} sequence numbers.");
        }

        return new NackPacket(
            (byte)ProtocolConstants.ProtocolVersion,
            ModeSpecs.Music.ModeId,
            sessionId,
            requestId,
            0,
            sequences.ToArray());
    }

    /// <summary>Parses and validates a complete LSNK datagram.</summary>
    public static NackPacket Parse(ReadOnlySpan<byte> datagram)
    {
        if (!TryParse(datagram, out NackPacket? packet, out string? error))
        {
            throw ProtocolFormatException.BadMessage(error ?? "Invalid NACK packet.");
        }

        return packet!;
    }

    public static bool TryParse(ReadOnlySpan<byte> datagram, out NackPacket? packet, out string? error)
    {
        packet = null;

        if (datagram.Length < ProtocolConstants.NackHeaderBytes)
        {
            error = $"NACK packet is shorter than the {ProtocolConstants.NackHeaderBytes}-byte header ({datagram.Length} bytes).";
            return false;
        }

        if (!datagram.Slice(0, 4).SequenceEqual(ProtocolConstants.NackMagicBytes))
        {
            error = "Bad NACK magic (expected LSNK).";
            return false;
        }

        byte version = datagram[4];
        if (version != ProtocolConstants.ProtocolVersion)
        {
            error = $"Unsupported NACK version {version} (expected {ProtocolConstants.ProtocolVersion}).";
            return false;
        }

        byte modeId = datagram[5];
        if (modeId != ModeSpecs.Music.ModeId)
        {
            error = $"NACK mode id {modeId} is invalid (only music mode 2 supports NACK).";
            return false;
        }

        ushort count = BigEndian.ReadUInt16(datagram, 6);
        if (count < 1 || count > ProtocolConstants.NackMaxSequences)
        {
            error = $"NACK count {count} is outside 1..{ProtocolConstants.NackMaxSequences}.";
            return false;
        }

        uint sessionId = BigEndian.ReadUInt32(datagram, 8);
        ushort requestId = BigEndian.ReadUInt16(datagram, 12);
        ushort reserved = BigEndian.ReadUInt16(datagram, 14);
        if (reserved != 0)
        {
            error = $"NACK reserved field must be 0, got {reserved}.";
            return false;
        }

        int expectedLength = ProtocolConstants.NackHeaderBytes + 4 * count;
        if (datagram.Length != expectedLength)
        {
            error = $"NACK packet length {datagram.Length} does not match 16 + 4 * count ({expectedLength}).";
            return false;
        }

        // Sequence order is not significant for the receiver (§6.1); preserve the
        // order as received so that rebuilding is byte-exact.
        var sequences = new uint[count];
        for (int i = 0; i < count; i++)
        {
            sequences[i] = BigEndian.ReadUInt32(datagram, ProtocolConstants.NackHeaderBytes + 4 * i);
        }

        packet = new NackPacket(version, modeId, sessionId, requestId, reserved, sequences);
        error = null;
        return true;
    }

    public byte[] ToBytes()
    {
        var result = new byte[PacketBytes];
        WriteTo(result);
        return result;
    }

    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < PacketBytes)
        {
            throw new ArgumentException($"Destination must be at least {PacketBytes} bytes.", nameof(destination));
        }

        ProtocolConstants.NackMagicBytes.CopyTo(destination);
        destination[4] = Version;
        destination[5] = ModeId;
        BigEndian.WriteUInt16(destination, 6, (ushort)Count);
        BigEndian.WriteUInt32(destination, 8, SessionId);
        BigEndian.WriteUInt16(destination, 12, RequestId);
        BigEndian.WriteUInt16(destination, 14, Reserved);
        for (int i = 0; i < _sequences.Length; i++)
        {
            BigEndian.WriteUInt32(destination, ProtocolConstants.NackHeaderBytes + 4 * i, _sequences[i]);
        }
    }
}
