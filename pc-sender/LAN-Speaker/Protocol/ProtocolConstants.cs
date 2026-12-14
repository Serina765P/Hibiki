using System;

namespace LanSpeaker.Protocol;

/// <summary>
/// Frozen protocol v1 constants. Every value mirrors docs/protocol.md and the
/// constants block of docs/test-vectors.json; tests assert them field by field.
/// </summary>
public static class ProtocolConstants
{
    public const int ProtocolVersion = 1;

    // Transport ports.
    public const int DiscoveryUdpPort = 47820;
    public const int ControlTcpPort = 47821;
    public const int AudioUdpPort = 47822;

    // Audio format.
    public const int SampleRate = 48000;
    public const int Channels = 2;

    // Magic strings / bytes.
    public const string DiscoveryMagic = "LAN-SPEAKER";
    public const string AudioMagic = "LSPK";
    public const string NackMagic = "LSNK";
    public const string DiscoverType = "discover";
    public const string AnnounceType = "announce";

    public static ReadOnlySpan<byte> AudioMagicBytes => "LSPK"u8;
    public static ReadOnlySpan<byte> NackMagicBytes => "LSNK"u8;

    // Binary header sizes.
    public const int AudioHeaderBytes = 28;
    public const int NackHeaderBytes = 16;
    public const int NackMaxSequences = 64;
    public const int MaxAudioPayloadBytes = 7680;
    public const int MaxAudioPacketBytes = AudioHeaderBytes + MaxAudioPayloadBytes;
    public const int MaxNackPacketBytes = NackHeaderBytes + 4 * NackMaxSequences;

    // Header flags (bit 0 / bit 1; bits 2..7 are reserved and ignored on receive).
    public const byte FlagSilence = 0x01;
    public const byte FlagRetransmit = 0x02;
    public const byte KnownFlagsMask = FlagSilence | FlagRetransmit;

    // Retransmission window (music mode only).
    public const int RetransmitWindowMs = 600;
    public const int RetransmitWindowPacketsMusic = 30;

    // Discovery timing.
    public const int DiscoveryRequestIntervalMs = 2000;
    public const int DeviceExpiryMs = 7000;
    public const int DiscoveryMaxDatagramBytes = 1200;

    // Control channel timing and limits.
    public const int ControlMaxLineBytes = 4096;
    public const int TcpConnectTimeoutMs = 3000;
    public const int HandshakeTimeoutMs = 3000;
    public const int HeartbeatIntervalMs = 1000;
    public const int IdleTimeoutMs = 5000;
    public const int StatsIntervalMs = 500;
    public const int ModeSwitchTimeoutMs = 2000;

    // NACK receiver contract (documented for both ends; the sender side of the
    // contract is the 600 ms retransmission ring).
    public const int NackMaxAttemptsPerPacket = 3;
    public const int NackRetryIntervalMs = 25;

    // Text limits from Appendix A.
    public const int DeviceIdMinLength = 1;
    public const int DeviceIdMaxLength = 64;
    public const int DeviceNameMinLength = 1;
    public const int DeviceNameMaxLength = 80;
    public const int RequestIdMinLength = 1;
    public const int RequestIdMaxLength = 64;
    public const int ByeReasonMinLength = 1;
    public const int ByeReasonMaxLength = 64;
    public const int ErrorMessageMinLength = 1;
    public const int ErrorMessageMaxLength = 200;

    // sessionId range: non-zero unsigned 32-bit.
    public const uint SessionIdMin = 1;
    public const uint SessionIdMax = uint.MaxValue;

    // Discovery announce states.
    public const string StateListening = "listening";
    public const string StateStreaming = "streaming";
}
