using System;
using System.Collections.Generic;
using LanSpeaker.Protocol;

namespace LanSpeaker.Net;

/// <summary>
/// 600 ms ring buffer of recently sent main music-mode packets (§6.3). Only
/// music-mode main packets are stored; retransmissions never enter the ring and
/// never disturb the original entries.
/// </summary>
public sealed class RetransmitRing
{
    private sealed class Entry
    {
        public Entry(AudioPacket packet, byte[] datagram, long sentAtUs)
        {
            Packet = packet;
            Datagram = datagram;
            SentAtUs = sentAtUs;
        }

        public AudioPacket Packet { get; }
        public byte[] Datagram { get; }
        public long SentAtUs { get; }
    }

    private readonly object _gate = new();
    private readonly List<Entry> _entries = new(); // oldest -> newest
    private readonly int _capacity;
    private readonly long _windowUs;

    public RetransmitRing()
        : this(ProtocolConstants.RetransmitWindowPacketsMusic, ProtocolConstants.RetransmitWindowMs * 1000L)
    {
    }

    public RetransmitRing(int capacity, long windowUs)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be at least 1.");
        }

        if (windowUs < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(windowUs), windowUs, "Window must be positive.");
        }

        _capacity = capacity;
        _windowUs = windowUs;
    }

    /// <summary>Protocol window capacity (30 packets in v1).</summary>
    public int Capacity => _capacity;

    /// <summary>Protocol window duration in microseconds (600,000 us in v1).</summary>
    public long WindowUs => _windowUs;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Records a main music packet. Non-music packets and packets already carrying
    /// the RETRANSMIT flag are ignored (returns false), so retransmits can never
    /// evict original packets.
    /// </summary>
    public bool Add(AudioPacket packet, byte[] datagram, long sentAtUs)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ArgumentNullException.ThrowIfNull(datagram);

        if (packet.Mode != AudioMode.Music || packet.IsRetransmit)
        {
            return false;
        }

        ValidateDatagram(packet, datagram);

        lock (_gate)
        {
            EvictExpiredLocked(sentAtUs);
            while (_entries.Count >= _capacity)
            {
                _entries.RemoveAt(0);
            }

            _entries.Add(new Entry(packet, datagram, sentAtUs));
            return true;
        }
    }

    public bool Add(AudioPacket packet, long sentAtUs) => Add(packet, packet.ToBytes(), sentAtUs);

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    /// <summary>True when <paramref name="sequence"/> is currently retransmittable at <paramref name="nowUs"/>.</summary>
    public bool Contains(uint sequence, long nowUs)
    {
        lock (_gate)
        {
            Entry? entry = FindLocked(sequence);
            return entry is not null && IsWithinWindow(entry, nowUs);
        }
    }

    /// <summary>
    /// Builds retransmission datagrams for a validated music-mode NACK. Every
    /// eligible sequence gets a copy of the original packet with only the
    /// RETRANSMIT flag added; ineligible sequences (wrong session, wrong mode,
    /// evicted, never sent, or no longer music) are silently skipped.
    /// </summary>
    public IReadOnlyList<byte[]> BuildRetransmissions(NackPacket nack, AudioMode currentMode, uint sessionId, long nowUs)
    {
        ArgumentNullException.ThrowIfNull(nack);

        if (currentMode != AudioMode.Music || nack.SessionId != sessionId || nack.Count == 0)
        {
            return Array.Empty<byte[]>();
        }

        lock (_gate)
        {
            var result = new List<byte[]>(nack.Count);
            var seen = new HashSet<uint>();
            foreach (uint sequence in nack.Sequences)
            {
                if (!seen.Add(sequence))
                {
                    continue;
                }

                Entry? entry = FindLocked(sequence);
                if (entry is null || !IsWithinWindow(entry, nowUs))
                {
                    continue;
                }

                result.Add(CreateRetransmitDatagram(entry.Datagram));
            }

            return result;
        }
    }

    /// <summary>Clones a main datagram and ORs the RETRANSMIT bit into its flags byte.</summary>
    public static byte[] CreateRetransmitDatagram(byte[] mainDatagram)
    {
        ArgumentNullException.ThrowIfNull(mainDatagram);
        if (mainDatagram.Length < ProtocolConstants.AudioHeaderBytes)
        {
            throw new ArgumentException("Main audio datagram is shorter than the 28-byte header.", nameof(mainDatagram));
        }

        var copy = (byte[])mainDatagram.Clone();
        copy[7] = (byte)(copy[7] | ProtocolConstants.FlagRetransmit);
        return copy;
    }

    private static void ValidateDatagram(AudioPacket packet, byte[] datagram)
    {
        if (datagram.Length != packet.PacketBytes)
        {
            throw new ArgumentException(
                $"Datagram length {datagram.Length} does not match packet length {packet.PacketBytes}.",
                nameof(datagram));
        }

        if (!datagram.AsSpan(0, 4).SequenceEqual(ProtocolConstants.AudioMagicBytes))
        {
            throw new ArgumentException("Datagram does not start with the LSPK magic.", nameof(datagram));
        }

        if (datagram[7] != packet.Flags)
        {
            throw new ArgumentException("Datagram flags byte does not match the packet flags.", nameof(datagram));
        }
    }

    private Entry? FindLocked(uint sequence)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Packet.Sequence == sequence)
            {
                return _entries[i];
            }
        }

        return null;
    }

    private void EvictExpiredLocked(long nowUs)
    {
        int removeCount = 0;
        while (removeCount < _entries.Count && nowUs - _entries[removeCount].SentAtUs > _windowUs)
        {
            removeCount++;
        }

        if (removeCount > 0)
        {
            _entries.RemoveRange(0, removeCount);
        }
    }

    private bool IsWithinWindow(Entry entry, long nowUs)
    {
        long ageUs = nowUs - entry.SentAtUs;
        // A negative age would mean the caller's clock moved backwards; the entry is
        // still recent, so treat it as within the window rather than dropping it.
        return ageUs <= _windowUs;
    }
}
