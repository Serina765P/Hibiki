using System;
using System.Linq;
using LanSpeaker.Net;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class SenderControlStateTests
{
    private const string DeviceId = "pc-3f2a9c1b7d4e5f60";
    private const string DeviceName = "DESKTOP-7Q2K9M";
    private const uint SessionId = 0x12345678;
    private const long T0 = 1_767_225_600_000;

    private static readonly TestVectors Vectors = TestVectors.Load();

    // ---- Handshake ---------------------------------------------------------

    [Fact]
    public void BuildHello_MatchesGoldenVectorLine()
    {
        SenderControlState state = NewState();
        HelloMessage hello = state.BuildHello();
        string line = ControlMessageCodec.Serialize(hello);

        Assert.Equal(Vectors.Control("hello_balanced").Line, line);
        Assert.Equal(DeviceId, hello.DeviceId);
        Assert.Equal(DeviceName, hello.DeviceName);
        Assert.Equal(SessionId, hello.SessionId);
        Assert.Equal(AudioMode.Balanced, hello.PreferredMode);
        Assert.Equal(1, hello.ProtocolVersion);
    }

    [Fact]
    public void Handshake_ValidAck_CompletesAndStartsAudio()
    {
        SenderControlState state = NewState();
        state.MarkHelloSent(T0);

        HelloAckMessage ack = AckFor(state, AudioMode.Balanced, udpAudioPort: 50000);
        ControlTurnResult result = state.HandleInbound(ack, T0 + 100);

        Assert.Equal(ControlOutcome.HandshakeCompleted, result.Outcome);
        Assert.True(result.HandshakeCompleted);
        Assert.False(result.SessionEnded);
        Assert.False(result.IsError);
        Assert.Equal(ack, result.HelloAck);
        Assert.Null(result.PeerHeartbeat);
        Assert.Null(result.AcceptedStats);
        Assert.Equal(new[] { SessionActionKind.StartAudio }, Kinds(result));
        Assert.Equal(AudioMode.Balanced, result.Actions[0].Mode);

        Assert.True(state.HandshakeCompleted);
        Assert.False(state.IsEnded);
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
        Assert.Equal(AudioMode.Balanced, state.PreferredMode);
        Assert.Null(state.PendingSwitch);
        Assert.False(state.HasPendingSwitch);
        Assert.Equal(T0 + 100, state.LastValidInboundMs);
        Assert.Contains("Connected to Test Tablet", result.UserMessage);
        Assert.Contains("android-test", result.UserMessage);
        Assert.Contains("balanced", result.UserMessage);

        // Idle-silence baseline: no heartbeat at handshake, first one after 1000 ms.
        Assert.Equal(0, state.LastHeartbeatSeq);
        Assert.Equal(ControlOutcome.None, state.Tick(T0 + 1099).Outcome);
        ControlTurnResult beat = state.Tick(T0 + 1100);
        Assert.Equal(ControlOutcome.HeartbeatScheduled, beat.Outcome);
    }

    [Fact]
    public void Handshake_AcceptedModeIsAuthoritativeForInitialMode()
    {
        // Even if the receiver applied a different valid mode than preferred, the
        // ack's mode is what both ends use; format consistency is enforced by the codec.
        SenderControlState state = NewState(AudioMode.Low);
        state.MarkHelloSent(T0);
        HelloAckMessage ack = AckFor(state, AudioMode.Music);

        ControlTurnResult result = state.HandleInbound(ack, T0 + 50);

        Assert.Equal(ControlOutcome.HandshakeCompleted, result.Outcome);
        Assert.Equal(AudioMode.Music, state.CurrentMode);
        Assert.Equal(AudioMode.Music, result.Actions[0].Mode);
        Assert.Equal(AudioMode.Low, state.PreferredMode);
    }

    [Fact]
    public void Handshake_WrongSessionIdAck_IsIgnoredUntilMatchingAck()
    {
        SenderControlState state = NewState();
        state.MarkHelloSent(T0);

        HelloAckMessage foreign = AckFor(state, AudioMode.Balanced, session: SessionId + 1);
        ControlTurnResult ignored = state.HandleInbound(foreign, T0 + 100);

        Assert.Equal(ControlOutcome.HandshakeIgnored, ignored.Outcome);
        Assert.Empty(ignored.Actions);
        Assert.False(ignored.HandshakeCompleted);
        Assert.Null(ignored.HelloAck);
        Assert.False(state.HandshakeCompleted);
        Assert.False(state.IsEnded);

        // Still waiting for the matching ack: timeout applies at 3000 ms.
        Assert.Equal(ControlOutcome.None, state.Tick(T0 + 2999).Outcome);

        HelloAckMessage matching = AckFor(state, AudioMode.Balanced);
        ControlTurnResult ok = state.HandleInbound(matching, T0 + 2500);
        Assert.Equal(ControlOutcome.HandshakeCompleted, ok.Outcome);
        Assert.Equal(matching, ok.HelloAck);
    }

    [Fact]
    public void Handshake_UnsupportedProtocolVersion_IsRejectedWithErrorAndClose()
    {
        SenderControlState state = NewState();
        state.MarkHelloSent(T0);

        ControlTurnResult result = state.HandleInbound(AckFor(state, AudioMode.Balanced, version: 2), T0 + 100);

        Assert.Equal(ControlOutcome.HandshakeRejected, result.Outcome);
        Assert.True(result.IsError);
        Assert.True(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        ErrorMessage error = Assert.IsType<ErrorMessage>(result.Actions[0].Message);
        Assert.Equal(ProtocolErrorCodes.UnsupportedVersion, error.Code);
        Assert.Contains("2", error.Message);
        Assert.True(state.IsEnded);
        Assert.False(state.HandshakeCompleted);
        Assert.Contains("protocol version", result.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("v1", result.UserMessage);
    }

    [Fact]
    public void Handshake_Timeout_AtExactlyThreeSeconds()
    {
        SenderControlState state = NewState();

        // Without MarkHelloSent the handshake timer is not running.
        Assert.Empty(state.Tick(T0 + 1_000_000).Actions);
        Assert.False(state.IsEnded);

        state.MarkHelloSent(T0);
        Assert.Empty(state.Tick(T0 + 2999).Actions);
        Assert.False(state.IsEnded);

        ControlTurnResult timeout = state.Tick(T0 + 3000);
        Assert.Equal(ControlOutcome.HandshakeTimeout, timeout.Outcome);
        Assert.True(timeout.SessionEnded);
        Assert.True(timeout.IsError);
        Assert.Equal(new[] { SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(timeout));
        Assert.True(state.IsEnded);
        Assert.Contains("3000", timeout.UserMessage);
        Assert.Contains("helloAck", timeout.UserMessage);
        Assert.Empty(state.Tick(T0 + 4000).Actions);
    }

    [Fact]
    public void Handshake_PeerBusyError_EndsWithoutSendingAnythingBack()
    {
        SenderControlState state = NewState();
        state.MarkHelloSent(T0);

        var error = new ErrorMessage(ProtocolErrorCodes.Busy, "A sender is already connected.", null);
        ControlTurnResult result = state.HandleInbound(error, T0 + 100);

        Assert.Equal(ControlOutcome.PeerError, result.Outcome);
        Assert.True(result.IsError);
        Assert.True(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        Assert.True(state.IsEnded);
        Assert.False(state.HandshakeCompleted);
        Assert.Contains("busy", result.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("already connected", result.UserMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("heartbeat")]
    [InlineData("setMode")]
    [InlineData("hello")]
    [InlineData("stats")]
    public void Handshake_UnexpectedMessages_AreProtocolErrors(string type)
    {
        SenderControlState state = NewState();
        state.MarkHelloSent(T0);
        ControlMessage message = type switch
        {
            "heartbeat" => ControlMessageCodec.BuildHeartbeat(1, T0),
            "setMode" => new SetModeMessage("r-1", "low"),
            "hello" => ControlMessageCodec.BuildHello("pc-x", "PC", 7, AudioMode.Low),
            "stats" => ControlMessageCodec.BuildStats(AudioMode.Balanced, true, 1, 1, 1, 1, 0, 0, 0, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };

        ControlTurnResult result = state.HandleInbound(message, T0 + 10);

        Assert.Equal(ControlOutcome.ProtocolError, result.Outcome);
        Assert.True(result.IsError);
        Assert.True(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        ErrorMessage error = Assert.IsType<ErrorMessage>(result.Actions[0].Message);
        Assert.Equal(ProtocolErrorCodes.BadMessage, error.Code);
        Assert.Contains(type, error.Message);
        Assert.True(state.IsEnded);
    }

    // ---- Heartbeats and idle timeout --------------------------------------

    [Fact]
    public void Heartbeats_StartAtOneAndIncrementEverySecond()
    {
        SenderControlState state = Handshaken(); // ack at T0 + 5

        Assert.Equal(ControlOutcome.None, state.Tick(T0 + 1004).Outcome); // 999 ms since ack

        ControlTurnResult first = state.Tick(T0 + 1005); // 1000 ms since ack
        Assert.Equal(ControlOutcome.HeartbeatScheduled, first.Outcome);
        Assert.Equal(new[] { SessionActionKind.SendControl }, Kinds(first));
        HeartbeatMessage beat1 = Assert.IsType<HeartbeatMessage>(first.Actions[0].Message);
        Assert.Equal(1, beat1.Seq);
        Assert.Equal(T0 + 1005, beat1.ClientTimeMs);
        Assert.Equal("{\"type\":\"heartbeat\",\"seq\":1,\"clientTimeMs\":1767225601005}", ControlMessageCodec.Serialize(beat1));
        Assert.Equal(1, state.LastHeartbeatSeq);
        Assert.False(state.IsEnded);

        Assert.Equal(ControlOutcome.None, state.Tick(T0 + 2004).Outcome);
        ControlTurnResult second = state.Tick(T0 + 2005);
        HeartbeatMessage beat2 = Assert.IsType<HeartbeatMessage>(second.Actions[0].Message);
        Assert.Equal(2, beat2.Seq);
        Assert.Equal(T0 + 2005, beat2.ClientTimeMs);
        Assert.Equal(2, state.LastHeartbeatSeq);

        // A late tick sends exactly one heartbeat (with the current time), not a burst.
        ControlTurnResult late = state.Tick(T0 + 4600);
        HeartbeatMessage beat3 = Assert.IsType<HeartbeatMessage>(late.Actions[0].Message);
        Assert.Equal(3, beat3.Seq);
        Assert.Equal(T0 + 4600, beat3.ClientTimeMs);
        Assert.Single(late.Actions);
    }

    [Fact]
    public void IdleTimeout_AtExactlyFiveSecondsWithoutValidInput()
    {
        SenderControlState state = Handshaken(); // lastValid = T0 + 5

        // At T0+5004 the age is 4999 ms: still alive; a heartbeat is due, not a timeout.
        ControlTurnResult justBefore = state.Tick(T0 + 5004);
        Assert.NotEqual(ControlOutcome.IdleTimeout, justBefore.Outcome);
        Assert.False(state.IsEnded);

        ControlTurnResult idle = state.Tick(T0 + 5005); // age = 5000 ms
        Assert.Equal(ControlOutcome.IdleTimeout, idle.Outcome);
        Assert.True(idle.SessionEnded);
        Assert.True(idle.IsError);
        Assert.Equal(new[] { SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(idle));
        Assert.True(state.IsEnded);
        Assert.Contains("5000", idle.UserMessage);
    }

    [Fact]
    public void ValidInboundMessages_RefreshTheIdleTimer()
    {
        SenderControlState state = Handshaken();
        ControlTurnResult heartbeat = state.HandleInbound(ControlMessageCodec.BuildHeartbeat(17, T0), T0 + 4000);
        Assert.Equal(ControlOutcome.PeerHeartbeat, heartbeat.Outcome);

        ControlTurnResult tick1 = state.Tick(T0 + 5004); // age 1004 ms, not idle; heartbeat due
        Assert.False(state.IsEnded);
        Assert.Equal(ControlOutcome.HeartbeatScheduled, tick1.Outcome);
        Assert.Single(tick1.Actions);

        // Stats also refresh idle.
        ControlTurnResult statsTurn = state.HandleInbound(
            ControlMessageCodec.BuildStats(AudioMode.Balanced, true, 60, 70, 1, 10, 0, 0, 0, 0),
            T0 + 8000);
        Assert.Equal(ControlOutcome.StatsAccepted, statsTurn.Outcome);

        Assert.NotEqual(ControlOutcome.IdleTimeout, state.Tick(T0 + 12_999).Outcome);
        ControlTurnResult idle = state.Tick(T0 + 13_000); // 5000 ms after the stats line
        Assert.Equal(ControlOutcome.IdleTimeout, idle.Outcome);
    }

    [Fact]
    public void InboundHeartbeat_RecordsPeerHeartbeatAndRefreshesIdle()
    {
        SenderControlState state = Handshaken();
        var hb = new HeartbeatMessage(17, T0);

        ControlTurnResult result = state.HandleInbound(hb, T0 + 3000);

        Assert.Equal(ControlOutcome.PeerHeartbeat, result.Outcome);
        Assert.Equal(hb, result.PeerHeartbeat);
        Assert.Empty(result.Actions);
        Assert.False(result.IsError);
        Assert.Null(result.UserMessage);
        Assert.Equal(17, state.LastPeerHeartbeatSeq);
        Assert.Equal(T0 + 3000, state.LastPeerHeartbeatMs);
        Assert.Equal(T0 + 3000, state.LastValidInboundMs);
        Assert.NotEqual(ControlOutcome.IdleTimeout, state.Tick(T0 + 7999).Outcome);
        Assert.Equal(ControlOutcome.IdleTimeout, state.Tick(T0 + 8000).Outcome);
    }

    // ---- Stats -------------------------------------------------------------

    [Fact]
    public void Stats_ForCurrentMode_AreAcceptedWithoutActions()
    {
        SenderControlState state = Handshaken(AudioMode.Music);
        StatsMessage stats = ControlMessageCodec.BuildStats(AudioMode.Music, true, 312.5, 348.0, 2.4, 1600, 4, 3, 4, 0);

        ControlTurnResult result = state.HandleInbound(stats, T0 + 500);

        Assert.Equal(ControlOutcome.StatsAccepted, result.Outcome);
        Assert.Equal(stats, result.AcceptedStats);
        Assert.Empty(result.Actions);
        Assert.False(result.IsError);
        Assert.False(result.SessionEnded);
        Assert.Null(result.UserMessage);
        Assert.Equal(T0 + 500, state.LastValidInboundMs);
    }

    [Fact]
    public void Stats_ForDifferentMode_AreIgnoredButStillRefreshIdle()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        StatsMessage stale = ControlMessageCodec.BuildStats(AudioMode.Music, true, 312.5, 348, 2.4, 1600, 4, 3, 4, 0);

        ControlTurnResult result = state.HandleInbound(stale, T0 + 4000);

        Assert.Equal(ControlOutcome.StatsIgnored, result.Outcome);
        Assert.Null(result.AcceptedStats);
        Assert.Empty(result.Actions);
        Assert.False(result.IsError);
        Assert.False(result.SessionEnded);
        Assert.Equal(T0 + 4000, state.LastValidInboundMs);
        Assert.NotEqual(ControlOutcome.IdleTimeout, state.Tick(T0 + 5004).Outcome);
    }

    // ---- Android-initiated mode switches (PC as responder) ----------------

    [Fact]
    public void PeerSetMode_Valid_StopsAudioAppliesModeRepliesThenResumes()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        var setMode = new SetModeMessage("android-req-1", "music");

        ControlTurnResult result = state.HandleInbound(setMode, T0 + 1000);

        Assert.Equal(ControlOutcome.PeerModeSwitchApplied, result.Outcome);
        Assert.False(result.IsError);
        Assert.False(result.SessionEnded);
        Assert.Equal(
            new[] { SessionActionKind.SwitchModeAndPause, SessionActionKind.SendControl, SessionActionKind.ResumeAudio },
            Kinds(result));
        Assert.Equal(AudioMode.Music, result.Actions[0].Mode);

        ModeChangedMessage reply = Assert.IsType<ModeChangedMessage>(result.Actions[1].Message);
        Assert.Equal("android-req-1", reply.RequestId);
        Assert.Equal(AudioMode.Music, reply.Mode);
        Assert.True(reply.Ok);
        Assert.Null(reply.Error);
        Assert.Equal("{\"type\":\"modeChanged\",\"requestId\":\"android-req-1\",\"mode\":\"music\",\"ok\":true}", ControlMessageCodec.Serialize(reply));

        Assert.Equal(AudioMode.Music, state.CurrentMode);
        Assert.Null(state.PendingSwitch);
        Assert.Contains("balanced -> music", result.UserMessage);
        Assert.Contains("sequence 0", result.UserMessage);
    }

    [Fact]
    public void PeerSetMode_SameMode_ReappliesAndRestartsSequence()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);

        ControlTurnResult result = state.HandleInbound(new SetModeMessage("android-same", "balanced"), T0 + 1000);

        Assert.Equal(ControlOutcome.PeerModeSwitchApplied, result.Outcome);
        Assert.Equal(
            new[] { SessionActionKind.SwitchModeAndPause, SessionActionKind.SendControl, SessionActionKind.ResumeAudio },
            Kinds(result));
        Assert.Equal(AudioMode.Balanced, result.Actions[0].Mode);
        ModeChangedMessage ok = Assert.IsType<ModeChangedMessage>(result.Actions[1].Message);
        Assert.True(ok.Ok);
        Assert.Equal(AudioMode.Balanced, ok.Mode);
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
    }

    [Theory]
    [InlineData("ultra")]
    [InlineData("")]
    [InlineData("Music")]
    [InlineData("music ")]
    public void PeerSetMode_InvalidMode_RepliesInvalidModeWithoutPausingOrSwitching(string mode)
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);

        ControlTurnResult result = state.HandleInbound(new SetModeMessage("android-bad", mode), T0 + 1000);

        Assert.Equal(ControlOutcome.PeerModeSwitchRejectedInvalidMode, result.Outcome);
        Assert.False(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.SendControl }, Kinds(result));
        ModeChangedMessage reply = Assert.IsType<ModeChangedMessage>(result.Actions[0].Message);
        Assert.Equal("android-bad", reply.RequestId);
        Assert.Equal(AudioMode.Balanced, reply.Mode);
        Assert.False(reply.Ok);
        Assert.Equal(ModeSwitchErrorCodes.InvalidMode, reply.Error);
        Assert.Equal("{\"type\":\"modeChanged\",\"requestId\":\"android-bad\",\"mode\":\"balanced\",\"ok\":false,\"error\":\"invalidMode\"}", ControlMessageCodec.Serialize(reply));
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
        Assert.Null(state.PendingSwitch);
        Assert.Contains("invalid", result.UserMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PeerSetMode_WhilePcRequestPending_IsRejectedWithSwitchInProgress()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        ControlTurnResult started = state.RequestModeSwitch(AudioMode.Music, "pc-req-1", T0 + 1000);
        Assert.Equal(ControlOutcome.ModeSwitchStarted, started.Outcome);

        ControlTurnResult result = state.HandleInbound(new SetModeMessage("android-req-2", "low"), T0 + 1100);

        Assert.Equal(ControlOutcome.PeerModeSwitchRejectedInProgress, result.Outcome);
        Assert.Equal(new[] { SessionActionKind.SendControl }, Kinds(result));
        ModeChangedMessage reply = Assert.IsType<ModeChangedMessage>(result.Actions[0].Message);
        Assert.Equal("android-req-2", reply.RequestId);
        Assert.Equal(AudioMode.Balanced, reply.Mode);
        Assert.False(reply.Ok);
        Assert.Equal(ModeSwitchErrorCodes.SwitchInProgress, reply.Error);
        Assert.Equal("{\"type\":\"modeChanged\",\"requestId\":\"android-req-2\",\"mode\":\"balanced\",\"ok\":false,\"error\":\"switchInProgress\"}", ControlMessageCodec.Serialize(reply));

        // Our pending request survives; the mode and sequence are untouched.
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
        Assert.NotNull(state.PendingSwitch);
        Assert.Equal("pc-req-1", state.PendingSwitch!.RequestId);
    }

    [Fact]
    public void PeerSetMode_InvalidModeWhilePcRequestPending_RepliesInvalidModeAndKeepsPending()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "pc-req-1", T0 + 1000);

        ControlTurnResult result = state.HandleInbound(new SetModeMessage("android-bad", "bogus"), T0 + 1100);

        Assert.Equal(ControlOutcome.PeerModeSwitchRejectedInvalidMode, result.Outcome);
        ModeChangedMessage reply = Assert.IsType<ModeChangedMessage>(result.Actions[0].Message);
        Assert.Equal(ModeSwitchErrorCodes.InvalidMode, reply.Error);
        Assert.NotNull(state.PendingSwitch);
        Assert.Equal("pc-req-1", state.PendingSwitch!.RequestId);
    }

    // ---- PC-initiated mode switches ---------------------------------------

    [Fact]
    public void RequestModeSwitch_PausesAndSendsSetMode()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);

        ControlTurnResult result = state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        Assert.Equal(ControlOutcome.ModeSwitchStarted, result.Outcome);
        Assert.False(result.IsError);
        Assert.Equal(new[] { SessionActionKind.PauseAudio, SessionActionKind.SendControl }, Kinds(result));
        SetModeMessage setMode = Assert.IsType<SetModeMessage>(result.Actions[1].Message);
        Assert.Equal("req-1", setMode.RequestId);
        Assert.Equal("music", setMode.Mode);
        Assert.Equal("{\"type\":\"setMode\",\"requestId\":\"req-1\",\"mode\":\"music\"}", ControlMessageCodec.Serialize(setMode));

        PendingModeSwitch? pending = state.PendingSwitch;
        Assert.NotNull(pending);
        Assert.Equal("req-1", pending!.RequestId);
        Assert.Equal(AudioMode.Music, pending.TargetMode);
        Assert.Equal(T0 + 3000, pending.DeadlineMs); // 2000 ms budget
        Assert.True(state.HasPendingSwitch);
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
        Assert.Contains("Switching mode to music", result.UserMessage);
    }

    [Fact]
    public void RequestModeSwitch_SecondRequestOrSameMode_IsRejectedWithoutActions()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        Assert.Equal(ControlOutcome.ModeSwitchStarted, state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000).Outcome);

        ControlTurnResult second = state.RequestModeSwitch(AudioMode.Low, "req-2", T0 + 1100);
        Assert.Equal(ControlOutcome.ModeSwitchRejected, second.Outcome);
        Assert.Empty(second.Actions);
        Assert.False(second.IsError);
        Assert.Contains("already in progress", second.UserMessage);
        Assert.Equal("req-1", state.PendingSwitch!.RequestId);

        SenderControlState fresh = Handshaken(AudioMode.Balanced);
        ControlTurnResult same = fresh.RequestModeSwitch(AudioMode.Balanced, "req-same", T0 + 1000);
        Assert.Equal(ControlOutcome.ModeSwitchRejected, same.Outcome);
        Assert.Empty(same.Actions);
        Assert.Null(fresh.PendingSwitch);
        Assert.Contains("Already using balanced", same.UserMessage);
    }

    [Fact]
    public void RequestModeSwitch_NotConnected_IsRejected()
    {
        SenderControlState state = NewState();

        ControlTurnResult result = state.RequestModeSwitch(AudioMode.Music, "req-1", T0);

        Assert.Equal(ControlOutcome.ModeSwitchRejected, result.Outcome);
        Assert.Empty(result.Actions);
        Assert.False(result.IsError);
        Assert.Contains("Not connected", result.UserMessage);
        Assert.Null(state.PendingSwitch);
    }

    [Fact]
    public void RequestModeSwitch_ValidatesRequestIdAndMode()
    {
        SenderControlState state = Handshaken();
        Assert.Throws<ArgumentException>(() => state.RequestModeSwitch(AudioMode.Music, "", T0));
        Assert.Throws<ArgumentException>(() => state.RequestModeSwitch(AudioMode.Music, new string('r', 65), T0));
        Assert.Throws<ArgumentOutOfRangeException>(() => state.RequestModeSwitch((AudioMode)9, "req", T0));
        Assert.Null(state.PendingSwitch);
    }

    [Fact]
    public void ModeChanged_Ok_AppliesModeResetsAndResumes()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        ControlTurnResult result = state.HandleInbound(ControlMessageCodec.BuildModeChangedOk("req-1", AudioMode.Music), T0 + 1500);

        Assert.Equal(ControlOutcome.ModeSwitchSucceeded, result.Outcome);
        Assert.False(result.IsError);
        Assert.False(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.SwitchModeAndPause, SessionActionKind.ResumeAudio }, Kinds(result));
        Assert.Equal(AudioMode.Music, result.Actions[0].Mode);
        Assert.Equal(AudioMode.Music, state.CurrentMode);
        Assert.Null(state.PendingSwitch);
        Assert.Contains("Mode switched to music", result.UserMessage);
        Assert.Contains("sequence 0", result.UserMessage);
    }

    [Fact]
    public void ModeChanged_Ok_AppliesResponseModeIfItDiffersFromRequest()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        ControlTurnResult result = state.HandleInbound(ControlMessageCodec.BuildModeChangedOk("req-1", AudioMode.Low), T0 + 1500);

        Assert.Equal(ControlOutcome.ModeSwitchSucceeded, result.Outcome);
        Assert.Equal(AudioMode.Low, result.Actions[0].Mode);
        Assert.Equal(AudioMode.Low, state.CurrentMode);
        Assert.Null(state.PendingSwitch);
        Assert.Contains("switched to low", result.UserMessage);
    }

    [Fact]
    public void ModeChanged_Rejected_ResumesOldModeWithoutReset()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        ControlTurnResult result = state.HandleInbound(
            ControlMessageCodec.BuildModeChangedRejected("req-1", AudioMode.Balanced, ModeSwitchErrorCodes.SwitchInProgress),
            T0 + 1500);

        Assert.Equal(ControlOutcome.ModeSwitchFailed, result.Outcome);
        Assert.True(result.IsError);
        Assert.False(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.ResumeAudio }, Kinds(result)); // no SwitchModeAndPause => no reset
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
        Assert.Null(state.PendingSwitch);
        Assert.Contains("rejected", result.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("switchInProgress", result.UserMessage);
        Assert.Contains("staying in balanced", result.UserMessage);
    }

    [Fact]
    public void ModeChanged_Rejected_WithPreAppliedReceiverMode_StillKeepsOldMode()
    {
        // In a simultaneous race the Android requester may report its pre-applied
        // mode in the failure response; the PC must keep its own effective mode.
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        ControlTurnResult result = state.HandleInbound(
            ControlMessageCodec.BuildModeChangedRejected("req-1", AudioMode.Low, ModeSwitchErrorCodes.SwitchInProgress),
            T0 + 1500);

        Assert.Equal(ControlOutcome.ModeSwitchFailed, result.Outcome);
        Assert.Equal(new[] { SessionActionKind.ResumeAudio }, Kinds(result));
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
        Assert.Null(state.PendingSwitch);
    }

    [Fact]
    public void ModeChanged_Timeout_SendsByeWithReasonAndStopsAudio()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000); // deadline T0+3000

        Assert.NotEqual(ControlOutcome.ModeSwitchTimeout, state.Tick(T0 + 2999).Outcome);
        Assert.False(state.IsEnded);
        Assert.NotNull(state.PendingSwitch);

        ControlTurnResult timeout = state.Tick(T0 + 3000);

        Assert.Equal(ControlOutcome.ModeSwitchTimeout, timeout.Outcome);
        Assert.True(timeout.SessionEnded);
        Assert.True(timeout.IsError);
        Assert.Equal(
            new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport },
            Kinds(timeout));
        ByeMessage bye = Assert.IsType<ByeMessage>(timeout.Actions[0].Message);
        Assert.Equal("modeSwitchTimeout", bye.Reason);
        Assert.Equal("{\"type\":\"bye\",\"reason\":\"modeSwitchTimeout\"}", ControlMessageCodec.Serialize(bye));
        Assert.True(state.IsEnded);
        Assert.Null(state.PendingSwitch);
        Assert.Contains("timed out", timeout.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2000", timeout.UserMessage);
    }

    [Fact]
    public void ModeChanged_ArrivingAtOrAfterDeadline_BecomesTimeoutNotSuccess()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        ControlTurnResult late = state.HandleInbound(ControlMessageCodec.BuildModeChangedOk("req-1", AudioMode.Music), T0 + 3000);

        Assert.Equal(ControlOutcome.ModeSwitchTimeout, late.Outcome);
        Assert.True(late.SessionEnded);
        Assert.Equal(
            new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport },
            Kinds(late));
        Assert.IsType<ByeMessage>(late.Actions[0].Message);
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
        Assert.True(state.IsEnded);
        Assert.Null(state.PendingSwitch);

        // One microsecond before the deadline is accepted.
        SenderControlState justInTime = Handshaken(AudioMode.Balanced);
        justInTime.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);
        ControlTurnResult ok = justInTime.HandleInbound(ControlMessageCodec.BuildModeChangedOk("req-1", AudioMode.Music), T0 + 2999);
        Assert.Equal(ControlOutcome.ModeSwitchSucceeded, ok.Outcome);
        Assert.Equal(AudioMode.Music, justInTime.CurrentMode);
    }

    [Fact]
    public void ModeChanged_WithoutPendingSwitch_IsProtocolError()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);

        ControlTurnResult result = state.HandleInbound(ControlMessageCodec.BuildModeChangedOk("unknown", AudioMode.Music), T0 + 1000);

        Assert.Equal(ControlOutcome.ProtocolError, result.Outcome);
        Assert.True(result.IsError);
        Assert.True(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        ErrorMessage error = Assert.IsType<ErrorMessage>(result.Actions[0].Message);
        Assert.Equal(ProtocolErrorCodes.BadMessage, error.Code);
        Assert.Contains("modeChanged", error.Message);
        Assert.True(state.IsEnded);
    }

    [Fact]
    public void ModeChanged_WithMismatchedRequestId_IsProtocolError()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        ControlTurnResult result = state.HandleInbound(ControlMessageCodec.BuildModeChangedOk("req-other", AudioMode.Music), T0 + 1500);

        Assert.Equal(ControlOutcome.ProtocolError, result.Outcome);
        Assert.True(state.IsEnded);
        ErrorMessage error = Assert.IsType<ErrorMessage>(result.Actions[0].Message);
        Assert.Equal(ProtocolErrorCodes.BadMessage, error.Code);
        Assert.Contains("requestId", error.Message);
        Assert.Null(state.PendingSwitch);
    }

    [Fact]
    public void SimultaneousSwitchRace_BothRejectAndBothStayOnOldMode()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);

        // PC asks for music, Android asks for low at the same time.
        ControlTurnResult pcBegin = state.RequestModeSwitch(AudioMode.Music, "pc-req", T0 + 1000);
        Assert.Equal(ControlOutcome.ModeSwitchStarted, pcBegin.Outcome);

        ControlTurnResult androidRejected = state.HandleInbound(new SetModeMessage("android-req", "low"), T0 + 1050);
        Assert.Equal(ControlOutcome.PeerModeSwitchRejectedInProgress, androidRejected.Outcome);
        ModeChangedMessage busyReply = Assert.IsType<ModeChangedMessage>(androidRejected.Actions[0].Message);
        Assert.Equal(ModeSwitchErrorCodes.SwitchInProgress, busyReply.Error);
        Assert.Equal(AudioMode.Balanced, busyReply.Mode);

        // Android rejects the PC's request with switchInProgress; both remain Balanced.
        ControlTurnResult pcRejected = state.HandleInbound(
            ControlMessageCodec.BuildModeChangedRejected("pc-req", AudioMode.Balanced, ModeSwitchErrorCodes.SwitchInProgress),
            T0 + 1100);

        Assert.Equal(ControlOutcome.ModeSwitchFailed, pcRejected.Outcome);
        Assert.Equal(new[] { SessionActionKind.ResumeAudio }, Kinds(pcRejected));
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
        Assert.Null(state.PendingSwitch);
        Assert.False(state.IsEnded);
        Assert.Equal(AudioMode.Balanced, state.CurrentMode);
    }

    [Fact]
    public void HeartbeatsContinueWhileSwitchPending()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        ControlTurnResult tick = state.Tick(T0 + 1005); // 1000 ms after handshake ack at T0+5

        Assert.Equal(ControlOutcome.HeartbeatScheduled, tick.Outcome);
        Assert.Equal(new[] { SessionActionKind.SendControl }, Kinds(tick));
        HeartbeatMessage heartbeat = Assert.IsType<HeartbeatMessage>(tick.Actions[0].Message);
        Assert.Equal(1, heartbeat.Seq);
        Assert.NotNull(state.PendingSwitch);
        Assert.False(state.IsEnded);
    }

    [Fact]
    public void IdleTimeoutTakesPrecedenceOverStalePendingSwitch()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        // Last valid inbound was at T0+5; start a switch late at T0+4000.
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 4000); // deadline T0+6000

        ControlTurnResult result = state.Tick(T0 + 5005); // idle 5000 ms elapsed

        Assert.Equal(ControlOutcome.IdleTimeout, result.Outcome);
        Assert.Equal(new[] { SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        Assert.True(state.IsEnded);
        Assert.Null(state.PendingSwitch);
    }

    // ---- Peer bye / error and streaming protocol errors -------------------

    [Fact]
    public void PeerBye_StopsAudioAndClosesWithoutReply()
    {
        SenderControlState state = Handshaken(AudioMode.Low);

        ControlTurnResult result = state.HandleInbound(ControlMessageCodec.BuildBye("userStopped"), T0 + 1000);

        Assert.Equal(ControlOutcome.PeerBye, result.Outcome);
        Assert.False(result.IsError);
        Assert.True(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        Assert.True(state.IsEnded);
        Assert.Contains("Receiver disconnected", result.UserMessage);
        Assert.Contains("userStopped", result.UserMessage);

        ControlTurnResult noReason = Handshaken().HandleInbound(ControlMessageCodec.BuildBye(), T0 + 1000);
        Assert.Equal("Receiver disconnected.", noReason.UserMessage);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("unsupportedVersion")]
    [InlineData("invalidMode")]
    [InlineData("switchInProgress")]
    [InlineData("timeout")]
    [InlineData("badJson")]
    [InlineData("badMessage")]
    [InlineData("internalError")]
    public void PeerError_WhileStreaming_StopsAndClosesWithReadableMessage(string code)
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        var error = new ErrorMessage(code, "receiver detail", null);

        ControlTurnResult result = state.HandleInbound(error, T0 + 1000);

        Assert.Equal(ControlOutcome.PeerError, result.Outcome);
        Assert.True(result.IsError);
        Assert.True(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        Assert.True(state.IsEnded);
        Assert.Contains("receiver detail", result.UserMessage);
    }

    [Fact]
    public void DuplicateHelloAckOrHelloWhileStreaming_IsProtocolError()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        ControlTurnResult duplicateAck = state.HandleInbound(AckFor(state, AudioMode.Balanced), T0 + 1000);
        Assert.Equal(ControlOutcome.ProtocolError, duplicateAck.Outcome);
        Assert.Equal(ProtocolErrorCodes.BadMessage, Assert.IsType<ErrorMessage>(duplicateAck.Actions[0].Message).Code);

        SenderControlState other = Handshaken(AudioMode.Balanced);
        ControlTurnResult hello = other.HandleInbound(ControlMessageCodec.BuildHello("pc-x", "PC", 1, AudioMode.Low), T0 + 1000);
        Assert.Equal(ControlOutcome.ProtocolError, hello.Outcome);
        Assert.Equal(ProtocolErrorCodes.BadMessage, Assert.IsType<ErrorMessage>(hello.Actions[0].Message).Code);
    }

    // ---- User disconnect / protocol violations ----------------------------

    [Fact]
    public void EndByUser_WhileStreaming_SendsByeStopsAndCloses()
    {
        SenderControlState state = Handshaken(AudioMode.Music);

        ControlTurnResult result = state.EndByUser("userStopped", T0 + 1000);

        Assert.Equal(ControlOutcome.UserDisconnect, result.Outcome);
        Assert.False(result.IsError);
        Assert.True(result.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        ByeMessage bye = Assert.IsType<ByeMessage>(result.Actions[0].Message);
        Assert.Equal("userStopped", bye.Reason);
        Assert.Equal("{\"type\":\"bye\",\"reason\":\"userStopped\"}", ControlMessageCodec.Serialize(bye));
        Assert.True(state.IsEnded);
        Assert.Equal("Disconnected.", result.UserMessage);

        // Idempotent: nothing more is emitted after the session ended.
        Assert.Empty(state.EndByUser("userStopped", T0 + 2000).Actions);
    }

    [Fact]
    public void EndByUser_WhileHandshaking_AlsoSendsByeAndCloses()
    {
        SenderControlState state = NewState();
        state.MarkHelloSent(T0);

        ControlTurnResult result = state.EndByUser("shutdown", T0 + 100);

        Assert.Equal(ControlOutcome.UserDisconnect, result.Outcome);
        Assert.Equal(new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        Assert.Equal("shutdown", Assert.IsType<ByeMessage>(result.Actions[0].Message).Reason);
        Assert.True(state.IsEnded);
    }

    [Fact]
    public void EndByUser_WithInvalidReason_OmitsReason()
    {
        SenderControlState state = Handshaken();
        ControlTurnResult tooLong = state.EndByUser(new string('r', 65), T0 + 1000);
        ByeMessage bye = Assert.IsType<ByeMessage>(tooLong.Actions[0].Message);
        Assert.Null(bye.Reason);
        Assert.Equal("{\"type\":\"bye\"}", ControlMessageCodec.Serialize(bye));
    }

    [Fact]
    public void EndByUser_DuringPendingSwitch_ClearsPendingAndCloses()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        state.RequestModeSwitch(AudioMode.Music, "req-1", T0 + 1000);

        ControlTurnResult result = state.EndByUser("userStopped", T0 + 1200);

        Assert.Equal(ControlOutcome.UserDisconnect, result.Outcome);
        Assert.Null(state.PendingSwitch);
        Assert.True(state.IsEnded);
        Assert.Contains(result.Actions, a => a.Kind == SessionActionKind.CloseTransport);
    }

    [Fact]
    public void HandleProtocolViolation_SendsErrorAndCloses()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);

        ControlTurnResult badJson = state.HandleProtocolViolation(ProtocolErrorCodes.BadJson, "invalid JSON (line 1, position 3)", T0 + 1000);

        Assert.Equal(ControlOutcome.ProtocolError, badJson.Outcome);
        Assert.True(badJson.IsError);
        Assert.True(badJson.SessionEnded);
        Assert.Equal(new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(badJson));
        ErrorMessage error = Assert.IsType<ErrorMessage>(badJson.Actions[0].Message);
        Assert.Equal(ProtocolErrorCodes.BadJson, error.Code);
        Assert.Equal("invalid JSON (line 1, position 3)", error.Message);
        Assert.True(state.IsEnded);
        Assert.Contains("invalid JSON", badJson.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(state.HandleProtocolViolation(ProtocolErrorCodes.BadJson, "again", T0 + 1100).Actions);
    }

    [Fact]
    public void HandleProtocolViolation_BadMessageAndLongDetails()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        string longDetail = new('x', 400);

        ControlTurnResult result = state.HandleProtocolViolation(ProtocolErrorCodes.BadMessage, longDetail, T0 + 1000);

        ErrorMessage error = Assert.IsType<ErrorMessage>(result.Actions[0].Message);
        Assert.Equal(ProtocolErrorCodes.BadMessage, error.Code);
        Assert.Equal(200, error.Message.Length);
        Assert.EndsWith("...", error.Message);
        Assert.Contains("invalid control message", result.UserMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HandleProtocolViolation_UnknownErrorCode_IsCoercedToBadMessage()
    {
        SenderControlState state = Handshaken(AudioMode.Balanced);
        ControlTurnResult result = state.HandleProtocolViolation("notACode", "detail", T0 + 1000);
        ErrorMessage error = Assert.IsType<ErrorMessage>(result.Actions[0].Message);
        Assert.Equal(ProtocolErrorCodes.BadMessage, error.Code);
    }

    [Fact]
    public void HandleProtocolViolation_DuringHandshake_ClosesConnection()
    {
        SenderControlState state = NewState();
        state.MarkHelloSent(T0);

        ControlTurnResult result = state.HandleProtocolViolation(ProtocolErrorCodes.BadJson, "bad line", T0 + 50);

        Assert.Equal(ControlOutcome.ProtocolError, result.Outcome);
        Assert.Equal(new[] { SessionActionKind.SendControl, SessionActionKind.StopAudio, SessionActionKind.CloseTransport }, Kinds(result));
        Assert.True(state.IsEnded);
        Assert.False(state.HandshakeCompleted);
    }

    [Fact]
    public void AfterEnded_AllSubsequentOperationsAreNoOps()
    {
        SenderControlState state = Handshaken();
        state.HandleInbound(ControlMessageCodec.BuildBye("done"), T0 + 1000);
        Assert.True(state.IsEnded);

        Assert.Empty(state.HandleInbound(ControlMessageCodec.BuildHeartbeat(1, T0), T0 + 2000).Actions);
        Assert.Empty(state.Tick(T0 + 2000).Actions);
        Assert.Empty(state.EndByUser("again", T0 + 2000).Actions);
        Assert.Empty(state.RequestModeSwitch(AudioMode.Music, "req", T0 + 2000).Actions);
        Assert.Empty(state.HandleProtocolViolation(ProtocolErrorCodes.BadJson, "x", T0 + 2000).Actions);
    }

    [Fact]
    public void CustomTimeouts_AreHonored()
    {
        var state = new SenderControlState(DeviceId, DeviceName, SessionId, AudioMode.Balanced, handshakeTimeoutMs: 100, heartbeatIntervalMs: 50, idleTimeoutMs: 200, modeSwitchTimeoutMs: 80);
        state.MarkHelloSent(1000);
        Assert.Empty(state.Tick(1099).Actions);
        ControlTurnResult timeout = state.Tick(1100);
        Assert.Equal(ControlOutcome.HandshakeTimeout, timeout.Outcome);
        Assert.Contains("100 ms", timeout.UserMessage);

        var connected = new SenderControlState(DeviceId, DeviceName, SessionId, AudioMode.Balanced, handshakeTimeoutMs: 100, heartbeatIntervalMs: 50, idleTimeoutMs: 200, modeSwitchTimeoutMs: 80);
        connected.MarkHelloSent(1000);
        connected.HandleInbound(AckFor(connected, AudioMode.Balanced), 1010);
        Assert.Equal(ControlOutcome.None, connected.Tick(1059).Outcome);
        ControlTurnResult beat = connected.Tick(1060);
        Assert.Equal(ControlOutcome.HeartbeatScheduled, beat.Outcome);
        Assert.Equal(1, Assert.IsType<HeartbeatMessage>(beat.Actions[0].Message).Seq);

        connected.RequestModeSwitch(AudioMode.Music, "r", 1100);
        Assert.Equal(ControlOutcome.ModeSwitchTimeout, connected.Tick(1180).Outcome);
    }

    [Fact]
    public void Constructor_ValidatesIdentityAndSession()
    {
        Assert.Throws<ArgumentException>(() => new SenderControlState("", "PC", 1, AudioMode.Low));
        Assert.Throws<ArgumentException>(() => new SenderControlState("pc-1", "", 1, AudioMode.Low));
        Assert.Throws<ArgumentException>(() => new SenderControlState(new string('a', 65), "PC", 1, AudioMode.Low));
        Assert.Throws<ArgumentException>(() => new SenderControlState("pc-1", new string('n', 81), 1, AudioMode.Low));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SenderControlState("pc-1", "PC", 0, AudioMode.Low));
        var state = new SenderControlState("pc-1", "PC", uint.MaxValue, AudioMode.Low);
        Assert.Equal(uint.MaxValue, state.SessionId);
        Assert.Equal(AudioMode.Low, state.CurrentMode);
    }

    // ---- Helpers -----------------------------------------------------------

    private static SenderControlState NewState(
        AudioMode preferred = AudioMode.Balanced,
        long handshakeTimeout = ProtocolConstants.HandshakeTimeoutMs,
        long heartbeat = ProtocolConstants.HeartbeatIntervalMs,
        long idle = ProtocolConstants.IdleTimeoutMs,
        long switchTimeout = ProtocolConstants.ModeSwitchTimeoutMs) =>
        new(DeviceId, DeviceName, SessionId, preferred, handshakeTimeout, heartbeat, idle, switchTimeout);

    private static SenderControlState Handshaken(AudioMode mode = AudioMode.Balanced, AudioMode? preferred = null, long t0 = T0)
    {
        SenderControlState state = NewState(preferred ?? mode);
        state.MarkHelloSent(t0);
        ControlTurnResult result = state.HandleInbound(AckFor(state, mode), t0 + 5);
        Assert.Equal(ControlOutcome.HandshakeCompleted, result.Outcome);
        return state;
    }

    private static HelloAckMessage AckFor(
        SenderControlState state,
        AudioMode mode = AudioMode.Balanced,
        int udpAudioPort = ProtocolConstants.AudioUdpPort,
        int version = 1,
        uint? session = null,
        string deviceId = "android-test",
        string deviceName = "Test Tablet")
    {
        HelloAckMessage ack = ControlMessageCodec.BuildHelloAck(deviceId, deviceName, session ?? state.SessionId, mode, udpAudioPort);
        return ack with { ProtocolVersion = version };
    }

    private static SessionActionKind[] Kinds(ControlTurnResult result) => result.Actions.Select(a => a.Kind).ToArray();
}
