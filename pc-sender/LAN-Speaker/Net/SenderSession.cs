using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LanSpeaker.Audio;
using LanSpeaker.Core;
using LanSpeaker.Protocol;

namespace LanSpeaker.Net;

/// <summary>
/// Orchestrates one TCP control session at a time: TCP connect (3 s), hello /
/// helloAck handshake (3 s), NDJSON receive loop, heartbeat/timeout tick loop,
/// mode-switch turns, and audio engine start/pause/resume/switch/stop. All state
/// turns are serialized through a single async turn lock so incoming messages,
/// ticks, local mode requests and disconnect cannot interleave. The session can
/// be reused for repeated connect/disconnect cycles; each connection gets a fresh
/// non-zero sessionId.
/// </summary>
public sealed class SenderSession : IAsyncDisposable
{
    private readonly object _lifecycleGate = new();
    private readonly object _snapshotGate = new();
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly MonotonicClock _clock;
    private readonly AudioSendEngine _audio;
    private readonly Action<LogLevel, string> _log;
    private readonly BitrateCalculator _bitrate = new();

    private RunContext? _current;
    private Task? _runTask;
    private bool _disposed;

    private AudioMode _lastMode = AudioMode.Low;
    private AudioMode _lastPreferredMode = AudioMode.Low;
    private SessionTarget? _lastTarget;
    private string? _lastReceiverName;
    private string? _lastReceiverDeviceId;
    private string? _statusMessage;
    private bool _statusIsError;
    private ReceiverStatsSnapshot? _receiverStats;

    public SenderSession(
        string deviceId,
        string deviceName,
        AudioSampleQueue captureBuffer,
        MonotonicClock clock,
        Action<LogLevel, string> log,
        float initialGain = AudioPayloadEncoder.DefaultGain,
        bool initiallyMuted = false)
    {
        _deviceId = deviceId ?? throw new ArgumentNullException(nameof(deviceId));
        _deviceName = deviceName ?? throw new ArgumentNullException(nameof(deviceName));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _audio = new AudioSendEngine(captureBuffer, clock, log, initialGain, initiallyMuted);
    }

    public string DeviceId => _deviceId;

    public string DeviceName => _deviceName;

    public void SetGain(float gain) => _audio.SetGain(gain);

    public void SetMuted(bool muted) => _audio.SetMuted(muted);

    // ---- Connect / disconnect ---------------------------------------------

    /// <summary>
    /// Starts a connection attempt and completes when the handshake succeeds or
    /// fails (including 3 s connect/handshake timeouts and peer errors such as
    /// "busy"). The session then continues streaming until it ends or
    /// <see cref="DisconnectAsync"/> is called.
    /// </summary>
    public async Task<ConnectResult> ConnectAsync(SessionTarget target, AudioMode preferredMode, CancellationToken connectCancellation = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Enum.IsDefined(preferredMode))
        {
            return ConnectResult.Fail("Unknown audio mode.");
        }

        if (target.Address is null || target.Address.AddressFamily != AddressFamily.InterNetwork || !NetworkAddressing.IsUsableUnicastTarget(target.Address))
        {
            return ConnectResult.Fail("Invalid receiver IPv4 address.");
        }

        if (target.ControlPort < 1 || target.ControlPort > 65535 || target.AudioPort < 1 || target.AudioPort > 65535)
        {
            return ConnectResult.Fail("Invalid receiver port.");
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            Task? oldRun = null;
            lock (_lifecycleGate)
            {
                if (_disposed)
                {
                    return ConnectResult.Fail("This session has been disposed.");
                }

                if (_current is null)
                {
                    break;
                }

                if (!_current.Closed && !_current.SessionEnded)
                {
                    return ConnectResult.Fail("A connection is already active.");
                }

                oldRun = _runTask;
            }

            if (oldRun is not null)
            {
                try
                {
                    await oldRun.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The previous run is ending; its result was already reported.
                }
            }
        }

        RunContext ctx = new(target, preferredMode, GenerateSessionId());
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return ConnectResult.Fail("This session has been disposed.");
            }

            if (_current is not null)
            {
                return ConnectResult.Fail("A connection is already active.");
            }

            _current = ctx;
            _runTask = null;
        }

        lock (_snapshotGate)
        {
            _lastTarget = target;
            _lastPreferredMode = preferredMode;
            _lastMode = preferredMode;
            _lastReceiverName = target.ReceiverName;
            _lastReceiverDeviceId = target.ReceiverDeviceId;
            _receiverStats = null;
            _statusMessage = $"Connecting to {target.Address}:{target.ControlPort}...";
            _statusIsError = false;
            _bitrate.Reset();
        }

        string receiverLabel = target.ReceiverName is { Length: > 0 } ? $"{target.ReceiverName} ({target.Address})" : target.Address.ToString();
        _log(
            LogLevel.Info,
            $"Connecting to {receiverLabel}: control TCP {target.ControlPort}, audio UDP {target.AudioPort}, preferred mode {ModeSpecs.NameOf(preferredMode)}.");

        Task runTask = Task.Run(() => RunAsync(ctx), CancellationToken.None);
        lock (_lifecycleGate)
        {
            if (ReferenceEquals(_current, ctx))
            {
                _runTask = runTask;
            }
        }

        // If the caller withdraws during connect/handshake, tear the attempt down
        // through the normal disconnect path (bye is sent if the TCP session exists).
        using CancellationTokenRegistration registration = connectCancellation.Register(static state =>
        {
            var session = (SenderSession)state!;
            session.OnConnectCancelled();
        }, this);

        return await ctx.HandshakeTcs.Task.ConfigureAwait(false);
    }

    private async void OnConnectCancelled()
    {
        try
        {
            await DisconnectAsync("cancelled", 1500).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log(LogLevel.Warning, $"Could not cancel the connection attempt: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends bye (when connected), stops audio, closes the sockets and waits for
    /// the session run to finish. Safe to call while connecting, while connected,
    /// or after the session already ended. Forces cleanup if graceful shutdown
    /// does not complete in time so the UI never hangs.
    /// </summary>
    public async Task DisconnectAsync(string reason = "userStopped", int timeoutMs = 2500)
    {
        RunContext? ctx;
        lock (_lifecycleGate)
        {
            ctx = _current;
        }

        if (ctx is null)
        {
            return;
        }

        bool lockTaken;
        try
        {
            lockTaken = await _turnLock.WaitAsync(1000).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            lockTaken = false;
        }

        if (!lockTaken)
        {
            _log(LogLevel.Warning, "Could not acquire the session lock while disconnecting; forcing close.");
            ctx.UserCancelled = true;
            if (!ctx.HandshakeTcs.Task.IsCompleted)
            {
                ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail("Connection cancelled.", true));
            }

            SetStatus("Disconnected.", isError: false);
            ForceFinalize(ctx, "Connection cancelled.");
            return;
        }

        try
        {
            ctx = _current;
            if (ctx is not null)
            {
                if (ctx.Closed || ctx.SessionEnded)
                {
                    TryCancel(ctx.Cts);
                }
                else if (ctx.State is { } state)
                {
                    ControlTurnResult turn = state.EndByUser(reason, NowEpochMs());
                    if (turn.Actions.Count > 0)
                    {
                        await ExecuteTurnAsync(ctx, turn).ConfigureAwait(false);
                    }
                    else
                    {
                        ctx.SessionEnded = true;
                        TryCancel(ctx.Cts);
                        RequestCloseTransport(ctx);
                    }
                }
                else
                {
                    // Still in TCP connect (state not created yet): cancel cleanly.
                    ctx.UserCancelled = true;
                    ctx.SessionEnded = true;
                    ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail("Connection cancelled.", true));
                    SetStatus("Connection cancelled.", isError: false);
                    _log(LogLevel.Info, "Connection cancelled.");
                    RequestCloseTransport(ctx);
                }
            }
        }
        finally
        {
            _turnLock.Release();
        }

        Task? runTask;
        lock (_lifecycleGate)
        {
            runTask = _runTask;
        }

        if (runTask is null)
        {
            ForceFinalize(ctx!, "Connection cancelled.");
            return;
        }

        Task completed = await Task.WhenAny(runTask, Task.Delay(Math.Max(500, timeoutMs))).ConfigureAwait(false);
        if (!ReferenceEquals(completed, runTask))
        {
            _log(LogLevel.Warning, "Session shutdown did not complete in time; forcing cleanup.");
            ForceFinalize(ctx!, "Connection closed.");
            await Task.WhenAny(runTask, Task.Delay(500)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        bool shouldDisconnect;
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            shouldDisconnect = _current is not null;
        }

        if (shouldDisconnect)
        {
            await DisconnectAsync("shutdown", 2000).ConfigureAwait(false);
        }

        try
        {
            _audio.Stop();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log(LogLevel.Warning, $"Error while stopping audio engine: {ex.Message}");
        }
    }

    // ---- Mode hot switch ---------------------------------------------------

    /// <summary>
    /// UI-initiated mode switch. Returns immediately; the pending switch resolves
    /// through the control receive/tick loops (success, rejection, or 2 s timeout).
    /// </summary>
    public async Task<ModeSwitchRequestResult> RequestModeSwitchAsync(AudioMode target)
    {
        if (!Enum.IsDefined(target))
        {
            return new ModeSwitchRequestResult(false, "Unknown audio mode.");
        }

        RunContext? ctx;
        lock (_lifecycleGate)
        {
            ctx = _current;
        }

        if (ctx is null || ctx.Closed || ctx.SessionEnded || ctx.State is null || !ctx.State.HandshakeCompleted)
        {
            return new ModeSwitchRequestResult(false, "Not connected; cannot switch mode.");
        }

        await _turnLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ctx = _current;
            if (ctx is null || ctx.Closed || ctx.SessionEnded || ctx.State is null || !ctx.State.HandshakeCompleted)
            {
                return new ModeSwitchRequestResult(false, "Not connected; cannot switch mode.");
            }

            string requestId = Guid.NewGuid().ToString("D");
            ControlTurnResult turn = ctx.State.RequestModeSwitch(target, requestId, NowEpochMs());
            await ExecuteTurnAsync(ctx, turn).ConfigureAwait(false);
            return new ModeSwitchRequestResult(turn.Outcome == ControlOutcome.ModeSwitchStarted, turn.UserMessage ?? string.Empty);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    // ---- UI snapshot -------------------------------------------------------

    public SessionSnapshot GetSnapshot()
    {
        RunContext? ctx;
        lock (_lifecycleGate)
        {
            ctx = _current;
        }

        string? status;
        bool statusIsError;
        ReceiverStatsSnapshot? receiverStats;
        AudioMode lastMode;
        AudioMode lastPreferredMode;
        SessionTarget? lastTarget;
        string? lastReceiverName;
        string? lastReceiverDeviceId;
        lock (_snapshotGate)
        {
            status = _statusMessage;
            statusIsError = _statusIsError;
            receiverStats = _receiverStats;
            lastMode = _lastMode;
            lastPreferredMode = _lastPreferredMode;
            lastTarget = _lastTarget;
            lastReceiverName = _lastReceiverName;
            lastReceiverDeviceId = _lastReceiverDeviceId;
        }

        ConnectionPhase phase = ConnectionPhase.Idle;
        AudioMode currentMode = lastMode;
        AudioMode preferredMode = ctx?.PreferredMode ?? lastPreferredMode;
        bool hasPending = false;
        AudioMode? pendingTarget = null;
        bool active = false;

        SenderControlState? state = ctx?.State;
        bool ctxAlive = ctx is not null && !ctx.Closed && !ctx.SessionEnded;
        if (ctxAlive)
        {
            if (state is null)
            {
                phase = ConnectionPhase.Connecting;
            }
            else if (!state.HandshakeCompleted)
            {
                phase = ctx!.HelloSent ? ConnectionPhase.Handshaking : ConnectionPhase.Connecting;
            }
            else if (state.HasPendingSwitch)
            {
                phase = ConnectionPhase.SwitchingMode;
            }
            else
            {
                phase = ConnectionPhase.Connected;
            }

            if (state is not null)
            {
                currentMode = state.CurrentMode;
                hasPending = state.HasPendingSwitch;
                pendingTarget = state.PendingSwitch?.TargetMode;
            }

            active = phase is ConnectionPhase.Connected or ConnectionPhase.SwitchingMode;
        }

        AudioSendStats local = new(0, 0, 0, 0, 0, 0, 0, currentMode, false, false);
        double bitrateBps = 0;
        if (active)
        {
            local = _audio.GetStats();
            lock (_snapshotGate)
            {
                bitrateBps = _bitrate.Update(_clock.NowUsSigned, local.PayloadBytesSent);
            }
        }
        else
        {
            lock (_snapshotGate)
            {
                _bitrate.Reset();
                receiverStats = null;
            }
        }

        SessionTarget? target = ctx?.Target ?? lastTarget;
        string? receiverName = lastReceiverName ?? target?.ReceiverName;
        string? receiverDeviceId = lastReceiverDeviceId ?? target?.ReceiverDeviceId;

        return new SessionSnapshot(
            phase,
            currentMode,
            preferredMode,
            hasPending,
            pendingTarget,
            target?.Address.ToString(),
            target?.ControlPort,
            target?.AudioPort,
            receiverName,
            receiverDeviceId,
            status,
            statusIsError,
            receiverStats,
            local,
            bitrateBps);
    }

    // ---- Run loop ----------------------------------------------------------

    private async Task RunAsync(RunContext ctx)
    {
        try
        {
            await ConnectAndHandshakeAsync(ctx).ConfigureAwait(false);

            if (ctx.Closed || ctx.Cts.IsCancellationRequested)
            {
                ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail("Connection cancelled.", true));
                return;
            }

            Task receive = ReceiveLoopAsync(ctx);
            Task tick = TickLoopAsync(ctx);
            await Task.WhenAny(receive, tick).ConfigureAwait(false);

            TryCancel(ctx.Cts);
            await AwaitLoopAsync(receive).ConfigureAwait(false);
            await AwaitLoopAsync(tick).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail("Connection cancelled.", true));
        }
        catch (SessionSetupException ex)
        {
            FailRun(ctx, ex.Message, ctx.UserCancelled);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FailRun(ctx, $"Connection failed: {ex.Message}", ctx.UserCancelled);
        }
        finally
        {
            FinalizeRun(ctx);
        }
    }

    private async Task ConnectAndHandshakeAsync(RunContext ctx)
    {
        SessionTarget target = ctx.Target;
        CancellationToken token = ctx.Cts.Token;

        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        ctx.Tcp = tcp;
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            connectCts.CancelAfter(ProtocolConstants.TcpConnectTimeoutMs);
            try
            {
                await tcp.ConnectAsync(target.Address, target.ControlPort, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new SessionSetupException(
                    $"Connection timed out after {ProtocolConstants.TcpConnectTimeoutMs} ms: no response from {target.Address}:{target.ControlPort}.");
            }
            catch (SocketException ex)
            {
                throw new SessionSetupException(DescribeConnectError(ex, target));
            }
        }

        token.ThrowIfCancellationRequested();

        NetworkStream stream = tcp.GetStream();
        ctx.Stream = stream;

        var state = new SenderControlState(_deviceId, _deviceName, ctx.SessionId, ctx.PreferredMode);
        ctx.State = state;
        ctx.HelloSent = true;
        state.MarkHelloSent(NowEpochMs());

        _log(
            LogLevel.Info,
            $"TCP connected to {target.Address}:{target.ControlPort}; sending hello (session 0x{ctx.SessionId:x8}, preferred mode {ModeSpecs.NameOf(ctx.PreferredMode)}).");

        if (!await TryWriteControlAsync(ctx, state.BuildHello()).ConfigureAwait(false))
        {
            throw new SessionSetupException("Could not send hello to the receiver.");
        }
    }

    private async Task ReceiveLoopAsync(RunContext ctx)
    {
        NetworkStream? stream = ctx.Stream;
        if (stream is null)
        {
            return;
        }

        var reader = new NdjsonLineReader(stream);
        CancellationToken token = ctx.Cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                LineReadResult read;
                try
                {
                    read = await reader.ReadLineAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (IOException ex)
                {
                    await HandleTransportClosedAsync(ctx, ctx.Closed ? null : $"Connection error: {ex.Message}").ConfigureAwait(false);
                    break;
                }
                catch (SocketException ex)
                {
                    await HandleTransportClosedAsync(ctx, ctx.Closed ? null : $"Connection error: {ex.Message}").ConfigureAwait(false);
                    break;
                }

                if (read.Kind == LineReadKind.EndOfStream)
                {
                    await HandleTransportClosedAsync(ctx, null).ConfigureAwait(false);
                    break;
                }

                if (read.Kind == LineReadKind.LineTooLong)
                {
                    await HandleLineTooLongAsync(ctx).ConfigureAwait(false);
                    break;
                }

                await ProcessControlLineAsync(ctx, read.Line!).ConfigureAwait(false);
                if (ctx.Closed || ctx.SessionEnded)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown path.
        }
        catch (ObjectDisposedException)
        {
            // Socket closed during shutdown.
        }
    }

    private async Task ProcessControlLineAsync(RunContext ctx, byte[] line)
    {
        ControlMessage? message = null;
        ProtocolFormatException? parseError = null;
        try
        {
            message = ControlMessageCodec.Parse(line);
        }
        catch (ProtocolFormatException ex)
        {
            parseError = ex;
        }

        await _turnLock.WaitAsync(ctx.Cts.Token).ConfigureAwait(false);
        try
        {
            if (ctx.Closed || ctx.SessionEnded || ctx.State is null)
            {
                return;
            }

            ControlTurnResult turn = parseError is not null
                ? ctx.State.HandleProtocolViolation(parseError.ErrorCode, parseError.Message, NowEpochMs())
                : ctx.State.HandleInbound(message!, NowEpochMs());
            await ExecuteTurnAsync(ctx, turn).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task HandleLineTooLongAsync(RunContext ctx)
    {
        await _turnLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ctx.Closed || ctx.SessionEnded || ctx.State is null)
            {
                return;
            }

            ControlTurnResult turn = ctx.State.HandleProtocolViolation(
                ProtocolErrorCodes.BadMessage,
                $"control line exceeds {ProtocolConstants.ControlMaxLineBytes} bytes",
                NowEpochMs());
            await ExecuteTurnAsync(ctx, turn).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task TickLoopAsync(RunContext ctx)
    {
        CancellationToken token = ctx.Cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(20, token).ConfigureAwait(false);
                await _turnLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (ctx.Closed || ctx.SessionEnded || ctx.State is null)
                    {
                        break;
                    }

                    ControlTurnResult turn = ctx.State.Tick(NowEpochMs());
                    if (turn.Actions.Count > 0 || turn.SessionEnded || turn.UserMessage is not null)
                    {
                        await ExecuteTurnAsync(ctx, turn).ConfigureAwait(false);
                    }

                    if (ctx.Closed || ctx.SessionEnded)
                    {
                        break;
                    }
                }
                finally
                {
                    _turnLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown path.
        }
        catch (ObjectDisposedException)
        {
            // Socket closed during shutdown.
        }
    }

    private async Task HandleTransportClosedAsync(RunContext ctx, string? errorMessage)
    {
        await _turnLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ctx.Closed || ctx.SessionEnded)
            {
                return;
            }

            ctx.Closed = true;
            ctx.SessionEnded = true;
            string message = errorMessage ?? "Receiver closed the control connection.";
            SetStatus(message, isError: true);
            _log(LogLevel.Error, message);
            ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail(message));
            TryCancel(ctx.Cts);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    // ---- Turn execution ----------------------------------------------------

    private async Task ExecuteTurnAsync(RunContext ctx, ControlTurnResult result)
    {
        if (result.HelloAck is { } ack)
        {
            ctx.ReceiverAudioPort = ack.UdpAudioPort;
            lock (_snapshotGate)
            {
                _lastReceiverName = ack.DeviceName;
                _lastReceiverDeviceId = ack.DeviceId;
            }
        }

        if (result.AcceptedStats is { } stats)
        {
            lock (_snapshotGate)
            {
                _receiverStats = new ReceiverStatsSnapshot(stats, NowEpochMs());
            }
        }

        bool abort = false;
        bool audioStartFailed = false;
        string? audioStartFailureMessage = null;

        foreach (SessionAction action in result.Actions)
        {
            switch (action.Kind)
            {
                case SessionActionKind.SendControl:
                    if (action.Message is null || !await TryWriteControlAsync(ctx, action.Message).ConfigureAwait(false))
                    {
                        abort = true;
                    }

                    break;

                case SessionActionKind.StartAudio:
                    try
                    {
                        int audioPort = ctx.ReceiverAudioPort > 0 ? ctx.ReceiverAudioPort : ctx.Target.AudioPort;
                        _audio.Start(ctx.SessionId, ctx.Target.Address, audioPort, action.Mode);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        audioStartFailed = true;
                        audioStartFailureMessage = $"Could not start the audio stream: {ex.Message}";
                        SetStatus(audioStartFailureMessage, isError: true);
                        _log(LogLevel.Error, audioStartFailureMessage);
                    }

                    break;

                case SessionActionKind.PauseAudio:
                    _audio.Pause();
                    break;

                case SessionActionKind.ResumeAudio:
                    _audio.Resume();
                    break;

                case SessionActionKind.SwitchModeAndPause:
                    _audio.SwitchModeAndPause(action.Mode);
                    lock (_snapshotGate)
                    {
                        _receiverStats = null;
                    }

                    break;

                case SessionActionKind.StopAudio:
                    _audio.Stop();
                    lock (_snapshotGate)
                    {
                        _receiverStats = null;
                    }

                    break;

                case SessionActionKind.CloseTransport:
                    RequestCloseTransport(ctx);
                    break;
            }

            if (abort || audioStartFailed)
            {
                break;
            }
        }

        if (audioStartFailed)
        {
            ctx.SessionEnded = true;
            RequestCloseTransport(ctx);
            ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail(audioStartFailureMessage ?? "Could not start the audio stream."));
            TryCancel(ctx.Cts);
            return;
        }

        if (abort)
        {
            RequestCloseTransport(ctx);
            ctx.SessionEnded = true;
            bool cancelled = result.Outcome == ControlOutcome.UserDisconnect;
            string message = result.UserMessage ?? "Connection to the receiver was lost.";
            if (cancelled)
            {
                SetStatus(message, isError: false);
                _log(LogLevel.Info, message);
            }
            else
            {
                lock (_snapshotGate)
                {
                    if (!_statusIsError)
                    {
                        _statusMessage = "Connection to the receiver was lost.";
                        _statusIsError = true;
                    }
                }

                if (result.UserMessage is not null)
                {
                    _log(LogLevel.Warning, result.UserMessage);
                }
                else
                {
                    _log(LogLevel.Warning, "Connection to the receiver was lost while sending a control message.");
                }
            }

            ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail(message, cancelled));
            TryCancel(ctx.Cts);
            return;
        }

        if (result.HandshakeCompleted)
        {
            ctx.HandshakeCompleted = true;
            lock (_snapshotGate)
            {
                _receiverStats = null;
                _lastMode = result.HelloAck?.Mode ?? ctx.PreferredMode;
                _bitrate.Reset();
            }

            ctx.HandshakeTcs.TrySetResult(ConnectResult.Ok());
        }

        if (result.UserMessage is not null)
        {
            SetStatus(result.UserMessage, result.IsError);
            _log(LevelFor(result), result.UserMessage);
        }

        if (result.SessionEnded || ctx.Closed)
        {
            ctx.SessionEnded = true;
            if (!ctx.HandshakeCompleted)
            {
                bool cancelled = result.Outcome == ControlOutcome.UserDisconnect;
                string message = result.UserMessage ?? "Connection ended before the handshake completed.";
                ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail(message, cancelled));
            }

            TryCancel(ctx.Cts);
        }
    }

    private static LogLevel LevelFor(ControlTurnResult result)
    {
        if (result.Outcome is ControlOutcome.ModeSwitchFailed or ControlOutcome.PeerModeSwitchRejectedInvalidMode or ControlOutcome.PeerModeSwitchRejectedInProgress)
        {
            return LogLevel.Warning;
        }

        if (result.IsError)
        {
            return LogLevel.Error;
        }

        if (result.Outcome is ControlOutcome.HandshakeCompleted or ControlOutcome.ModeSwitchSucceeded or ControlOutcome.PeerModeSwitchApplied)
        {
            return LogLevel.Success;
        }

        return LogLevel.Info;
    }

    private async Task<bool> TryWriteControlAsync(RunContext ctx, ControlMessage message)
    {
        NetworkStream? stream = ctx.Stream;
        if (stream is null || ctx.Closed)
        {
            return false;
        }

        try
        {
            byte[] bytes = ControlMessageCodec.SerializeUtf8Line(message);
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Cts.Token);
            writeCts.CancelAfter(1000);
            await stream.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            if (!ctx.Closed)
            {
                _log(LogLevel.Warning, $"Could not send control message '{message.Type}': {ex.Message}");
                SetStatus("Connection to the receiver was lost.", isError: true);
            }

            return false;
        }
    }

    // ---- Cleanup helpers ---------------------------------------------------

    private void FailRun(RunContext ctx, string message, bool cancelled)
    {
        ctx.SessionEnded = true;
        ctx.Closed = true;
        if (cancelled)
        {
            SetStatus(message, isError: false);
            _log(LogLevel.Info, message);
        }
        else
        {
            SetStatus(message, isError: true);
            _log(LogLevel.Error, message);
        }

        ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail(message, cancelled));
        RequestCloseTransport(ctx);
    }

    private void FinalizeRun(RunContext ctx)
    {
        if (Interlocked.Exchange(ref ctx.Finalized, 1) != 0)
        {
            return;
        }

        AudioMode? finalMode = null;
        try
        {
            try
            {
                _audio.Stop();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log(LogLevel.Warning, $"Error while stopping audio: {ex.Message}");
            }

            RequestCloseTransport(ctx);
            try
            {
                ctx.Stream?.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                // Best-effort close.
            }

            try
            {
                ctx.Tcp?.Dispose();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Best-effort close.
            }

            SenderControlState? state = ctx.State;
            if (state is not null)
            {
                finalMode = state.CurrentMode;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log(LogLevel.Warning, $"Error while finalizing the session: {ex.Message}");
        }
        finally
        {
            // These steps must always run so a cleanup failure can never leave the
            // session stuck in a non-idle state or strand a connect attempt.
            if (!ctx.HandshakeTcs.Task.IsCompleted)
            {
                bool cancelled = ctx.UserCancelled || ctx.SessionEnded;
                ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail(cancelled ? "Connection cancelled." : "Connection ended before the handshake completed.", cancelled));
            }

            lock (_lifecycleGate)
            {
                if (ReferenceEquals(_current, ctx))
                {
                    _current = null;
                    _runTask = null;
                }
            }

            lock (_snapshotGate)
            {
                if (finalMode.HasValue)
                {
                    _lastMode = finalMode.Value;
                }

                _receiverStats = null;
                _bitrate.Reset();
            }

            if (ctx.HandshakeCompleted)
            {
                _log(LogLevel.Info, "Session ended.");
            }
        }
    }

    private void ForceFinalize(RunContext ctx, string message)
    {
        ctx.Closed = true;
        ctx.SessionEnded = true;
        if (!ctx.HandshakeCompleted && !ctx.HandshakeTcs.Task.IsCompleted)
        {
            ctx.UserCancelled = true;
            SetStatus(message, isError: false);
            ctx.HandshakeTcs.TrySetResult(ConnectResult.Fail(message, true));
        }

        RequestCloseTransport(ctx);
        FinalizeRun(ctx);
    }

    private static void RequestCloseTransport(RunContext ctx)
    {
        ctx.Closed = true;
        TryCancel(ctx.Cts);

        NetworkStream? stream = ctx.Stream;
        if (stream is not null)
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
            {
                // Best-effort close.
            }
        }

        TcpClient? tcp = ctx.Tcp;
        if (tcp is not null)
        {
            try
            {
                // TcpClient.Client is null once the client has been closed; this method
                // is called more than once (CloseTransport action + finalizer).
                Socket? socket = tcp.Client;
                socket?.Shutdown(SocketShutdown.Send);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Peer may already have closed.
            }

            try
            {
                tcp.Close();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Best-effort close.
            }
        }
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            if (!cts.IsCancellationRequested)
            {
                cts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    private static async Task AwaitLoopAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Expected on shutdown.
        }
        catch (IOException)
        {
            // Expected when the peer disappears during shutdown.
        }
        catch (SocketException)
        {
            // Expected when the peer disappears during shutdown.
        }
    }

    private void SetStatus(string message, bool isError)
    {
        lock (_snapshotGate)
        {
            _statusMessage = message;
            _statusIsError = isError;
        }
    }

    private static uint GenerateSessionId() => (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);

    private static long NowEpochMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string DescribeConnectError(SocketException ex, SessionTarget target)
    {
        string endpoint = $"{target.Address}:{target.ControlPort}";
        return ex.SocketErrorCode switch
        {
            SocketError.ConnectionRefused =>
                $"Connection refused by {endpoint}. Make sure LAN-Speaker is listening on the receiver and the IP/port are correct.",
            SocketError.TimedOut =>
                $"Connection to {endpoint} timed out. Check that the receiver is on the same network.",
            SocketError.HostUnreachable or SocketError.NetworkUnreachable =>
                $"No route to {endpoint}. Check that the PC and receiver are on the same Wi-Fi/LAN and that AP/client isolation is disabled.",
            SocketError.AddressNotAvailable =>
                $"Address {target.Address} is not available on this PC's network interfaces.",
            SocketError.NetworkDown =>
                $"The network is down; cannot reach {endpoint}.",
            _ =>
                $"Could not connect to {endpoint}: {ex.Message} ({ex.SocketErrorCode}).",
        };
    }

    private sealed class SessionSetupException : Exception
    {
        public SessionSetupException(string message)
            : base(message)
        {
        }
    }

    private sealed class RunContext
    {
        public RunContext(SessionTarget target, AudioMode preferredMode, uint sessionId)
        {
            Target = target;
            PreferredMode = preferredMode;
            SessionId = sessionId;
        }

        public SessionTarget Target { get; }
        public AudioMode PreferredMode { get; }
        public uint SessionId { get; }
        public CancellationTokenSource Cts { get; } = new();
        public TaskCompletionSource<ConnectResult> HandshakeTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile SenderControlState? State;
        public volatile TcpClient? Tcp;
        public volatile NetworkStream? Stream;
        public volatile bool HelloSent;
        public volatile bool HandshakeCompleted;
        public volatile bool Closed;
        public volatile bool SessionEnded;
        public volatile bool UserCancelled;
        public volatile int ReceiverAudioPort;
        public int Finalized;
    }
}
