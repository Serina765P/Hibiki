using LanSpeaker.Net;

namespace LanSpeaker;

internal enum ConnectionButtonAction
{
    Connect,
    Disconnect,
}

internal readonly record struct ConnectionButtonState(
    string Text,
    bool IsEnabled,
    ConnectionButtonAction Action,
    bool UseStopIcon);

/// <summary>
/// Derives the primary button and phase presentation from snapshots.
/// SessionController marks a connect attempt in progress before the session
/// phase leaves Idle (DNS resolution and capture startup), so the UI must treat
/// "Idle + CanDisconnect" as a cancellable connection attempt.
/// </summary>
internal static class UiConnectionState
{
    public static ConnectionPhase EffectivePhase(ConnectionPhase phase, bool canDisconnect)
    {
        return phase == ConnectionPhase.Idle && canDisconnect
            ? ConnectionPhase.Connecting
            : phase;
    }

    public static ConnectionButtonState Compute(
        ConnectionPhase phase,
        bool canConnect,
        bool canDisconnect,
        bool hasTarget)
    {
        if (phase == ConnectionPhase.Idle)
        {
            if (canDisconnect)
            {
                return new ConnectionButtonState("取消连接", true, ConnectionButtonAction.Disconnect, UseStopIcon: true);
            }

            if (!canConnect)
            {
                return new ConnectionButtonState("正在取消…", false, ConnectionButtonAction.Disconnect, UseStopIcon: true);
            }

            return new ConnectionButtonState(
                "连接设备",
                hasTarget,
                ConnectionButtonAction.Connect,
                UseStopIcon: false);
        }

        if (phase == ConnectionPhase.Connected)
        {
            return canDisconnect
                ? new ConnectionButtonState("断开连接", true, ConnectionButtonAction.Disconnect, UseStopIcon: false)
                : new ConnectionButtonState("正在断开…", false, ConnectionButtonAction.Disconnect, UseStopIcon: false);
        }

        if (phase is ConnectionPhase.Connecting or ConnectionPhase.Handshaking)
        {
            return canDisconnect
                ? new ConnectionButtonState("取消连接", true, ConnectionButtonAction.Disconnect, UseStopIcon: true)
                : new ConnectionButtonState("正在取消…", false, ConnectionButtonAction.Disconnect, UseStopIcon: true);
        }

        // SwitchingMode: the session is live, so the primary action is disconnect.
        return canDisconnect
            ? new ConnectionButtonState("断开连接", true, ConnectionButtonAction.Disconnect, UseStopIcon: false)
            : new ConnectionButtonState("正在断开…", false, ConnectionButtonAction.Disconnect, UseStopIcon: false);
    }
}
