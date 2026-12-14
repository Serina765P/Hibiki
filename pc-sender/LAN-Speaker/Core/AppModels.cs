using System.Collections.Generic;
using LanSpeaker.Audio;
using LanSpeaker.Net;
using LanSpeaker.Protocol;

namespace LanSpeaker;

/// <summary>Complete, immutable snapshot the WPF window renders on each UI tick.</summary>
public sealed record AppSnapshot(
    SessionSnapshot Session,
    IReadOnlyList<DiscoveredDevice> DiscoveredDevices,
    IReadOnlyList<CaptureDeviceInfo> AudioDevices,
    string? DefaultAudioDeviceId,
    string? SelectedAudioDeviceId,
    string? SelectedAudioDeviceName,
    string? AudioDevicesError,
    AudioMode SelectedMode,
    AudioMode DisplayMode,
    AudioMode? PendingTargetMode,
    bool IsActive,
    bool IsConnected,
    bool CanConnect,
    bool CanDisconnect,
    bool CanSwitchMode,
    string TargetText,
    float GainPercent,
    bool Muted,
    CaptureSnapshot Capture,
    string ReceiverName,
    string? ReceiverIp,
    ReceiverStatsSnapshot? ReceiverStats,
    AudioSendStats LocalStats,
    double SendBitrateBps,
    string StatusMessage,
    bool StatusIsError,
    bool DiscoveryStarted);
