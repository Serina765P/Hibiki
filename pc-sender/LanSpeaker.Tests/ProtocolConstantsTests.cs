using System;
using System.Linq;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class ProtocolConstantsTests
{
    private static readonly TestVectors Vectors = TestVectors.Load();

    [Fact]
    public void VectorFile_IsLoadedAndHasAllSections()
    {
        Assert.Equal(1, Vectors.ProtocolVersion);
        Assert.Equal(5, Vectors.AudioPackets.Count);
        Assert.Equal(2, Vectors.NackPackets.Count);
        Assert.Equal(3, Vectors.DiscoveryMessages.Count);
        Assert.Equal(9, Vectors.ControlMessages.Count);
        Assert.Equal(3, Vectors.Constants.Modes.Count);
    }

    [Fact]
    public void Constants_MatchVectorConstantsFieldByField()
    {
        VectorConstants expected = Vectors.Constants;

        Assert.Equal(expected.Ports.DiscoveryUdp, ProtocolConstants.DiscoveryUdpPort);
        Assert.Equal(expected.Ports.ControlTcp, ProtocolConstants.ControlTcpPort);
        Assert.Equal(expected.Ports.AudioUdp, ProtocolConstants.AudioUdpPort);
        Assert.Equal(expected.SampleRate, ProtocolConstants.SampleRate);
        Assert.Equal(expected.Channels, ProtocolConstants.Channels);
        Assert.Equal(expected.AudioMagic, ProtocolConstants.AudioMagic);
        Assert.Equal(expected.NackMagic, ProtocolConstants.NackMagic);
        Assert.Equal(expected.DiscoveryMagic, ProtocolConstants.DiscoveryMagic);
        Assert.Equal(expected.AudioHeaderBytes, ProtocolConstants.AudioHeaderBytes);
        Assert.Equal(expected.NackHeaderBytes, ProtocolConstants.NackHeaderBytes);
        Assert.Equal(expected.NackMaxSequences, ProtocolConstants.NackMaxSequences);
        Assert.Equal(expected.FlagSilence, ProtocolConstants.FlagSilence);
        Assert.Equal(expected.FlagRetransmit, ProtocolConstants.FlagRetransmit);
        Assert.Equal(expected.RetransmitWindowMs, ProtocolConstants.RetransmitWindowMs);
        Assert.Equal(expected.RetransmitWindowPacketsMusic, ProtocolConstants.RetransmitWindowPacketsMusic);

        Assert.Equal(expected.Discovery.RequestIntervalMs, ProtocolConstants.DiscoveryRequestIntervalMs);
        Assert.Equal(expected.Discovery.DeviceExpiryMs, ProtocolConstants.DeviceExpiryMs);
        Assert.Equal(expected.Discovery.MaxDatagramBytes, ProtocolConstants.DiscoveryMaxDatagramBytes);

        Assert.Equal(expected.Control.MaxLineBytes, ProtocolConstants.ControlMaxLineBytes);
        Assert.Equal(expected.Control.HandshakeTimeoutMs, ProtocolConstants.HandshakeTimeoutMs);
        Assert.Equal(expected.Control.HeartbeatIntervalMs, ProtocolConstants.HeartbeatIntervalMs);
        Assert.Equal(expected.Control.IdleTimeoutMs, ProtocolConstants.IdleTimeoutMs);
        Assert.Equal(expected.Control.StatsIntervalMs, ProtocolConstants.StatsIntervalMs);
        Assert.Equal(expected.Control.ModeSwitchTimeoutMs, ProtocolConstants.ModeSwitchTimeoutMs);

        Assert.Equal(expected.Nack.MaxAttemptsPerPacket, ProtocolConstants.NackMaxAttemptsPerPacket);
        Assert.Equal(expected.Nack.RetryIntervalMs, ProtocolConstants.NackRetryIntervalMs);

        Assert.Equal(expected.ModeOrder, ModeSpecs.ModeNames);
        Assert.Equal(expected.ModeOrder.Count, ModeSpecs.All.Count);
        Assert.Equal(1, ProtocolConstants.ProtocolVersion);
        Assert.Equal(Vectors.ProtocolVersion, ProtocolConstants.ProtocolVersion);
    }

    [Fact]
    public void Magics_MatchAsciiBytesAndStrings()
    {
        Assert.Equal(Vectors.Constants.AudioMagic, ProtocolConstants.AudioMagic);
        Assert.Equal("LSPK", ProtocolConstants.AudioMagic);
        Assert.Equal("LSNK", ProtocolConstants.NackMagic);
        Assert.Equal("LAN-SPEAKER", ProtocolConstants.DiscoveryMagic);
        Assert.Equal("LSPK"u8.ToArray(), ProtocolConstants.AudioMagicBytes.ToArray());
        Assert.Equal("LSNK"u8.ToArray(), ProtocolConstants.NackMagicBytes.ToArray());
        Assert.Equal(new byte[] { 0x4C, 0x53, 0x50, 0x4B }, ProtocolConstants.AudioMagicBytes.ToArray());
        Assert.Equal(new byte[] { 0x4C, 0x53, 0x4E, 0x4B }, ProtocolConstants.NackMagicBytes.ToArray());
    }

    [Fact]
    public void Modes_MatchVectorParametersAndDerivedValues()
    {
        foreach (ModeVector expected in Vectors.Constants.Modes)
        {
            Assert.True(ModeSpecs.TryParseName(expected.Name, out AudioMode mode), $"Unknown vector mode {expected.Name}");
            ModeSpec spec = ModeSpecs.Get(mode);

            Assert.Equal(expected.Name, spec.Name);
            Assert.Equal(expected.Id, (int)spec.Mode);
            Assert.Equal(expected.Id, spec.ModeId);
            Assert.Equal(expected.FormatId, spec.FormatId);
            Assert.Equal(expected.FormatId, (int)spec.Format);
            Assert.Equal(expected.Format, spec.FormatName);
            Assert.Equal(expected.PacketMs, spec.PacketMs);
            Assert.Equal(expected.FrameCount, spec.FrameCount);
            Assert.Equal(expected.InitialTargetMs, spec.InitialTargetMs);
            Assert.Equal(expected.TargetMinMs, spec.TargetMinMs);
            Assert.Equal(expected.TargetMaxMs, spec.TargetMaxMs);
            Assert.Equal(expected.MaxBufferMs, spec.MaxBufferMs);
            Assert.Equal(expected.NackEnabled, spec.NackEnabled);
            Assert.Equal(expected.PayloadBytes, spec.PayloadBytes);
            Assert.Equal(expected.PacketsPerSecond, spec.PacketsPerSecond);
            Assert.Equal(expected.BitrateBps, spec.BitrateBps);

            // Derived from the protocol table (§2).
            Assert.Equal(48000 * expected.PacketMs / 1000, spec.FrameCount);
            int bytesPerSample = expected.Format == "pcm16" ? 2 : 4;
            Assert.Equal(expected.FrameCount * 2 * bytesPerSample, spec.PayloadBytes);
            Assert.Equal(expected.PayloadBytes * 8 * expected.PacketsPerSecond, spec.BitrateBps);
            Assert.Equal(1000 / expected.PacketMs, spec.PacketsPerSecond);
            Assert.Equal(28 + expected.PayloadBytes, spec.PacketBytes);
            Assert.Equal(expected.FrameCount * 2, spec.SamplesPerPacket);
            Assert.Equal(bytesPerSample, spec.BytesPerSample);
            Assert.Equal(expected.PacketMs * 1000L, spec.PacketUs);
            Assert.InRange(spec.InitialTargetMs, spec.TargetMinMs, spec.TargetMaxMs);
        }
    }

    [Fact]
    public void ModeTable_HasExactFrozenRows()
    {
        Assert.Equal("low", ModeSpecs.Low.Name);
        Assert.Equal(0, (int)ModeSpecs.Low.Mode);
        Assert.Equal(1, ModeSpecs.Low.FormatId);
        Assert.Equal("pcm16", ModeSpecs.Low.FormatName);
        Assert.Equal(5, ModeSpecs.Low.PacketMs);
        Assert.Equal(240, ModeSpecs.Low.FrameCount);
        Assert.Equal(960, ModeSpecs.Low.PayloadBytes);
        Assert.Equal(988, ModeSpecs.Low.PacketBytes);
        Assert.Equal(200, ModeSpecs.Low.PacketsPerSecond);
        Assert.Equal(1_536_000, ModeSpecs.Low.BitrateBps);
        Assert.Equal(20, ModeSpecs.Low.InitialTargetMs);
        Assert.Equal(15, ModeSpecs.Low.TargetMinMs);
        Assert.Equal(25, ModeSpecs.Low.TargetMaxMs);
        Assert.Equal(40, ModeSpecs.Low.MaxBufferMs);
        Assert.False(ModeSpecs.Low.NackEnabled);

        Assert.Equal("balanced", ModeSpecs.Balanced.Name);
        Assert.Equal(1, (int)ModeSpecs.Balanced.Mode);
        Assert.Equal(1, ModeSpecs.Balanced.FormatId);
        Assert.Equal(10, ModeSpecs.Balanced.PacketMs);
        Assert.Equal(480, ModeSpecs.Balanced.FrameCount);
        Assert.Equal(1920, ModeSpecs.Balanced.PayloadBytes);
        Assert.Equal(1948, ModeSpecs.Balanced.PacketBytes);
        Assert.Equal(100, ModeSpecs.Balanced.PacketsPerSecond);
        Assert.Equal(1_536_000, ModeSpecs.Balanced.BitrateBps);
        Assert.Equal(60, ModeSpecs.Balanced.InitialTargetMs);
        Assert.Equal(50, ModeSpecs.Balanced.TargetMinMs);
        Assert.Equal(80, ModeSpecs.Balanced.TargetMaxMs);
        Assert.Equal(120, ModeSpecs.Balanced.MaxBufferMs);
        Assert.False(ModeSpecs.Balanced.NackEnabled);

        Assert.Equal("music", ModeSpecs.Music.Name);
        Assert.Equal(2, (int)ModeSpecs.Music.Mode);
        Assert.Equal(2, ModeSpecs.Music.FormatId);
        Assert.Equal("float32", ModeSpecs.Music.FormatName);
        Assert.Equal(20, ModeSpecs.Music.PacketMs);
        Assert.Equal(960, ModeSpecs.Music.FrameCount);
        Assert.Equal(7680, ModeSpecs.Music.PayloadBytes);
        Assert.Equal(7708, ModeSpecs.Music.PacketBytes);
        Assert.Equal(50, ModeSpecs.Music.PacketsPerSecond);
        Assert.Equal(3_072_000, ModeSpecs.Music.BitrateBps);
        Assert.Equal(320, ModeSpecs.Music.InitialTargetMs);
        Assert.Equal(300, ModeSpecs.Music.TargetMinMs);
        Assert.Equal(400, ModeSpecs.Music.TargetMaxMs);
        Assert.Equal(600, ModeSpecs.Music.MaxBufferMs);
        Assert.True(ModeSpecs.Music.NackEnabled);
    }

    [Theory]
    [InlineData("low", AudioMode.Low, 0)]
    [InlineData("balanced", AudioMode.Balanced, 1)]
    [InlineData("music", AudioMode.Music, 2)]
    public void ModeLookups_RoundTrip(string name, AudioMode mode, int id)
    {
        Assert.True(ModeSpecs.TryParseName(name, out AudioMode parsed));
        Assert.Equal(mode, parsed);
        Assert.Equal(name, ModeSpecs.NameOf(mode));
        Assert.Equal(mode, ModeSpecs.FromModeId((byte)id).Mode);
        Assert.True(ModeSpecs.TryFromModeId(id, out ModeSpec? spec));
        Assert.Same(ModeSpecs.Get(mode), spec);
        Assert.Equal(id, spec!.ModeId);
        Assert.Equal(id, (int)mode);
    }

    [Theory]
    [InlineData("LOW")]
    [InlineData("Balanced")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("ultra")]
    [InlineData("low ")]
    public void ModeLookups_RejectUnknownNames(string? name)
    {
        Assert.False(ModeSpecs.TryParseName(name, out _));
        Assert.False(ModeSpecs.IsValidName(name));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(255)]
    public void ModeLookups_RejectUnknownIds(int id)
    {
        Assert.False(ModeSpecs.TryFromModeId(id, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => ModeSpecs.FromModeId((byte)id));
    }

    [Theory]
    [InlineData("pcm16", AudioFormat.Pcm16, 1)]
    [InlineData("float32", AudioFormat.Float32, 2)]
    public void FormatLookups_RoundTrip(string name, AudioFormat format, int id)
    {
        Assert.True(ModeSpecs.TryParseFormatName(name, out AudioFormat parsed));
        Assert.Equal(format, parsed);
        Assert.Equal(id, (int)format);
        Assert.Equal(name, ModeSpecs.FormatNameOf(format == AudioFormat.Pcm16 ? AudioMode.Low : AudioMode.Music));
    }

    [Fact]
    public void EachMode_HasMatchingFormat()
    {
        Assert.Equal(AudioFormat.Pcm16, ModeSpecs.FormatOf(AudioMode.Low));
        Assert.Equal(AudioFormat.Pcm16, ModeSpecs.FormatOf(AudioMode.Balanced));
        Assert.Equal(AudioFormat.Float32, ModeSpecs.FormatOf(AudioMode.Music));
        Assert.True(ModeSpecs.IsFormatValidFor(AudioMode.Low, AudioFormat.Pcm16));
        Assert.False(ModeSpecs.IsFormatValidFor(AudioMode.Low, AudioFormat.Float32));
        Assert.False(ModeSpecs.IsFormatValidFor(AudioMode.Balanced, AudioFormat.Float32));
        Assert.False(ModeSpecs.IsFormatValidFor(AudioMode.Music, AudioFormat.Pcm16));
        Assert.Equal(988, ModeSpecs.PacketBytesOf(AudioMode.Low));
        Assert.Equal(1948, ModeSpecs.PacketBytesOf(AudioMode.Balanced));
        Assert.Equal(7708, ModeSpecs.PacketBytesOf(AudioMode.Music));
    }

    [Fact]
    public void FrozenLimits_MatchProtocol()
    {
        Assert.Equal(1200, ProtocolConstants.DiscoveryMaxDatagramBytes);
        Assert.Equal(4096, ProtocolConstants.ControlMaxLineBytes);
        Assert.Equal(3000, ProtocolConstants.TcpConnectTimeoutMs);
        Assert.Equal(3000, ProtocolConstants.HandshakeTimeoutMs);
        Assert.Equal(1000, ProtocolConstants.HeartbeatIntervalMs);
        Assert.Equal(5000, ProtocolConstants.IdleTimeoutMs);
        Assert.Equal(2000, ProtocolConstants.ModeSwitchTimeoutMs);
        Assert.Equal(500, ProtocolConstants.StatsIntervalMs);
        Assert.Equal(30, ProtocolConstants.RetransmitWindowPacketsMusic);
        Assert.Equal(600_000, ProtocolConstants.RetransmitWindowMs * 1000L);
        Assert.Equal(16, ProtocolConstants.NackHeaderBytes);
        Assert.Equal(28, ProtocolConstants.AudioHeaderBytes);
        Assert.Equal(64, ProtocolConstants.NackMaxSequences);
        Assert.Equal(272, ProtocolConstants.MaxNackPacketBytes);
        Assert.Equal(7708, ProtocolConstants.MaxAudioPacketBytes);
        Assert.Equal(1200, ProtocolConstants.DiscoveryMaxDatagramBytes);
    }
}
