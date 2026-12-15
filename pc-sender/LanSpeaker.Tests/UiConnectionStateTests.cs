using LanSpeaker.Net;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class UiConnectionStateTests
{
    [Theory]
    [InlineData(ConnectionPhase.Idle, false, ConnectionPhase.Idle)]
    [InlineData(ConnectionPhase.Idle, true, ConnectionPhase.Connecting)]
    [InlineData(ConnectionPhase.Connecting, false, ConnectionPhase.Connecting)]
    [InlineData(ConnectionPhase.Connected, false, ConnectionPhase.Connected)]
    public void EffectivePhase_TreatsPreSessionConnectAttemptAsConnecting(
        ConnectionPhase phase,
        bool canDisconnect,
        ConnectionPhase expected)
    {
        Assert.Equal(expected, UiConnectionState.EffectivePhase(phase, canDisconnect));
    }

    [Theory]
    [InlineData(ConnectionPhase.Idle, true, false, false, "连接设备", false, "Connect", false)]
    [InlineData(ConnectionPhase.Idle, true, false, true, "连接设备", true, "Connect", false)]
    [InlineData(ConnectionPhase.Idle, false, true, true, "取消连接", true, "Disconnect", true)]
    [InlineData(ConnectionPhase.Idle, false, false, true, "正在取消…", false, "Disconnect", true)]
    [InlineData(ConnectionPhase.Connecting, false, true, true, "取消连接", true, "Disconnect", true)]
    [InlineData(ConnectionPhase.Handshaking, false, true, true, "取消连接", true, "Disconnect", true)]
    [InlineData(ConnectionPhase.Connecting, false, false, true, "正在取消…", false, "Disconnect", true)]
    [InlineData(ConnectionPhase.Connected, false, true, true, "断开连接", true, "Disconnect", false)]
    [InlineData(ConnectionPhase.Connected, false, false, true, "正在断开…", false, "Disconnect", false)]
    [InlineData(ConnectionPhase.SwitchingMode, false, true, true, "断开连接", true, "Disconnect", false)]
    [InlineData(ConnectionPhase.SwitchingMode, false, false, true, "正在断开…", false, "Disconnect", false)]
    public void Compute_KeepsCancelAvailableBeforeSessionPhaseChanges(
        ConnectionPhase phase,
        bool canConnect,
        bool canDisconnect,
        bool hasTarget,
        string expectedText,
        bool expectedEnabled,
        string expectedAction,
        bool expectedStopIcon)
    {
        ConnectionButtonState state = UiConnectionState.Compute(phase, canConnect, canDisconnect, hasTarget);

        Assert.Equal(expectedText, state.Text);
        Assert.Equal(expectedEnabled, state.IsEnabled);
        Assert.Equal(expectedAction, state.Action.ToString());
        Assert.Equal(expectedStopIcon, state.UseStopIcon);
    }
}
