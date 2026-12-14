using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LanSpeaker.Audio;
using LanSpeaker.Core;
using LanSpeaker.Protocol;

namespace LanSpeaker.Net;

/// <summary>Thread-safe snapshot of local sender audio counters.</summary>
public sealed record AudioSendStats(
    long PacketsSent,
    long PayloadBytesSent,
    long NackDatagramsReceived,
    long RetransmittedPackets,
    long RetransmittedPayloadBytes,
    long SilencePacketsSent,
    long CaptureUnderrunPackets,
    AudioMode Mode,
    bool Paused,
    bool Running);

/// <summary>
/// The real-time audio sender:
///  - owns the single UDP audio socket (bound 0.0.0.0:0) used both to send LSPK
///    packets to Android and to receive LSNK NACKs from it,
///  - runs a dedicated high-resolution sender-clock thread that emits exactly one
///    packet per mode period, draining the capture queue and emitting zero-padded
///    SILENCE keepalives whenever capture is silent / muted / gain is zero,
///  - maintains the 600 ms music-mode retransmission ring and answers NACKs on a
///    separate receive loop so NACK handling never blocks the packet cadence,
///  - exposes Pause / Resume / SwitchModeAndPause / Stop operations driven by the
///    control state machine (all sequencing state lives in <see cref="SendCursor"/>).
/// </summary>
public sealed class AudioSendEngine : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly AudioSampleQueue _capture;
    private readonly MonotonicClock _clock;
    private readonly RetransmitRing _ring = new();
    private readonly SendCursor _cursor;
    private readonly Action<LogLevel, string> _log;

    private Socket? _socket;
    private IPEndPoint? _audioTarget;
    private IPAddress? _controlPeer;
    private uint _sessionId;
    private CancellationTokenSource? _runCts;
    private Thread? _sendThread;
    private Task? _nackTask;
    private HighResolutionTimerScope? _timerScope;
    private PacketCadence? _cadence;
    private volatile bool _running;
    private int _wakeGeneration;
    private long _nextDeadlineTicks;
    private float[] _sendScratch = Array.Empty<float>();

    private float _gain = AudioPayloadEncoder.DefaultGain;
    private bool _muted;

    private long _packetsSent;
    private long _payloadBytesSent;
    private long _nackDatagramsReceived;
    private long _retransmittedPackets;
    private long _retransmittedPayloadBytes;
    private long _silencePacketsSent;
    private long _captureUnderrunPackets;
    private long _lastSendErrorLogMs = long.MinValue;
    private long _lastNackErrorLogMs = long.MinValue;

    public AudioSendEngine(AudioSampleQueue capture, MonotonicClock clock, Action<LogLevel, string> log, float initialGain = AudioPayloadEncoder.DefaultGain, bool initiallyMuted = false)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _cursor = new SendCursor(AudioMode.Low);
        _gain = AudioPayloadEncoder.ClampGain(initialGain);
        _muted = initiallyMuted;
    }

    public bool IsRunning => _running;

    public AudioMode CurrentMode => _cursor.Mode;

    public bool IsPaused => _cursor.Paused;

    public void SetGain(float gain)
    {
        float clamped = AudioPayloadEncoder.ClampGain(gain);
        lock (_gate)
        {
            _gain = clamped;
        }
    }

    public void SetMuted(bool muted)
    {
        lock (_gate)
        {
            _muted = muted;
        }
    }

    /// <summary>
    /// Opens the audio socket and starts the sender clock + NACK receive loop.
    /// <paramref name="audioPort"/> comes from helloAck.udpAudioPort.
    /// </summary>
    public void Start(uint sessionId, IPAddress controlPeer, int audioPort, AudioMode initialMode)
    {
        ArgumentNullException.ThrowIfNull(controlPeer);
        if (sessionId < ProtocolConstants.SessionIdMin)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionId), sessionId, "sessionId must be non-zero.");
        }

        if (audioPort < 1 || audioPort > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(audioPort), audioPort, "Audio port must be in 1..65535.");
        }

        Stop();

        Socket socket;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            socket.SendBufferSize = 1 << 20;
            socket.ReceiveBufferSize = 1 << 16;
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"Could not create the audio UDP socket: {ex.Message}", ex);
        }

        var cts = new CancellationTokenSource();
        var timerScope = new HighResolutionTimerScope();
        var target = new IPEndPoint(controlPeer, audioPort);
        CancellationToken token = cts.Token;

        lock (_gate)
        {
            _socket = socket;
            _audioTarget = target;
            _controlPeer = controlPeer;
            _sessionId = sessionId;
            _runCts = cts;
            _timerScope = timerScope;
            _ring.Clear();
            _capture.Clear();
            ResetModeCountersLocked();
            _cadence = new PacketCadence(ModeSpecs.Get(initialMode));
            _cursor.Start(initialMode);
            _nextDeadlineTicks = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _wakeGeneration);
            _running = true;
            _sendThread = new Thread(() => SendLoop(token))
            {
                IsBackground = true,
                Name = "LAN-Speaker Audio Clock",
                Priority = ThreadPriority.AboveNormal,
            };
            _nackTask = Task.Run(() => NackReceiveLoopAsync(socket, controlPeer, sessionId, token), CancellationToken.None);
            _sendThread.Start();
        }

        _log(LogLevel.Info, $"Audio stream started: {ModeSpecs.NameOf(initialMode)} packets every {ModeSpecs.Get(initialMode).PacketMs} ms to {target}.");
    }

    /// <summary>PC-initiated switch: stop emitting packets, keep mode/sequence/ring.</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }

            _cursor.Pause();
        }
    }

    /// <summary>Resume emitting immediately on the current mode (sequence continues).</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }

            _cursor.Resume();
            _nextDeadlineTicks = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _wakeGeneration);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Successful mode switch: stop the old cadence, apply the new mode, reset
    /// sequence to 0, clear the retransmission ring and reset local NACK/retransmit
    /// counters. Remains paused until <see cref="Resume"/> so the transport can send
    /// modeChanged before new-mode packets start.
    /// </summary>
    public void SwitchModeAndPause(AudioMode newMode)
    {
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }

            _cursor.SwitchModeAndPause(newMode);
            _cadence = new PacketCadence(ModeSpecs.Get(newMode));
            _ring.Clear();
            ResetModeCountersLocked();
            _nextDeadlineTicks = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _wakeGeneration);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Stops the sender clock and NACK loop and closes/binds down the audio socket.</summary>
    public void Stop()
    {
        Thread? thread;
        Task? nackTask;
        Socket? socket;
        CancellationTokenSource? cts;
        HighResolutionTimerScope? timer;
        lock (_gate)
        {
            if (!_running && _socket is null && _sendThread is null && _nackTask is null)
            {
                _cursor.Stop();
                _ring.Clear();
                return;
            }

            _running = false;
            _cursor.Stop();
            _ring.Clear();
            _nextDeadlineTicks = 0;
            Interlocked.Increment(ref _wakeGeneration);
            Monitor.PulseAll(_gate);
            thread = _sendThread;
            _sendThread = null;
            nackTask = _nackTask;
            _nackTask = null;
            socket = _socket;
            _socket = null;
            cts = _runCts;
            _runCts = null;
            timer = _timerScope;
            _timerScope = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already cancelled.
        }

        if (socket is not null)
        {
            try
            {
                socket.Close();
                socket.Dispose();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Best-effort close.
            }
        }

        if (thread is not null && !ReferenceEquals(thread, Thread.CurrentThread))
        {
            try
            {
                thread.Join(2000);
            }
            catch (ThreadStateException)
            {
                // Thread was never started or already exited.
            }
        }

        if (nackTask is not null)
        {
            try
            {
                nackTask.Wait(2000);
            }
            catch (AggregateException ex) when (ex.InnerExceptions.Count > 0 && ex.InnerExceptions.All(static e => e is OperationCanceledException or ObjectDisposedException or SocketException))
            {
                // Expected shutdown races.
            }
        }

        try
        {
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Ignore.
        }

        timer?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Thread-safe statistics snapshot for the UI.</summary>
    public AudioSendStats GetStats()
    {
        lock (_gate)
        {
            return new AudioSendStats(
                _packetsSent,
                _payloadBytesSent,
                _nackDatagramsReceived,
                _retransmittedPackets,
                _retransmittedPayloadBytes,
                _silencePacketsSent,
                _captureUnderrunPackets,
                _cursor.Mode,
                _cursor.Paused,
                _running);
        }
    }

    // ---- Sender clock ------------------------------------------------------

    private void SendLoop(CancellationToken token)
    {
        try
        {
            while (true)
            {
                long deadline;
                int generation;
                lock (_gate)
                {
                    if (!_running)
                    {
                        break;
                    }

                    if (_cursor.Paused)
                    {
                        Monitor.Wait(_gate);
                        continue;
                    }

                    deadline = _nextDeadlineTicks;
                    generation = Volatile.Read(ref _wakeGeneration);
                }

                // Wake early when Resume/Stop increments the generation, otherwise
                // sleep/spin precisely to the absolute deadline.
                PreciseWaiter.WaitUntil(deadline, token, () => Volatile.Read(ref _wakeGeneration) != generation);

                lock (_gate)
                {
                    if (!_running)
                    {
                        break;
                    }

                    if (_cursor.Paused)
                    {
                        Monitor.Wait(_gate);
                        continue;
                    }

                    if (_nextDeadlineTicks != deadline)
                    {
                        // Resumed/switched while waiting: re-evaluate the new deadline.
                        continue;
                    }

                    long now = Stopwatch.GetTimestamp();
                    if (now < deadline)
                    {
                        continue;
                    }

                    SendNextPacketLocked();
                    if (_running && _cadence is not null)
                    {
                        _nextDeadlineTicks = _cadence.Next(deadline, now);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log(LogLevel.Error, $"Audio sender clock stopped unexpectedly: {ex.Message}");
        }
    }

    private void SendNextPacketLocked()
    {
        Socket? socket = _socket;
        IPEndPoint? target = _audioTarget;
        if (socket is null || target is null || !_cursor.CanSend)
        {
            return;
        }

        ModeSpec spec = ModeSpecs.Get(_cursor.Mode);
        int sampleCount = spec.SamplesPerPacket;
        if (_sendScratch.Length < sampleCount)
        {
            _sendScratch = new float[sampleCount];
        }

        int read = _capture.Read(_sendScratch.AsSpan(0, sampleCount), sampleCount);
        bool incomplete = read < sampleCount;
        if (incomplete)
        {
            Array.Clear(_sendScratch, read, sampleCount - read);
        }

        uint sequence = _cursor.TakeSequence();
        ulong timestampUs = _clock.NowUs;
        AudioPacket packet = Packetizer.BuildPacket(
            spec,
            _sessionId,
            sequence,
            timestampUs,
            _sendScratch.AsSpan(0, sampleCount),
            _gain,
            _muted,
            incomplete);
        byte[] datagram = packet.ToBytes();

        try
        {
            socket.SendTo(datagram, SocketFlags.None, target);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch (SocketException ex)
        {
            if (_running)
            {
                LogThrottled(ref _lastSendErrorLogMs, $"Audio send error: {ex.Message}");
            }

            return;
        }

        _packetsSent++;
        _payloadBytesSent += packet.PayloadLength;
        if (packet.IsSilence)
        {
            _silencePacketsSent++;
        }

        if (incomplete)
        {
            _captureUnderrunPackets++;
        }

        if (spec.NackEnabled)
        {
            _ring.Add(packet, datagram, (long)timestampUs);
        }
    }

    // ---- NACK receive loop -------------------------------------------------

    private async Task NackReceiveLoopAsync(Socket socket, IPAddress controlPeer, uint sessionId, CancellationToken token)
    {
        // Use a full-size UDP buffer so oversized/garbage datagrams are read and
        // rejected by NackPacket validation instead of raising a Windows
        // "message larger than buffer" SocketException. The maximum valid NACK is
        // 272 bytes; anything else is ignored silently.
        var buffer = new byte[65536];
        EndPoint remoteTemplate = new IPEndPoint(IPAddress.Any, 0);
        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, remoteTemplate, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (token.IsCancellationRequested || !_running)
                {
                    break;
                }

                LogThrottled(ref _lastNackErrorLogMs, $"Audio receive error: {ex.Message}");
                try
                {
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            if (result.ReceivedBytes <= 0 || result.RemoteEndPoint is not IPEndPoint from)
            {
                continue;
            }

            // NACKs from any other host are ignored (§5.4).
            if (!from.Address.Equals(controlPeer))
            {
                continue;
            }

            HandleNackDatagram(buffer.AsSpan(0, result.ReceivedBytes), sessionId);
        }
    }

    private void HandleNackDatagram(ReadOnlySpan<byte> datagram, uint sessionId)
    {
        // Invalid magic/version/mode/count/reserved/length or garbage: ignore silently.
        if (!NackPacket.TryParse(datagram, out NackPacket? nack, out _) || nack is null)
        {
            return;
        }

        IReadOnlyList<byte[]> retransmits;
        Socket socket;
        IPEndPoint target;
        lock (_gate)
        {
            if (!_running || _socket is null || _audioTarget is null)
            {
                return;
            }

            // Wrong session: ignore entirely (not counted as a valid NACK for this session).
            if (nack.SessionId != sessionId || nack.SessionId != _sessionId)
            {
                return;
            }

            // NACKs are only meaningful in music mode (§6.1 / §6.2).
            if (_cursor.Mode != AudioMode.Music)
            {
                return;
            }

            _nackDatagramsReceived++;
            retransmits = _ring.BuildRetransmissions(nack, _cursor.Mode, _sessionId, _clock.NowUsSigned);
            socket = _socket;
            target = _audioTarget;
        }

        if (retransmits.Count == 0)
        {
            return;
        }

        int sent = 0;
        long sentBytes = 0;
        foreach (byte[] datagramToSend in retransmits)
        {
            try
            {
                socket.SendTo(datagramToSend, SocketFlags.None, target);
                sent++;
                sentBytes += Math.Max(0, datagramToSend.Length - ProtocolConstants.AudioHeaderBytes);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (_running)
                {
                    LogThrottled(ref _lastSendErrorLogMs, $"Retransmit send error: {ex.Message}");
                }

                break;
            }
        }

        if (sent > 0)
        {
            lock (_gate)
            {
                _retransmittedPackets += sent;
                _retransmittedPayloadBytes += sentBytes;
            }
        }
    }

    private void ResetModeCountersLocked()
    {
        _packetsSent = 0;
        _payloadBytesSent = 0;
        _nackDatagramsReceived = 0;
        _retransmittedPackets = 0;
        _retransmittedPayloadBytes = 0;
        _silencePacketsSent = 0;
        _captureUnderrunPackets = 0;
    }

    private void LogThrottled(ref long lastLogMs, string message)
    {
        long now = Environment.TickCount64;
        if (lastLogMs != long.MinValue && now - lastLogMs < 5000)
        {
            return;
        }

        lastLogMs = now;
        _log(LogLevel.Warning, message);
    }
}
