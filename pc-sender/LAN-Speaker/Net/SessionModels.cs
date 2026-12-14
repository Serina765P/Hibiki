using System;
using System.Net;
using LanSpeaker.Protocol;

namespace LanSpeaker.Net;

/// <summary>UI-facing connection phase (§7.2).</summary>
public enum ConnectionPhase
{
    Idle,
    Connecting,
    Handshaking,
    Connected,
    SwitchingMode,
}

/// <summary>A resolved receiver target. Manual connections use the default ports; discovered devices carry their announced ports.</summary>
public sealed record SessionTarget(
    IPAddress Address,
    int ControlPort,
    int AudioPort,
    string? ReceiverDeviceId,
    string? ReceiverName,
    bool FromDiscovery)
{
    public string IpText => Address.ToString();
}

/// <summary>Result of a connect attempt (handshake completed or failed).</summary>
public sealed record ConnectResult(bool Success, string? Message, bool Cancelled = false)
{
    public static ConnectResult Ok() => new(true, null);

    public static ConnectResult Fail(string message, bool cancelled = false) => new(false, message, cancelled);
}

/// <summary>Result of a local mode-switch request.</summary>
public sealed record ModeSwitchRequestResult(bool Accepted, string Message);

/// <summary>Last accepted receiver stats snapshot and when it arrived (Unix epoch ms).</summary>
public sealed record ReceiverStatsSnapshot(StatsMessage Stats, long ReceivedAtMs);

/// <summary>Thread-safe, UI-facing snapshot of the control/audio session.</summary>
public sealed record SessionSnapshot(
    ConnectionPhase Phase,
    AudioMode CurrentMode,
    AudioMode PreferredMode,
    bool HasPendingSwitch,
    AudioMode? PendingTargetMode,
    string? ReceiverIp,
    int? ReceiverControlPort,
    int? ReceiverAudioPort,
    string? ReceiverName,
    string? ReceiverDeviceId,
    string? StatusMessage,
    bool StatusIsError,
    ReceiverStatsSnapshot? ReceiverStats,
    AudioSendStats LocalStats,
    double SendBitrateBps);
