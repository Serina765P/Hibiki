using System;

namespace LanSpeaker.Protocol;

/// <summary>
/// Immutable LSPK audio packet (§5.1): 28-byte big-endian header followed by an
/// uncompressed PCM16BE or FLOAT32BE stereo payload.
/// </summary>
public sealed class AudioPacket
{
    private readonly byte[] _payload;

    private AudioPacket(
        ModeSpec spec,
        byte version,
        byte flags,
        uint sessionId,
        uint sequence,
        ulong timestampUs,
        byte[] payload)
    {
        Spec = spec;
        Version = version;
        Flags = flags;
        SessionId = sessionId;
        Sequence = sequence;
        TimestampUs = timestampUs;
        _payload = payload;
    }

    public ModeSpec Spec { get; }
    public byte Version { get; }
    public AudioMode Mode => Spec.Mode;
    public AudioFormat Format => Spec.Format;
    public byte ModeId => Spec.ModeId;
    public byte FormatId => Spec.FormatId;
    public byte Flags { get; }
    public uint SessionId { get; }
    public uint Sequence { get; }
    public ulong TimestampUs { get; }
    public int FrameCount => Spec.FrameCount;
    public int PayloadLength => _payload.Length;
    public int PacketBytes => ProtocolConstants.AudioHeaderBytes + _payload.Length;
    public ReadOnlyMemory<byte> Payload => _payload;
    public bool IsSilence => (Flags & ProtocolConstants.FlagSilence) != 0;
    public bool IsRetransmit => (Flags & ProtocolConstants.FlagRetransmit) != 0;

    /// <summary>
    /// Builds a main (non-retransmit) audio packet. The payload length and flags
    /// are validated so the sender can never emit malformed or reserved flag bits.
    /// </summary>
    public static AudioPacket Create(
        ModeSpec spec,
        uint sessionId,
        uint sequence,
        ulong timestampUs,
        byte flags,
        ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if ((flags & ~ProtocolConstants.KnownFlagsMask) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(flags), flags, "Only the SILENCE and RETRANSMIT flag bits are defined for audio packets.");
        }

        if (payload.Length != spec.PayloadBytes)
        {
            throw new ArgumentException(
                $"Payload must be {spec.PayloadBytes} bytes for mode {spec.Name}, got {payload.Length}.",
                nameof(payload));
        }

        return new AudioPacket(spec, (byte)ProtocolConstants.ProtocolVersion, flags, sessionId, sequence, timestampUs, payload.ToArray());
    }

    /// <summary>Parses and validates a complete LSPK datagram.</summary>
    public static AudioPacket Parse(ReadOnlySpan<byte> datagram)
    {
        if (!TryParse(datagram, out AudioPacket? packet, out string? error))
        {
            throw ProtocolFormatException.BadMessage(error ?? "Invalid audio packet.");
        }

        return packet!;
    }

    /// <summary>
    /// Tries to parse a complete LSPK datagram. Unknown flag bits (2..7) are
    /// ignored and preserved, as required by §5.1.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> datagram, out AudioPacket? packet, out string? error)
    {
        packet = null;

        if (datagram.Length < ProtocolConstants.AudioHeaderBytes)
        {
            error = $"Audio packet is shorter than the {ProtocolConstants.AudioHeaderBytes}-byte header ({datagram.Length} bytes).";
            return false;
        }

        if (!datagram.Slice(0, 4).SequenceEqual(ProtocolConstants.AudioMagicBytes))
        {
            error = "Bad audio magic (expected LSPK).";
            return false;
        }

        byte version = datagram[4];
        if (version != ProtocolConstants.ProtocolVersion)
        {
            error = $"Unsupported audio version {version} (expected {ProtocolConstants.ProtocolVersion}).";
            return false;
        }

        byte modeId = datagram[5];
        if (!ModeSpecs.TryFromModeId(modeId, out ModeSpec? spec) || spec is null)
        {
            error = $"Unknown audio mode id {modeId}.";
            return false;
        }

        byte formatId = datagram[6];
        if (formatId != spec.FormatId)
        {
            error = $"Audio format id {formatId} does not match mode {spec.Name} (expected {spec.FormatId}).";
            return false;
        }

        byte flags = datagram[7];
        uint sessionId = BigEndian.ReadUInt32(datagram, 8);
        uint sequence = BigEndian.ReadUInt32(datagram, 12);
        ulong timestampUs = BigEndian.ReadUInt64(datagram, 16);
        ushort frameCount = BigEndian.ReadUInt16(datagram, 24);
        ushort payloadLength = BigEndian.ReadUInt16(datagram, 26);

        if (frameCount != spec.FrameCount)
        {
            error = $"Audio frameCount {frameCount} does not match mode {spec.Name} (expected {spec.FrameCount}).";
            return false;
        }

        if (payloadLength != spec.PayloadBytes)
        {
            error = $"Audio payloadLength {payloadLength} does not match mode {spec.Name} (expected {spec.PayloadBytes}).";
            return false;
        }

        int expectedLength = ProtocolConstants.AudioHeaderBytes + payloadLength;
        if (datagram.Length != expectedLength)
        {
            error = $"Audio packet length {datagram.Length} does not match 28 + payloadLength ({expectedLength}).";
            return false;
        }

        byte[] payload = datagram.Slice(ProtocolConstants.AudioHeaderBytes, payloadLength).ToArray();
        packet = new AudioPacket(spec, version, flags, sessionId, sequence, timestampUs, payload);
        error = null;
        return true;
    }

    /// <summary>Serializes the complete packet (header + payload).</summary>
    public byte[] ToBytes()
    {
        var result = new byte[PacketBytes];
        WriteTo(result);
        return result;
    }

    /// <summary>Writes the complete packet into <paramref name="destination"/>.</summary>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < PacketBytes)
        {
            throw new ArgumentException($"Destination must be at least {PacketBytes} bytes.", nameof(destination));
        }

        WriteHeader(destination, Flags);
        _payload.CopyTo(destination.Slice(ProtocolConstants.AudioHeaderBytes));
    }

    /// <summary>Writes the 28-byte header with the given flags byte.</summary>
    public void WriteHeader(Span<byte> destination, byte flags = byte.MaxValue)
    {
        if (destination.Length < ProtocolConstants.AudioHeaderBytes)
        {
            throw new ArgumentException($"Destination must be at least {ProtocolConstants.AudioHeaderBytes} bytes.", nameof(destination));
        }

        byte effectiveFlags = flags == byte.MaxValue ? Flags : flags;
        ProtocolConstants.AudioMagicBytes.CopyTo(destination);
        destination[4] = Version;
        destination[5] = ModeId;
        destination[6] = FormatId;
        destination[7] = effectiveFlags;
        BigEndian.WriteUInt32(destination, 8, SessionId);
        BigEndian.WriteUInt32(destination, 12, Sequence);
        BigEndian.WriteUInt64(destination, 16, TimestampUs);
        BigEndian.WriteUInt16(destination, 24, (ushort)FrameCount);
        BigEndian.WriteUInt16(destination, 26, (ushort)PayloadLength);
    }

    /// <summary>Returns a copy of this packet with <paramref name="flags"/> applied.</summary>
    public AudioPacket WithFlags(byte flags) =>
        new(Spec, Version, flags, SessionId, Sequence, TimestampUs, _payload);

    /// <summary>
    /// Returns a copy with the RETRANSMIT bit OR-ed into the original flags; every
    /// other header field and the payload are preserved exactly (§6.3).
    /// </summary>
    public AudioPacket AsRetransmit() => WithFlags((byte)(Flags | ProtocolConstants.FlagRetransmit));
}
