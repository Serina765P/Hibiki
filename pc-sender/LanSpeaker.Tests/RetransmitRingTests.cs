using System;
using System.Collections.Generic;
using System.Linq;
using LanSpeaker.Net;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class RetransmitRingTests
{
    private const uint Session = 0x0000002A;
    private const long WindowUs = 600_000;

    private static readonly TestVectors Vectors = TestVectors.Load();

    [Fact]
    public void DefaultRing_UsesProtocolWindow()
    {
        var ring = new RetransmitRing();
        Assert.Equal(ProtocolConstants.RetransmitWindowPacketsMusic, ring.Capacity);
        Assert.Equal(30, ring.Capacity);
        Assert.Equal(ProtocolConstants.RetransmitWindowMs * 1000L, ring.WindowUs);
        Assert.Equal(600_000, ring.WindowUs);
        Assert.Equal(0, ring.Count);
    }

    [Fact]
    public void BuildRetransmissions_PreservesEveryFieldAndPayload_AndOrsRetransmitFlag()
    {
        var ring = new RetransmitRing();
        var originals = new Dictionary<uint, (AudioPacket Packet, byte[] Datagram, long SentAtUs)>();
        for (uint i = 0; i < 5; i++)
        {
            long sentAt = 1_000_000 + i * 20_000;
            AudioPacket packet = Music(100 + i, sentAt);
            byte[] datagram = packet.ToBytes();
            Assert.True(ring.Add(packet, datagram, sentAt));
            originals[packet.Sequence] = (packet, datagram, sentAt);
        }

        Assert.Equal(5, ring.Count);

        NackPacket nack = NackPacket.Create(Session, 1, new uint[] { 101, 103 });
        IReadOnlyList<byte[]> retransmits = ring.BuildRetransmissions(nack, AudioMode.Music, Session, 1_500_000);

        Assert.Equal(2, retransmits.Count);
        var expectedSequences = new[] { 101u, 103u };
        for (int i = 0; i < retransmits.Count; i++)
        {
            byte[] datagram = retransmits[i];
            AudioPacket original = originals[expectedSequences[i]].Packet;
            byte[] originalBytes = originals[expectedSequences[i]].Datagram;

            Assert.Equal(original.PacketBytes, datagram.Length);
            for (int b = 0; b < datagram.Length; b++)
            {
                if (b == 7)
                {
                    Assert.Equal((byte)(original.Flags | ProtocolConstants.FlagRetransmit), datagram[b]);
                }
                else
                {
                    Assert.Equal(originalBytes[b], datagram[b]);
                }
            }

            AudioPacket parsed = AudioPacket.Parse(datagram);
            Assert.Equal(AudioMode.Music, parsed.Mode);
            Assert.Equal(AudioFormat.Float32, parsed.Format);
            Assert.Equal(ProtocolConstants.FlagRetransmit, parsed.Flags);
            Assert.True(parsed.IsRetransmit);
            Assert.False(parsed.IsSilence);
            Assert.Equal(Session, parsed.SessionId);
            Assert.Equal(original.Sequence, parsed.Sequence);
            Assert.Equal(original.TimestampUs, parsed.TimestampUs);
            Assert.Equal(960, parsed.FrameCount);
            Assert.Equal(7680, parsed.PayloadLength);
            Assert.Equal(7708, parsed.PacketBytes);
            Assert.Equal(original.Payload.ToArray(), parsed.Payload.ToArray());
        }

        // The ring and its stored packets are untouched.
        Assert.Equal(5, ring.Count);
        foreach (uint seq in originals.Keys)
        {
            Assert.True(ring.Contains(seq, 1_500_000));
        }
    }

    [Fact]
    public void RetransmittedPackets_AreNeverStoredInTheRing()
    {
        var ring = new RetransmitRing();
        AudioPacket original = Music(7, 100_000);
        byte[] originalBytes = original.ToBytes();
        Assert.True(ring.Add(original, originalBytes, 100_000));

        NackPacket nack = NackPacket.Create(Session, 1, new uint[] { 7 });
        byte[] retransmitBytes = ring.BuildRetransmissions(nack, AudioMode.Music, Session, 200_000).Single();
        AudioPacket retransmitPacket = AudioPacket.Parse(retransmitBytes);

        // Feeding a retransmission back must be ignored and must not evict anything.
        Assert.False(ring.Add(retransmitPacket, retransmitBytes, 200_000));
        Assert.False(ring.Add(retransmitPacket, 200_000));
        Assert.Equal(1, ring.Count);

        // The original entry is still present and unchanged: a later NACK again gets
        // the same payload and timestamp from the ring.
        byte[] laterBytes = ring.BuildRetransmissions(nack, AudioMode.Music, Session, 250_000).Single();
        AudioPacket later = AudioPacket.Parse(laterBytes);
        Assert.Equal(7u, later.Sequence);
        Assert.Equal(ProtocolConstants.FlagRetransmit, later.Flags);
        Assert.Equal(original.TimestampUs, later.TimestampUs);
        Assert.Equal(original.Payload.ToArray(), later.Payload.ToArray());
        Assert.Equal(originalBytes[..7], laterBytes[..7]);
        Assert.Equal(originalBytes[8..], laterBytes[8..]);
        Assert.True(ring.Contains(7, 250_000));
    }

    [Fact]
    public void NonMusicPackets_AreNotStored()
    {
        var ring = new RetransmitRing();
        ModeSpec low = ModeSpecs.Low;
        AudioPacket lowPacket = Packetizer.BuildPacket(low, Session, 0, 0, new float[low.SamplesPerPacket]);
        Assert.False(ring.Add(lowPacket, 100_000));
        MessagePacketsAreNotMusic(ring, lowPacket);
        Assert.Equal(0, ring.Count);
        Assert.Equal(0, ring.BuildRetransmissions(NackPacket.Create(Session, 1, new uint[] { 0 }), AudioMode.Music, Session, 100_000).Count);

        ModeSpec balanced = ModeSpecs.Balanced;
        AudioPacket balancedPacket = Packetizer.BuildPacket(balanced, Session, 0, 0, new float[balanced.SamplesPerPacket]);
        Assert.False(ring.Add(balancedPacket, balancedPacket.ToBytes(), 100_000));
        Assert.Equal(0, ring.Count);
    }

    private static void MessagePacketsAreNotMusic(RetransmitRing ring, AudioPacket packet)
    {
        // Sanity: the packet we passed really is a non-music packet with a valid LSPK datagram.
        Assert.NotEqual(AudioMode.Music, packet.Mode);
        Assert.True(AudioPacket.TryParse(packet.ToBytes(), out AudioPacket? parsed, out _));
        Assert.Equal(packet.Mode, parsed!.Mode);
    }

    [Fact]
    public void Capacity_KeepsTheNewestThirtyPackets()
    {
        var ring = new RetransmitRing();
        for (uint i = 0; i <= 30; i++)
        {
            AudioPacket packet = Music(i, i * 20_000);
            Assert.True(ring.Add(packet, packet.ToBytes(), i * 20_000));
        }

        Assert.Equal(30, ring.Count);
        Assert.False(ring.Contains(0, 30 * 20_000));
        Assert.True(ring.Contains(1, 30 * 20_000));
        Assert.True(ring.Contains(30, 30 * 20_000));

        IReadOnlyList<byte[]> retransmits = ring.BuildRetransmissions(
            NackPacket.Create(Session, 1, new uint[] { 0, 1, 2, 30 }),
            AudioMode.Music,
            Session,
            30 * 20_000);

        Assert.Equal(3, retransmits.Count);
        Assert.Equal(new uint[] { 1, 2, 30 }, retransmits.Select(d => AudioPacket.Parse(d).Sequence).ToArray());
    }

    [Fact]
    public void Window_IsInclusiveAtSixHundredMilliseconds()
    {
        var ring = new RetransmitRing();
        AudioPacket packet = Music(7, 1_000_000);
        Assert.True(ring.Add(packet, packet.ToBytes(), 1_000_000));

        Assert.True(ring.Contains(7, 1_000_000));
        Assert.True(ring.Contains(7, 1_599_999));
        Assert.True(ring.Contains(7, 1_600_000)); // exactly 600 ms: still retransmittable
        Assert.False(ring.Contains(7, 1_600_001)); // 600 ms + 1 us: evicted

        NackPacket nack = NackPacket.Create(Session, 1, new uint[] { 7 });
        Assert.Single(ring.BuildRetransmissions(nack, AudioMode.Music, Session, 1_600_000));
        Assert.Empty(ring.BuildRetransmissions(nack, AudioMode.Music, Session, 1_600_001));
    }

    [Fact]
    public void Add_EvictsEntriesOlderThanTheWindow()
    {
        // Large capacity so eviction here is purely time based, not capacity based.
        var ring = new RetransmitRing(capacity: 100, windowUs: WindowUs);
        AudioPacket old = Music(1, 0);
        Assert.True(ring.Add(old, old.ToBytes(), 0));
        Assert.Equal(1, ring.Count);

        AudioPacket fresh = Music(2, 700_000);
        Assert.True(ring.Add(fresh, fresh.ToBytes(), 700_000));

        Assert.Equal(1, ring.Count);
        Assert.False(ring.Contains(1, 700_000));
        Assert.True(ring.Contains(2, 700_000));
        Assert.Empty(ring.BuildRetransmissions(NackPacket.Create(Session, 1, new uint[] { 1 }), AudioMode.Music, Session, 700_000));
        Assert.Single(ring.BuildRetransmissions(NackPacket.Create(Session, 1, new uint[] { 2 }), AudioMode.Music, Session, 700_000));
    }

    [Fact]
    public void DuplicateNacks_RetransmitAgainAndNeverMutateOriginalEntries()
    {
        var ring = new RetransmitRing();
        AudioPacket packet = Music(50, 200_000);
        byte[] originalBytes = packet.ToBytes();
        byte[] originalCopy = (byte[])originalBytes.Clone();
        Assert.True(ring.Add(packet, originalBytes, 200_000));

        NackPacket nack = NackPacket.Create(Session, 5, new uint[] { 50 });
        IReadOnlyList<byte[]> first = ring.BuildRetransmissions(nack, AudioMode.Music, Session, 300_000);
        IReadOnlyList<byte[]> second = ring.BuildRetransmissions(nack, AudioMode.Music, Session, 320_000);
        IReadOnlyList<byte[]> third = ring.BuildRetransmissions(nack, AudioMode.Music, Session, 340_000);

        Assert.Single(first);
        Assert.Single(second);
        Assert.Single(third);
        Assert.Equal(first[0], second[0]);
        Assert.Equal(first[0], third[0]);
        Assert.Equal(originalCopy, originalBytes); // main datagram never modified
        Assert.Equal(originalCopy[7], first[0][7] & ~ProtocolConstants.FlagRetransmit);
        Assert.Equal(1, ring.Count);
        Assert.Equal(1, ring.BuildRetransmissions(nack, AudioMode.Music, Session, 800_000).Count); // still inside 600 ms at t=800000 (age 600000)
        Assert.Empty(ring.BuildRetransmissions(nack, AudioMode.Music, Session, 800_001));
    }

    [Fact]
    public void NackWithMaximumSequences_OnlyRetransmitsBufferedOnes()
    {
        var ring = new RetransmitRing();
        for (uint i = 0; i < 30; i++)
        {
            long sentAt = i * 20_000;
            AudioPacket packet = Music(i, sentAt);
            Assert.True(ring.Add(packet, packet.ToBytes(), sentAt));
        }

        uint[] requested = Enumerable.Range(0, 64).Select(i => (uint)i).ToArray();
        NackPacket nack = NackPacket.Create(Session, 1, requested);
        Assert.Equal(64, nack.Count);

        IReadOnlyList<byte[]> retransmits = ring.BuildRetransmissions(nack, AudioMode.Music, Session, 29 * 20_000);
        Assert.Equal(30, retransmits.Count);
        Assert.Equal(Enumerable.Range(0, 30).Select(i => (uint)i).ToArray(), retransmits.Select(d => AudioPacket.Parse(d).Sequence).ToArray());
    }

    [Fact]
    public void WrongSessionOrWrongMode_IsIgnored()
    {
        var ring = new RetransmitRing();
        AudioPacket packet = Music(3, 100_000);
        Assert.True(ring.Add(packet, packet.ToBytes(), 100_000));

        NackPacket sameSession = NackPacket.Create(Session, 1, new uint[] { 3 });
        NackPacket otherSession = NackPacket.Create(Session + 1, 1, new uint[] { 3 });
        NackPacket zeroSession = NackPacket.Create(0, 1, new uint[] { 3 });

        Assert.Single(ring.BuildRetransmissions(sameSession, AudioMode.Music, Session, 150_000));
        Assert.Empty(ring.BuildRetransmissions(otherSession, AudioMode.Music, Session, 150_000));
        Assert.Empty(ring.BuildRetransmissions(zeroSession, AudioMode.Music, Session, 150_000));

        // Non-music modes never retransmit (and must not send NACKs either).
        Assert.Empty(ring.BuildRetransmissions(sameSession, AudioMode.Low, Session, 150_000));
        Assert.Empty(ring.BuildRetransmissions(sameSession, AudioMode.Balanced, Session, 150_000));
    }

    [Fact]
    public void MixedUnsortedAndDuplicateSequences_ReturnValidUniqueInNackOrder()
    {
        var ring = new RetransmitRing();
        foreach (uint seq in new uint[] { 10, 11, 12, 13 })
        {
            AudioPacket packet = Music(seq, 100_000);
            Assert.True(ring.Add(packet, packet.ToBytes(), 100_000));
        }

        NackPacket nack = NackPacket.Create(Session, 1, new uint[] { 12, 999, 10, 12, 11, 5000 });
        IReadOnlyList<byte[]> retransmits = ring.BuildRetransmissions(nack, AudioMode.Music, Session, 200_000);

        // 12 appears twice in the NACK but is retransmitted once; unknown sequences are ignored.
        Assert.Equal(new uint[] { 12, 10, 11 }, retransmits.Select(d => AudioPacket.Parse(d).Sequence).ToArray());
        Assert.All(retransmits, d => Assert.Equal(ProtocolConstants.FlagRetransmit, AudioPacket.Parse(d).Flags));
    }

    [Fact]
    public void SilenceKeepalivePackets_AreRetransmittableWithBothFlags()
    {
        var ring = new RetransmitRing();
        AudioPacket silent = Music(5, 50_000, silent: true);
        Assert.True(silent.IsSilence);
        Assert.Equal(ProtocolConstants.FlagSilence, silent.Flags);
        Assert.True(ring.Add(silent, silent.ToBytes(), 50_000));

        byte[] retransmit = ring.BuildRetransmissions(NackPacket.Create(Session, 1, new uint[] { 5 }), AudioMode.Music, Session, 60_000).Single();
        AudioPacket parsed = AudioPacket.Parse(retransmit);

        Assert.True(parsed.IsSilence);
        Assert.True(parsed.IsRetransmit);
        Assert.Equal(ProtocolConstants.FlagSilence | ProtocolConstants.FlagRetransmit, parsed.Flags);
        Assert.Equal(0x03, parsed.Flags);
        Assert.All(parsed.Payload.ToArray(), b => Assert.Equal(0, b));
        Assert.Equal(5u, parsed.Sequence);
        Assert.Equal(50_000ul, parsed.TimestampUs);
    }

    [Fact]
    public void Clear_RemovesEverything()
    {
        var ring = new RetransmitRing();
        for (uint i = 0; i < 5; i++)
        {
            AudioPacket packet = Music(i, i * 20_000);
            ring.Add(packet, packet.ToBytes(), i * 20_000);
        }

        Assert.Equal(5, ring.Count);
        ring.Clear();
        Assert.Equal(0, ring.Count);
        Assert.False(ring.Contains(4, 100_000));
        Assert.Empty(ring.BuildRetransmissions(NackPacket.Create(Session, 1, new uint[] { 4 }), AudioMode.Music, Session, 100_000));
    }

    [Fact]
    public void Add_ValidatesDatagramConsistency()
    {
        var ring = new RetransmitRing();
        AudioPacket music = Music(1, 100_000);
        byte[] valid = music.ToBytes();

        Assert.Throws<ArgumentNullException>(() => ring.Add(null!, valid, 100_000));
        Assert.Throws<ArgumentNullException>(() => ring.Add(music, null!, 100_000));
        Assert.Throws<ArgumentException>(() => ring.Add(music, valid[..^1], 100_000));

        byte[] badFlags = (byte[])valid.Clone();
        badFlags[7] = 0x02;
        Assert.Throws<ArgumentException>(() => ring.Add(music, badFlags, 100_000));

        byte[] badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        Assert.Throws<ArgumentException>(() => ring.Add(music, badMagic, 100_000));

        Assert.Equal(0, ring.Count);
    }

    [Fact]
    public void CreateRetransmitDatagram_ClonesInputAndIsIdempotent()
    {
        byte[] main = TestVectors.Hex(Vectors.Audio("music_float32_stereo").PacketHex);
        byte[] mainCopy = (byte[])main.Clone();

        byte[] retransmit = RetransmitRing.CreateRetransmitDatagram(main);
        Assert.Equal(mainCopy, main); // input not mutated
        Assert.NotSame(main, retransmit);
        Assert.Equal(0x02, retransmit[7]);
        Assert.Equal(mainCopy[..7], retransmit[..7]);
        Assert.Equal(mainCopy[8..], retransmit[8..]);

        byte[] again = RetransmitRing.CreateRetransmitDatagram(retransmit);
        Assert.Equal(retransmit, again);
        Assert.Equal(0x02, again[7]);

        byte[] flaggedSilence = TestVectors.Hex(Vectors.Audio("low_silence_heartbeat").PacketHex);
        Assert.Equal(0x03, RetransmitRing.CreateRetransmitDatagram(flaggedSilence)[7]);
        Assert.Equal(0x01, flaggedSilence[7]);

        Assert.Throws<ArgumentException>(() => RetransmitRing.CreateRetransmitDatagram(new byte[27]));
        Assert.Throws<ArgumentNullException>(() => RetransmitRing.CreateRetransmitDatagram(null!));
    }

    [Fact]
    public void Constructor_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetransmitRing(0, 600_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetransmitRing(-1, 600_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetransmitRing(30, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetransmitRing(30, -5));
    }

    [Fact]
    public void RetransmittedDatagrams_PreserveTimestampUsAndDoNotRefreshTheWindow()
    {
        var ring = new RetransmitRing();
        AudioPacket packet = Music(9, 300_000);
        ring.Add(packet, packet.ToBytes(), 300_000);

        byte[] retransmit = ring.BuildRetransmissions(NackPacket.Create(Session, 1, new uint[] { 9 }), AudioMode.Music, Session, 850_000).Single();
        Assert.Equal(300_000ul, AudioPacket.Parse(retransmit).TimestampUs);

        // Answering a NACK does not extend the original packet's 600 ms lifetime.
        Assert.True(ring.Contains(9, 900_000));
        Assert.False(ring.Contains(9, 900_001));
    }

    private static AudioPacket Music(uint sequence, long timestampUs, uint sessionId = Session, bool silent = false)
    {
        ModeSpec music = ModeSpecs.Music;
        var samples = new float[music.SamplesPerPacket];
        if (!silent)
        {
            samples[0] = 0.25f;
            samples[1] = -0.25f;
            samples[2] = (sequence % 16) * 0.05f;
            samples[3] = -(sequence % 8) * 0.05f;
        }

        return Packetizer.BuildPacket(music, sessionId, sequence, (ulong)timestampUs, samples);
    }
}
