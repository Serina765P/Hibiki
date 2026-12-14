using System;
using System.Collections.Generic;
using LanSpeaker.Protocol;

namespace LanSpeaker.Net;

/// <summary>Unit of work produced by <see cref="SenderControlState"/> for the transport to execute in order.</summary>
public enum SessionActionKind
{
    SendControl,
    StartAudio,
    PauseAudio,
    ResumeAudio,
    SwitchModeAndPause,
    StopAudio,
    CloseTransport,
}

/// <summary>An ordered action emitted by the control state machine.</summary>
public sealed record SessionAction(SessionActionKind Kind, ControlMessage? Message = null, AudioMode Mode = default)
{
    public static SessionAction Send(ControlMessage message) => new(SessionActionKind.SendControl, message);

    public static SessionAction StartAudio(AudioMode mode) => new(SessionActionKind.StartAudio, Mode: mode);

    public static SessionAction PauseAudio() => new(SessionActionKind.PauseAudio);

    public static SessionAction ResumeAudio() => new(SessionActionKind.ResumeAudio);

    public static SessionAction SwitchModeAndPause(AudioMode mode) => new(SessionActionKind.SwitchModeAndPause, Mode: mode);

    public static SessionAction StopAudio() => new(SessionActionKind.StopAudio);

    public static SessionAction CloseTransport() => new(SessionActionKind.CloseTransport);
}

public enum ControlOutcome
{
    None,
    HeartbeatScheduled,
    HandshakeCompleted,
    HandshakeIgnored,
    HandshakeRejected,
    HandshakeTimeout,
    PeerBye,
    PeerError,
    PeerHeartbeat,
    StatsAccepted,
    StatsIgnored,
    ModeSwitchStarted,
    ModeSwitchRejected,
    ModeSwitchSucceeded,
    ModeSwitchFailed,
    ModeSwitchTimeout,
    PeerModeSwitchApplied,
    PeerModeSwitchRejectedInvalidMode,
    PeerModeSwitchRejectedInProgress,
    ProtocolError,
    IdleTimeout,
    UserDisconnect,
}

/// <summary>Result of one state-machine turn, including actions and UI-facing information.</summary>
public sealed class ControlTurnResult
{
    internal ControlTurnResult(
        IReadOnlyList<SessionAction> actions,
        ControlOutcome outcome,
        bool sessionEnded,
        bool handshakeCompleted,
        HelloAckMessage? helloAck,
        StatsMessage? acceptedStats,
        HeartbeatMessage? peerHeartbeat,
        string? userMessage,
        bool isError)
    {
        Actions = actions;
        Outcome = outcome;
        SessionEnded = sessionEnded;
        HandshakeCompleted = handshakeCompleted;
        HelloAck = helloAck;
        AcceptedStats = acceptedStats;
        PeerHeartbeat = peerHeartbeat;
        UserMessage = userMessage;
        IsError = isError;
    }

    public IReadOnlyList<SessionAction> Actions { get; }
    public ControlOutcome Outcome { get; }
    public bool SessionEnded { get; }
    public bool HandshakeCompleted { get; }
    public HelloAckMessage? HelloAck { get; }
    public StatsMessage? AcceptedStats { get; }
    public HeartbeatMessage? PeerHeartbeat { get; }
    public string? UserMessage { get; }
    public bool IsError { get; }

    internal static ControlTurnResult Empty { get; } = new(
        Array.Empty<SessionAction>(), ControlOutcome.None, false, false, null, null, null, null, false);
}

/// <summary>A PC-initiated mode switch awaiting a matching <c>modeChanged</c>.</summary>
public sealed record PendingModeSwitch(string RequestId, AudioMode TargetMode, long DeadlineMs);

/// <summary>
/// Pure control-channel state machine (§4). It owns:
///  - handshake acceptance (sessionId / protocolVersion / first valid helloAck),
///  - heartbeat generation and idle / handshake / mode-switch timeouts,
///  - PC-initiated mode switches (single pending switch),
///  - Android-initiated mode switches (as responder),
///  - protocol-error, bye and error handling.
/// All timing is supplied by the caller as Unix epoch milliseconds, so the state
/// is deterministic and fully unit-testable. Audio sequencing itself lives in
/// <see cref="LanSpeaker.Core.SendCursor"/>; this machine emits Start/Pause/Resume/
/// Switch actions in the exact order the transport must execute them.
/// </summary>
public sealed class SenderControlState
{
    private readonly object _gate = new();
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly uint _sessionId;
    private readonly AudioMode _preferredMode;
    private readonly long _handshakeTimeoutMs;
    private readonly long _heartbeatIntervalMs;
    private readonly long _idleTimeoutMs;
    private readonly long _modeSwitchTimeoutMs;

    private bool _helloSent;
    private long _handshakeStartedMs;
    private bool _handshakeCompleted;
    private bool _ended;
    private AudioMode _currentMode;
    private PendingModeSwitch? _pendingSwitch;
    private long _lastValidInboundMs;
    private long _lastHeartbeatSentMs;
    private long _lastHeartbeatSeq;
    private long _lastPeerHeartbeatMs = long.MinValue;
    private long _lastPeerHeartbeatSeq;

    public SenderControlState(
        string deviceId,
        string deviceName,
        uint sessionId,
        AudioMode preferredMode,
        long handshakeTimeoutMs = ProtocolConstants.HandshakeTimeoutMs,
        long heartbeatIntervalMs = ProtocolConstants.HeartbeatIntervalMs,
        long idleTimeoutMs = ProtocolConstants.IdleTimeoutMs,
        long modeSwitchTimeoutMs = ProtocolConstants.ModeSwitchTimeoutMs)
    {
        if (string.IsNullOrEmpty(deviceId) || deviceId.Length > ProtocolConstants.DeviceIdMaxLength)
        {
            throw new ArgumentException("deviceId must be 1..64 characters.", nameof(deviceId));
        }

        if (string.IsNullOrEmpty(deviceName) || deviceName.Length > ProtocolConstants.DeviceNameMaxLength)
        {
            throw new ArgumentException("deviceName must be 1..80 characters.", nameof(deviceName));
        }

        if (sessionId < ProtocolConstants.SessionIdMin)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionId), sessionId, "sessionId must be non-zero.");
        }

        _deviceId = deviceId;
        _deviceName = deviceName;
        _sessionId = sessionId;
        _preferredMode = preferredMode;
        _currentMode = preferredMode;
        _handshakeTimeoutMs = handshakeTimeoutMs;
        _heartbeatIntervalMs = heartbeatIntervalMs;
        _idleTimeoutMs = idleTimeoutMs;
        _modeSwitchTimeoutMs = modeSwitchTimeoutMs;
    }

    public string DeviceId => _deviceId;
    public string DeviceName => _deviceName;
    public uint SessionId => _sessionId;
    public AudioMode PreferredMode => _preferredMode;

    public AudioMode CurrentMode
    {
        get
        {
            lock (_gate)
            {
                return _currentMode;
            }
        }
    }

    public bool HandshakeCompleted
    {
        get
        {
            lock (_gate)
            {
                return _handshakeCompleted;
            }
        }
    }

    public bool IsEnded
    {
        get
        {
            lock (_gate)
            {
                return _ended;
            }
        }
    }

    public PendingModeSwitch? PendingSwitch
    {
        get
        {
            lock (_gate)
            {
                return _pendingSwitch;
            }
        }
    }

    public bool HasPendingSwitch
    {
        get
        {
            lock (_gate)
            {
                return _pendingSwitch is not null;
            }
        }
    }

    public long LastValidInboundMs
    {
        get
        {
            lock (_gate)
            {
                return _lastValidInboundMs;
            }
        }
    }

    public long LastHeartbeatSeq
    {
        get
        {
            lock (_gate)
            {
                return _lastHeartbeatSeq;
            }
        }
    }

    public long LastPeerHeartbeatMs
    {
        get
        {
            lock (_gate)
            {
                return _lastPeerHeartbeatMs;
            }
        }
    }

    public long LastPeerHeartbeatSeq
    {
        get
        {
            lock (_gate)
            {
                return _lastPeerHeartbeatSeq;
            }
        }
    }

    /// <summary>The hello message this state will send (and whose line the tests compare with the vector).</summary>
    public HelloMessage BuildHello() => ControlMessageCodec.BuildHello(_deviceId, _deviceName, _sessionId, _preferredMode);

    /// <summary>Starts the 3 s handshake timer; call immediately before/after writing hello.</summary>
    public void MarkHelloSent(long nowMs)
    {
        lock (_gate)
        {
            _helloSent = true;
            _handshakeStartedMs = nowMs;
        }
    }

    // ---- Inbound messages -------------------------------------------------

    public ControlTurnResult HandleInbound(ControlMessage message, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_gate)
        {
            if (_ended)
            {
                return ControlTurnResult.Empty;
            }

            return _handshakeCompleted ? HandleStreamingLocked(message, nowMs) : HandleHandshakeLocked(message, nowMs);
        }
    }

    private ControlTurnResult HandleHandshakeLocked(ControlMessage message, long nowMs)
    {
        switch (message)
        {
            case ErrorMessage error:
                return EndWithPeerErrorLocked(error, "during handshake");
            case HelloAckMessage ack:
                return HandleHelloAckLocked(ack, nowMs);
            default:
                return ProtocolErrorLocked(
                    ProtocolErrorCodes.BadMessage,
                    $"unexpected '{message.Type}' message before helloAck",
                    $"Protocol error: unexpected '{message.Type}' message during handshake. Disconnected.");
        }
    }

    private ControlTurnResult HandleHelloAckLocked(HelloAckMessage ack, long nowMs)
    {
        if (ack.SessionId != _sessionId)
        {
            // Not our session's acknowledgement: ignore and keep waiting for the
            // matching helloAck within the handshake timeout.
            return new Turn().SetOutcome(ControlOutcome.HandshakeIgnored).Build();
        }

        if (ack.ProtocolVersion != ProtocolConstants.ProtocolVersion)
        {
            _ended = true;
            _pendingSwitch = null;
            var turn = new Turn();
            turn.Send(ControlMessageCodec.BuildError(
                ProtocolErrorCodes.UnsupportedVersion,
                ControlMessageCodec.NormalizeErrorText($"Expected protocol version 1, receiver answered with {ack.ProtocolVersion}.")));
            turn.Add(SessionAction.StopAudio());
            turn.Add(SessionAction.CloseTransport());
            turn.End();
            turn.SetOutcome(ControlOutcome.HandshakeRejected);
            turn.SetUserMessage(
                $"Handshake failed: receiver uses protocol version {ack.ProtocolVersion}, but this app speaks protocol v1.",
                isError: true);
            return turn.Build();
        }

        _handshakeCompleted = true;
        _currentMode = ack.Mode;
        _lastValidInboundMs = nowMs;
        _lastHeartbeatSentMs = nowMs;
        _lastHeartbeatSeq = 0;
        _pendingSwitch = null;
        _lastPeerHeartbeatMs = long.MinValue;
        _lastPeerHeartbeatSeq = 0;

        var success = new Turn();
        success.Add(SessionAction.StartAudio(ack.Mode));
        success.SetOutcome(ControlOutcome.HandshakeCompleted);
        success.SetHandshake(ack);
        success.SetUserMessage(
            $"Connected to {ack.DeviceName} ({ack.DeviceId}); initial mode {ModeSpecs.NameOf(ack.Mode)}.",
            isError: false);
        return success.Build();
    }

    private ControlTurnResult HandleStreamingLocked(ControlMessage message, long nowMs)
    {
        // Any valid control line refreshes the 5 s idle timer (§4.1).
        _lastValidInboundMs = nowMs;

        switch (message)
        {
            case ErrorMessage error:
                return EndWithPeerErrorLocked(error, "while streaming");
            case ByeMessage bye:
                return HandlePeerByeLocked(bye);
            case HeartbeatMessage heartbeat:
                _lastPeerHeartbeatMs = nowMs;
                _lastPeerHeartbeatSeq = heartbeat.Seq;
                return new Turn().SetOutcome(ControlOutcome.PeerHeartbeat).SetPeerHeartbeat(heartbeat).Build();
            case StatsMessage stats:
                return HandleStatsLocked(stats);
            case SetModeMessage setMode:
                return HandlePeerSetModeLocked(setMode);
            case ModeChangedMessage modeChanged:
                return HandleModeChangedLocked(modeChanged, nowMs);
            case HelloMessage:
                return ProtocolErrorLocked(
                    ProtocolErrorCodes.BadMessage,
                    "unexpected 'hello' after handshake",
                    "Protocol error: receiver sent 'hello' after the handshake was complete. Disconnected.");
            case HelloAckMessage:
                return ProtocolErrorLocked(
                    ProtocolErrorCodes.BadMessage,
                    "unexpected duplicate 'helloAck'",
                    "Protocol error: receiver sent a duplicate 'helloAck'. Disconnected.");
            default:
                return ProtocolErrorLocked(
                    ProtocolErrorCodes.BadMessage,
                    $"unexpected message type '{message.Type}'",
                    $"Protocol error: unexpected '{message.Type}' message. Disconnected.");
        }
    }

    private ControlTurnResult HandlePeerByeLocked(ByeMessage bye)
    {
        _ended = true;
        _pendingSwitch = null;
        var turn = new Turn();
        turn.Add(SessionAction.StopAudio());
        turn.Add(SessionAction.CloseTransport());
        turn.End();
        turn.SetOutcome(ControlOutcome.PeerBye);
        string suffix = string.IsNullOrEmpty(bye.Reason) ? string.Empty : $" (reason: {bye.Reason})";
        turn.SetUserMessage($"Receiver disconnected{suffix}.", isError: false);
        return turn.Build();
    }

    private ControlTurnResult EndWithPeerErrorLocked(ErrorMessage error, string phase)
    {
        _ended = true;
        _pendingSwitch = null;
        var turn = new Turn();
        turn.Add(SessionAction.StopAudio());
        turn.Add(SessionAction.CloseTransport());
        turn.End();
        turn.SetOutcome(ControlOutcome.PeerError);
        turn.SetUserMessage(DescribePeerError(error, phase), isError: true);
        return turn.Build();
    }

    private ControlTurnResult HandleStatsLocked(StatsMessage stats)
    {
        if (stats.Mode != _currentMode)
        {
            // Stale stats from a previous mode (or a switch in flight): tolerate and
            // ignore, but the valid line still refreshed the idle timer.
            return new Turn().SetOutcome(ControlOutcome.StatsIgnored).Build();
        }

        return new Turn().SetOutcome(ControlOutcome.StatsAccepted).SetStats(stats).Build();
    }

    private ControlTurnResult HandlePeerSetModeLocked(SetModeMessage setMode)
    {
        if (!ModeSpecs.TryParseName(setMode.Mode, out AudioMode requested))
        {
            var rejected = new Turn();
            rejected.Send(ControlMessageCodec.BuildModeChangedRejected(setMode.RequestId, _currentMode, ModeSwitchErrorCodes.InvalidMode));
            rejected.SetOutcome(ControlOutcome.PeerModeSwitchRejectedInvalidMode);
            rejected.SetUserMessage(
                $"Rejected receiver mode request '{Truncate(setMode.Mode, 32)}' (invalid mode); keeping {ModeSpecs.NameOf(_currentMode)}.",
                isError: false);
            return rejected.Build();
        }

        if (_pendingSwitch is not null)
        {
            // Simultaneous switch: PC already has a pending setMode of its own. Reject
            // the receiver's request and keep waiting for our own response; the
            // receiver is expected to reject ours too, so both stay on the old mode.
            var busy = new Turn();
            busy.Send(ControlMessageCodec.BuildModeChangedRejected(setMode.RequestId, _currentMode, ModeSwitchErrorCodes.SwitchInProgress));
            busy.SetOutcome(ControlOutcome.PeerModeSwitchRejectedInProgress);
            busy.SetUserMessage(
                $"Rejected receiver mode request ({ModeSpecs.NameOf(requested)}): a mode switch is already in progress.",
                isError: false);
            return busy.Build();
        }

        AudioMode previous = _currentMode;
        _currentMode = requested;

        // Stop the old cadence first, apply the new mode/sequence/ring/stats, reply
        // modeChanged(ok:true), then resume sending with the new format (§4.3).
        var applied = new Turn();
        applied.Add(SessionAction.SwitchModeAndPause(requested));
        applied.Send(ControlMessageCodec.BuildModeChangedOk(setMode.RequestId, requested));
        applied.Add(SessionAction.ResumeAudio());
        applied.SetOutcome(ControlOutcome.PeerModeSwitchApplied);
        applied.SetUserMessage(
            previous == requested
                ? $"Receiver re-applied mode {ModeSpecs.NameOf(requested)}; stream restarted at sequence 0."
                : $"Receiver switched mode: {ModeSpecs.NameOf(previous)} -> {ModeSpecs.NameOf(requested)}; stream restarted at sequence 0.",
            isError: false);
        return applied.Build();
    }

    private ControlTurnResult HandleModeChangedLocked(ModeChangedMessage modeChanged, long nowMs)
    {
        PendingModeSwitch? pending = _pendingSwitch;
        if (pending is null)
        {
            return ProtocolErrorLocked(
                ProtocolErrorCodes.BadMessage,
                "unexpected 'modeChanged' without a pending setMode",
                "Protocol error: receiver sent 'modeChanged' although no mode switch was pending. Disconnected.");
        }

        if (!string.Equals(modeChanged.RequestId, pending.RequestId, StringComparison.Ordinal))
        {
            return ProtocolErrorLocked(
                ProtocolErrorCodes.BadMessage,
                "modeChanged requestId does not match the pending setMode",
                "Protocol error: receiver answered a different mode-switch requestId. Disconnected.");
        }

        if (nowMs >= pending.DeadlineMs)
        {
            // The response arrived after the 2 s budget: treat it as a timeout rather
            // than accepting a stale answer.
            return ModeSwitchTimeoutLocked(pending, nowMs);
        }

        _lastValidInboundMs = nowMs;
        _pendingSwitch = null;

        if (modeChanged.Ok)
        {
            // The response's mode is authoritative: apply it so both ends agree even
            // if the receiver applied a different (valid) mode than requested.
            AudioMode appliedMode = modeChanged.Mode;
            _currentMode = appliedMode;
            var turn = new Turn();
            turn.Add(SessionAction.SwitchModeAndPause(appliedMode));
            turn.Add(SessionAction.ResumeAudio());
            turn.SetOutcome(ControlOutcome.ModeSwitchSucceeded);
            turn.SetUserMessage(
                appliedMode == pending.TargetMode
                    ? $"Mode switched to {ModeSpecs.NameOf(appliedMode)}; stream restarted at sequence 0."
                    : $"Mode switched to {ModeSpecs.NameOf(appliedMode)} (receiver applied {ModeSpecs.NameOf(appliedMode)} instead of {ModeSpecs.NameOf(pending.TargetMode)}); stream restarted at sequence 0.",
                isError: false);
            return turn.Build();
        }

        // Rejected: keep the old mode and continue the old sequence without resetting
        // the retransmission ring or statistics. The response's mode may reflect a
        // receiver that had pre-applied a different mode; we deliberately keep ours.
        var failed = new Turn();
        failed.Add(SessionAction.ResumeAudio());
        failed.SetOutcome(ControlOutcome.ModeSwitchFailed);
        failed.SetUserMessage(
            $"Receiver rejected the switch to {ModeSpecs.NameOf(pending.TargetMode)} (error: {modeChanged.Error}); staying in {ModeSpecs.NameOf(_currentMode)}.",
            isError: true);
        return failed.Build();
    }

    private ControlTurnResult ModeSwitchTimeoutLocked(PendingModeSwitch pending, long nowMs)
    {
        _pendingSwitch = null;
        _ended = true;
        var turn = new Turn();
        turn.Send(ControlMessageCodec.BuildBye("modeSwitchTimeout"));
        turn.Add(SessionAction.StopAudio());
        turn.Add(SessionAction.CloseTransport());
        turn.End();
        turn.SetOutcome(ControlOutcome.ModeSwitchTimeout);
        turn.SetUserMessage(
            $"Mode switch to {ModeSpecs.NameOf(pending.TargetMode)} timed out after {_modeSwitchTimeoutMs} ms; disconnected.",
            isError: true);
        return turn.Build();
    }

    private ControlTurnResult ProtocolErrorLocked(string errorCode, string detail, string userMessage)
    {
        _ended = true;
        _pendingSwitch = null;
        var turn = new Turn();
        turn.Send(ControlMessageCodec.BuildError(errorCode, ControlMessageCodec.NormalizeErrorText(detail)));
        turn.Add(SessionAction.StopAudio());
        turn.Add(SessionAction.CloseTransport());
        turn.End();
        turn.SetOutcome(ControlOutcome.ProtocolError);
        turn.SetUserMessage(userMessage, isError: true);
        return turn.Build();
    }

    // ---- Local-initiated operations --------------------------------------

    /// <summary>
    /// Starts a PC-initiated hot switch. Only one request may be pending; requesting
    /// the current mode is a no-op. Emits PauseAudio then setMode, in that order.
    /// </summary>
    public ControlTurnResult RequestModeSwitch(AudioMode target, string requestId, long nowMs)
    {
        if (string.IsNullOrEmpty(requestId) || requestId.Length > ProtocolConstants.RequestIdMaxLength)
        {
            throw new ArgumentException("requestId must be 1..64 characters.", nameof(requestId));
        }

        if (!Enum.IsDefined(target))
        {
            throw new ArgumentOutOfRangeException(nameof(target), target, "Unknown audio mode.");
        }

        lock (_gate)
        {
            if (_ended || !_handshakeCompleted)
            {
                var rejected = new Turn();
                rejected.SetOutcome(ControlOutcome.ModeSwitchRejected);
                rejected.SetUserMessage("Not connected; cannot switch mode.", isError: false);
                return rejected.Build();
            }

            if (_pendingSwitch is not null)
            {
                var busy = new Turn();
                busy.SetOutcome(ControlOutcome.ModeSwitchRejected);
                busy.SetUserMessage(
                    $"A mode switch to {ModeSpecs.NameOf(_pendingSwitch.TargetMode)} is already in progress.",
                    isError: false);
                return busy.Build();
            }

            if (target == _currentMode)
            {
                var same = new Turn();
                same.SetOutcome(ControlOutcome.ModeSwitchRejected);
                same.SetUserMessage($"Already using {ModeSpecs.NameOf(target)} mode.", isError: false);
                return same.Build();
            }

            _pendingSwitch = new PendingModeSwitch(requestId, target, nowMs + _modeSwitchTimeoutMs);
            var turn = new Turn();
            turn.Add(SessionAction.PauseAudio());
            turn.Send(ControlMessageCodec.BuildSetMode(requestId, target));
            turn.SetOutcome(ControlOutcome.ModeSwitchStarted);
            turn.SetUserMessage($"Switching mode to {ModeSpecs.NameOf(target)}...", isError: false);
            return turn.Build();
        }
    }

    /// <summary>
    /// User-initiated disconnect: sends bye when the transport is still open, stops
    /// audio and asks the transport to close. Works during handshake as well.
    /// </summary>
    public ControlTurnResult EndByUser(string? reason, long nowMs)
    {
        lock (_gate)
        {
            if (_ended)
            {
                return ControlTurnResult.Empty;
            }

            _ended = true;
            _pendingSwitch = null;
            string? safeReason = reason is { Length: >= 1 and <= ProtocolConstants.ByeReasonMaxLength } ? reason : null;
            var turn = new Turn();
            turn.Send(ControlMessageCodec.BuildBye(safeReason));
            turn.Add(SessionAction.StopAudio());
            turn.Add(SessionAction.CloseTransport());
            turn.End();
            turn.SetOutcome(ControlOutcome.UserDisconnect);
            turn.SetUserMessage("Disconnected.", isError: false);
            return turn.Build();
        }
    }

    /// <summary>
    /// Called by the transport when an inbound line could not be parsed or violated
    /// the framing rules. Sends the matching error (badJson / badMessage), stops
    /// audio and closes the connection.
    /// </summary>
    public ControlTurnResult HandleProtocolViolation(string errorCode, string detail, long nowMs)
    {
        lock (_gate)
        {
            if (_ended)
            {
                return ControlTurnResult.Empty;
            }

            string code = errorCode is ProtocolErrorCodes.BadJson or ProtocolErrorCodes.BadMessage
                ? errorCode
                : ProtocolErrorCodes.BadMessage;
            string detailText = ControlMessageCodec.NormalizeErrorText(detail);
            string userMessage = code == ProtocolErrorCodes.BadJson
                ? $"Protocol error: receiver sent invalid JSON ({detailText}). Disconnected."
                : $"Protocol error: receiver sent an invalid control message ({detailText}). Disconnected.";

            if (_handshakeCompleted)
            {
                _lastValidInboundMs = nowMs;
            }

            return ProtocolErrorLocked(code, detailText, userMessage);
        }
    }

    // ---- Time-driven operations -------------------------------------------

    /// <summary>
    /// Must be called periodically (the transport ticks every ~20 ms). Emits
    /// heartbeats every 1000 ms after the handshake and enforces the handshake,
    /// idle and mode-switch timeouts.
    /// </summary>
    public ControlTurnResult Tick(long nowMs)
    {
        lock (_gate)
        {
            if (_ended)
            {
                return ControlTurnResult.Empty;
            }

            if (!_handshakeCompleted)
            {
                if (!_helloSent || nowMs - _handshakeStartedMs < _handshakeTimeoutMs)
                {
                    return ControlTurnResult.Empty;
                }

                // Handshake timeout: close without sending bye (session never existed).
                _ended = true;
                var timeout = new Turn();
                timeout.Add(SessionAction.StopAudio());
                timeout.Add(SessionAction.CloseTransport());
                timeout.End();
                timeout.SetOutcome(ControlOutcome.HandshakeTimeout);
                timeout.SetUserMessage(
                    $"Handshake timed out: no valid helloAck within {_handshakeTimeoutMs} ms. Disconnected.",
                    isError: true);
                return timeout.Build();
            }

            // 1) 5 s control-channel idle timeout.
            if (nowMs - _lastValidInboundMs >= _idleTimeoutMs)
            {
                _ended = true;
                _pendingSwitch = null;
                var idle = new Turn();
                idle.Add(SessionAction.StopAudio());
                idle.Add(SessionAction.CloseTransport());
                idle.End();
                idle.SetOutcome(ControlOutcome.IdleTimeout);
                idle.SetUserMessage(
                    $"Control connection timed out: no valid message from the receiver for {_idleTimeoutMs} ms. Disconnected.",
                    isError: true);
                return idle.Build();
            }

            // 2) 2 s mode-switch response timeout.
            if (_pendingSwitch is { } pending && nowMs >= pending.DeadlineMs)
            {
                return ModeSwitchTimeoutLocked(pending, nowMs);
            }

            // 3) Heartbeat every 1000 ms after the handshake.
            if (nowMs - _lastHeartbeatSentMs >= _heartbeatIntervalMs)
            {
                long seq = _lastHeartbeatSeq + 1;
                _lastHeartbeatSeq = seq;
                _lastHeartbeatSentMs = nowMs;
                var beat = new Turn();
                beat.Send(ControlMessageCodec.BuildHeartbeat(seq, nowMs));
                beat.SetOutcome(ControlOutcome.HeartbeatScheduled);
                return beat.Build();
            }

            return ControlTurnResult.Empty;
        }
    }

    // ---- Helpers ----------------------------------------------------------

    /// <summary>Maps an inbound <c>error</c> message to a readable UI string.</summary>
    public static string DescribePeerError(ErrorMessage error, string phase = "while streaming")
    {
        string detail = string.IsNullOrWhiteSpace(error.Message) ? "no details supplied" : Truncate(error.Message.Trim(), 200);
        return error.Code switch
        {
            ProtocolErrorCodes.Busy => $"Receiver is busy: another sender is already connected. {detail}",
            ProtocolErrorCodes.UnsupportedVersion => $"Protocol version mismatch: the receiver does not support protocol v1. {detail}",
            ProtocolErrorCodes.InvalidMode => $"Receiver rejected the mode as invalid. {detail}",
            ProtocolErrorCodes.SwitchInProgress => $"Receiver reported a mode switch already in progress. {detail}",
            ProtocolErrorCodes.Timeout => $"Receiver timed out waiting for the sender ({phase}). {detail}",
            ProtocolErrorCodes.BadJson => $"Receiver reported malformed JSON. {detail}",
            ProtocolErrorCodes.BadMessage => $"Receiver reported a protocol error. {detail}",
            ProtocolErrorCodes.InternalError => $"Receiver reported an internal error. {detail}",
            _ => $"Receiver reported error '{error.Code}': {detail}",
        };
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value.Substring(0, maxLength - 1) + "…";
    }

    /// <summary>Mutable builder used exclusively inside the state lock.</summary>
    private sealed class Turn
    {
        private readonly List<SessionAction> _actions = new();
        private ControlOutcome _outcome;
        private bool _sessionEnded;
        private bool _handshakeCompleted;
        private HelloAckMessage? _helloAck;
        private StatsMessage? _stats;
        private HeartbeatMessage? _peerHeartbeat;
        private string? _userMessage;
        private bool _isError;

        public void Add(SessionAction action) => _actions.Add(action);

        public void Send(ControlMessage message) => _actions.Add(SessionAction.Send(message));

        public void End() => _sessionEnded = true;

        public Turn SetOutcome(ControlOutcome outcome)
        {
            _outcome = outcome;
            return this;
        }

        public Turn SetHandshake(HelloAckMessage ack)
        {
            _handshakeCompleted = true;
            _helloAck = ack;
            return this;
        }

        public Turn SetStats(StatsMessage stats)
        {
            _stats = stats;
            return this;
        }

        public Turn SetPeerHeartbeat(HeartbeatMessage heartbeat)
        {
            _peerHeartbeat = heartbeat;
            return this;
        }

        public Turn SetUserMessage(string message, bool isError)
        {
            _userMessage = message;
            _isError = isError;
            return this;
        }

        public ControlTurnResult Build() => new(
            _actions.Count == 0 ? Array.Empty<SessionAction>() : _actions.ToArray(),
            _outcome,
            _sessionEnded,
            _handshakeCompleted,
            _helloAck,
            _stats,
            _peerHeartbeat,
            _userMessage,
            _isError);
    }
}
