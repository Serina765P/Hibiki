using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LanSpeaker.Audio;
using LanSpeaker.Core;
using LanSpeaker.Net;
using LanSpeaker.Protocol;

namespace LanSpeaker;

/// <summary>
/// UI-facing application controller. Owns device identity, discovery, the audio
/// capture service and the sender session, and exposes an immutable
/// <see cref="AppSnapshot"/> plus a small async API for user actions. All UI
/// updates are done by polling snapshots on the dispatcher timer; log lines are
/// pushed through <see cref="LogAdded"/> and must be marshalled by the caller.
/// </summary>
public sealed class SessionController : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly AudioSampleQueue _captureQueue = AudioSampleQueue.CreateDefault();
    private readonly MonotonicClock _clock = new();
    private readonly DeviceRegistry _registry = new();
    private readonly LoopbackCaptureService _capture;
    private readonly DiscoveryClient _discovery;
    private readonly SenderSession _session;
    private readonly Action<LogEntry> _logSink;

    private bool _started;
    private bool _disposed;
    private bool _connectInProgress;
    private bool _disconnectInProgress;
    private bool _wasActive;
    private bool _discoveryStarted;
    private CancellationTokenSource? _connectCts;
    private AudioMode _selectedMode = AudioMode.Balanced;
    private string _targetText = string.Empty;
    private float _gainPercent = 100f;
    private bool _muted;
    private IReadOnlyList<CaptureDeviceInfo> _audioDevices = Array.Empty<CaptureDeviceInfo>();
    private string? _defaultAudioDeviceId;
    private string? _selectedAudioDeviceId;
    private string? _audioDevicesError;
    private string? _localStatusMessage;
    private bool _localStatusIsError;

    public SessionController(Action<LogEntry>? logSink = null)
    {
        _logSink = logSink ?? (static _ => { });
        (_deviceId, _deviceName) = DeviceIdentity.LoadOrCreate();
        _capture = new LoopbackCaptureService(_captureQueue, AddLog);
        _discovery = new DiscoveryClient(_registry, _deviceId, _deviceName, AddLog);
        _session = new SenderSession(_deviceId, _deviceName, _captureQueue, _clock, AddLog, _gainPercent / 100f, _muted);
    }

    /// <summary>Raised on background threads for every log line; marshal to the UI thread.</summary>
    public event Action<LogEntry>? LogAdded;

    public string DeviceId => _deviceId;

    public string DeviceName => _deviceName;

    /// <summary>Starts discovery and enumerates audio output devices. Idempotent.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;
        }

        AddLog(
            LogLevel.Info,
            $"LAN-Speaker sender ready: device '{_deviceName}' ({_deviceId}), protocol v1, discovery UDP {ProtocolConstants.DiscoveryUdpPort}, control TCP {ProtocolConstants.ControlTcpPort}, audio UDP {ProtocolConstants.AudioUdpPort}.");

        RefreshAudioDevicesCore(logAlways: true);

        bool discoveryStarted = _discovery.Start();
        lock (_gate)
        {
            _discoveryStarted = discoveryStarted;
        }
    }

    // ---- Audio output devices ---------------------------------------------

    /// <summary>Re-enumerates WASAPI render endpoints; restarts capture if the selection changed while connected.</summary>
    public async Task RefreshAudioDevicesAsync()
    {
        bool selectionChanged = RefreshAudioDevicesCore(logAlways: true);
        if (selectionChanged)
        {
            await RestartCaptureIfActiveAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Selects an output device; restarts capture when a session is active.</summary>
    public async Task SelectAudioDeviceAsync(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return;
        }

        string? name;
        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(_selectedAudioDeviceId, deviceId, StringComparison.Ordinal);
            if (changed)
            {
                _selectedAudioDeviceId = deviceId;
            }

            name = _audioDevices.FirstOrDefault(d => d.Id == deviceId)?.FriendlyName;
        }

        if (!changed)
        {
            return;
        }

        AddLog(LogLevel.Info, $"Audio output device selected: '{name ?? deviceId}'.");
        await RestartCaptureIfActiveAsync().ConfigureAwait(false);
    }

    private bool RefreshAudioDevicesCore(bool logAlways)
    {
        CaptureDeviceSnapshot snapshot = CaptureDeviceEnumerator.Query();
        bool selectionChanged;
        string? selectedName = null;
        bool isDefault = false;
        int count = snapshot.Devices.Count;

        lock (_gate)
        {
            string? previous = _selectedAudioDeviceId;
            _audioDevices = snapshot.Devices;
            _defaultAudioDeviceId = snapshot.DefaultDeviceId;
            _audioDevicesError = snapshot.Error;

            if (_selectedAudioDeviceId is null || snapshot.Devices.All(d => !string.Equals(d.Id, _selectedAudioDeviceId, StringComparison.Ordinal)))
            {
                _selectedAudioDeviceId = snapshot.DefaultDeviceId ?? snapshot.Devices.FirstOrDefault()?.Id;
            }

            selectionChanged = !string.Equals(previous, _selectedAudioDeviceId, StringComparison.Ordinal);
            CaptureDeviceInfo? selected = snapshot.Devices.FirstOrDefault(d => string.Equals(d.Id, _selectedAudioDeviceId, StringComparison.Ordinal));
            selectedName = selected?.FriendlyName;
            isDefault = selected is not null && string.Equals(selected.Id, snapshot.DefaultDeviceId, StringComparison.Ordinal);
        }

        if (!string.IsNullOrEmpty(snapshot.Error))
        {
            AddLog(LogLevel.Warning, snapshot.Error);
        }
        else if (logAlways)
        {
            AddLog(
                LogLevel.Info,
                $"Audio output devices: {count} active; selected '{selectedName ?? "none"}'{(isDefault ? " (system default)" : string.Empty)}.");
        }

        return selectionChanged;
    }

    private async Task RestartCaptureIfActiveAsync()
    {
        SessionSnapshot session = _session.GetSnapshot();
        if (session.Phase == ConnectionPhase.Idle)
        {
            return;
        }

        await Task.Run(() =>
        {
            _capture.Stop();
            StartCaptureForSelectedDevice();
        }).ConfigureAwait(false);
    }

    private bool StartCaptureForSelectedDevice()
    {
        string? deviceId;
        string? deviceName;
        lock (_gate)
        {
            deviceId = _selectedAudioDeviceId;
            deviceName = _audioDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.Ordinal))?.FriendlyName;
        }

        return _capture.Start(deviceId, deviceName);
    }

    private Task StopCaptureAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                _capture.Stop();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AddLog(LogLevel.Warning, $"Error stopping audio capture: {ex.Message}");
            }
        });
    }

    // ---- Connection -------------------------------------------------------

    /// <summary>
    /// Resolves the target, starts loopback capture on the selected output device,
    /// then connects/handshakes. On failure capture is stopped again. Capture
    /// failures are non-fatal: the stream still runs with SILENCE keepalives.
    /// </summary>
    public async Task<ConnectResult> ConnectAsync()
    {
        CancellationTokenSource cts;
        CancellationToken token;
        string targetText;
        lock (_gate)
        {
            if (_disposed)
            {
                return ConnectResult.Fail("Application is shutting down.");
            }

            if (_connectInProgress || _disconnectInProgress)
            {
                return ConnectResult.Fail("A connection operation is already in progress.");
            }

            if (_session.GetSnapshot().Phase != ConnectionPhase.Idle)
            {
                return ConnectResult.Fail("Already connected or connecting.");
            }

            _connectInProgress = true;
            _connectCts?.Dispose();
            cts = new CancellationTokenSource();
            _connectCts = cts;
            token = cts.Token;
            targetText = _targetText.Trim();
            _localStatusMessage = null;
            _localStatusIsError = false;
        }

        bool sessionAttemptStarted = false;
        try
        {
            if (targetText.Length == 0)
            {
                string message = "Enter a receiver IP address or pick a discovered device first.";
                AddLog(LogLevel.Warning, message);
                SetLocalStatus(message, isError: true);
                return ConnectResult.Fail(message);
            }

            (IPAddress? address, string? error) = await NetworkAddressing.ResolveTargetAsync(targetText, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (address is null)
            {
                string message = error ?? "Invalid receiver address.";
                AddLog(LogLevel.Error, message);
                SetLocalStatus(message, isError: true);
                return ConnectResult.Fail(message);
            }

            SessionTarget target = BuildTarget(address);

            bool captureStarted = await Task.Run(StartCaptureForSelectedDevice, token).ConfigureAwait(false);
            if (!captureStarted)
            {
                AddLog(LogLevel.Warning, "Audio capture is unavailable; the audio stream will carry silence keepalive packets until capture can start.");
            }

            token.ThrowIfCancellationRequested();
            sessionAttemptStarted = true;
            ConnectResult result = await _session.ConnectAsync(target, GetSelectedMode(), token).ConfigureAwait(false);

            if (!result.Success)
            {
                await StopCaptureAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    _wasActive = false;
                }

                if (result.Cancelled)
                {
                    lock (_gate)
                    {
                        if (string.IsNullOrEmpty(_localStatusMessage))
                        {
                            _localStatusMessage = "Connection cancelled.";
                            _localStatusIsError = false;
                        }
                    }
                }
                else
                {
                    // The session already logged the detailed error and set its status.
                    lock (_gate)
                    {
                        _localStatusMessage = null;
                        _localStatusIsError = false;
                    }
                }

                return result;
            }

            lock (_gate)
            {
                _localStatusMessage = null;
                _localStatusIsError = false;
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            if (!sessionAttemptStarted)
            {
                AddLog(LogLevel.Info, "Connection cancelled.");
            }

            await StopCaptureAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _wasActive = false;
                if (string.IsNullOrEmpty(_localStatusMessage))
                {
                    _localStatusMessage = "Connection cancelled.";
                    _localStatusIsError = false;
                }
            }

            return ConnectResult.Fail("Connection cancelled.", true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string message = $"Connection failed: {ex.Message}";
            AddLog(LogLevel.Error, message);
            await StopCaptureAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _wasActive = false;
                _localStatusMessage = message;
                _localStatusIsError = true;
            }

            if (sessionAttemptStarted)
            {
                try
                {
                    await _session.DisconnectAsync("shutdown", 800).ConfigureAwait(false);
                }
                catch (Exception disconnectEx) when (disconnectEx is not OutOfMemoryException)
                {
                    AddLog(LogLevel.Warning, $"Error while cleaning up the failed connection: {disconnectEx.Message}");
                }
            }

            return ConnectResult.Fail(message);
        }
        finally
        {
            lock (_gate)
            {
                _connectInProgress = false;
                if (ReferenceEquals(_connectCts, cts))
                {
                    _connectCts = null;
                }
            }

            cts.Dispose();
        }
    }

    /// <summary>Gracefully disconnects (bye), stops capture and waits for cleanup. Safe to call while connecting.</summary>
    public Task DisconnectAsync(string reason = "userStopped") => DisconnectCoreAsync(reason);

    private async Task DisconnectCoreAsync(string reason)
    {
        lock (_gate)
        {
            if (_disconnectInProgress)
            {
                return;
            }

            _disconnectInProgress = true;
            CancelConnectLocked();
            _localStatusMessage = null;
            _localStatusIsError = false;
        }

        try
        {
            await _session.DisconnectAsync(reason, 2500).ConfigureAwait(false);
            await StopCaptureAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _wasActive = false;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AddLog(LogLevel.Error, $"Error while disconnecting: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                _disconnectInProgress = false;
            }
        }
    }

    // ---- Mode / gain / mute / target --------------------------------------

    /// <summary>
    /// Idle: selects the preferred mode for the next connection. Connected: sends
    /// setMode and returns immediately; the UI follows the pending/current state
    /// from snapshots. Disabled while a switch is already pending.
    /// </summary>
    public async Task<ModeSwitchRequestResult> SelectModeAsync(AudioMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            return new ModeSwitchRequestResult(false, "Unknown audio mode.");
        }

        SessionSnapshot snapshot = _session.GetSnapshot();
        switch (snapshot.Phase)
        {
            case ConnectionPhase.Connected:
                return await _session.RequestModeSwitchAsync(mode).ConfigureAwait(false);
            case ConnectionPhase.SwitchingMode:
                return new ModeSwitchRequestResult(false, "A mode switch is already in progress.");
            case ConnectionPhase.Connecting:
            case ConnectionPhase.Handshaking:
                return new ModeSwitchRequestResult(false, "Wait until the handshake finishes before changing modes.");
            default:
                lock (_gate)
                {
                    _selectedMode = mode;
                }

                return new ModeSwitchRequestResult(true, $"Selected {ModeSpecs.NameOf(mode)} for the next connection.");
        }
    }

    /// <summary>Software gain 0..200% applied before PCM encoding.</summary>
    public void SetGainPercent(double percent)
    {
        if (double.IsNaN(percent))
        {
            percent = 100.0;
        }

        percent = Math.Clamp(percent, 0.0, 200.0);
        float gain = (float)(percent / 100.0);
        lock (_gate)
        {
            _gainPercent = gain * 100f;
        }

        _session.SetGain(gain);
    }

    public void SetMuted(bool muted)
    {
        bool changed;
        lock (_gate)
        {
            changed = _muted != muted;
            _muted = muted;
        }

        _session.SetMuted(muted);
        if (changed)
        {
            AddLog(LogLevel.Info, muted ? "Output muted: sending zero PCM with the SILENCE flag." : "Output unmuted.");
        }
    }

    public void SetTargetText(string? text)
    {
        lock (_gate)
        {
            _targetText = (text ?? string.Empty).Trim();
        }
    }

    // ---- Snapshot ----------------------------------------------------------

    public AppSnapshot GetSnapshot()
    {
        SessionSnapshot session = _session.GetSnapshot();
        bool active = session.Phase != ConnectionPhase.Idle;
        bool connected = session.Phase is ConnectionPhase.Connected or ConnectionPhase.SwitchingMode;

        bool captureShouldStop = false;
        lock (_gate)
        {
            if (_wasActive && !active)
            {
                _wasActive = false;
                captureShouldStop = true;
            }
            else if (active)
            {
                _wasActive = true;
            }

            if (active)
            {
                // Keep the preferred-mode selection in sync with the effective mode
                // (receiver-initiated switches included) so the next session starts
                // in the mode the user last experienced.
                _selectedMode = session.CurrentMode;
            }
        }

        if (captureShouldStop)
        {
            _ = StopCaptureAsync();
        }

        IReadOnlyList<DiscoveredDevice> devices = _registry.GetSnapshot(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        CaptureSnapshot capture = _capture.GetSnapshot();

        AudioMode selectedMode;
        bool canConnect;
        bool canDisconnect;
        bool discoveryStarted;
        string targetText;
        float gainPercent;
        bool muted;
        IReadOnlyList<CaptureDeviceInfo> audioDevices;
        string? audioDevicesError;
        string? selectedDeviceId;
        string? selectedDeviceName;
        string? defaultDeviceId;
        string? localStatus;
        bool localStatusError;

        lock (_gate)
        {
            selectedMode = _selectedMode;
            canConnect = !active && !_connectInProgress && !_disconnectInProgress && !_disposed;
            canDisconnect = (active || _connectInProgress) && !_disconnectInProgress;
            discoveryStarted = _discoveryStarted;
            targetText = _targetText;
            gainPercent = _gainPercent;
            muted = _muted;
            audioDevices = _audioDevices;
            audioDevicesError = _audioDevicesError;
            selectedDeviceId = _selectedAudioDeviceId;
            defaultDeviceId = _defaultAudioDeviceId;
            selectedDeviceName = audioDevices.FirstOrDefault(d => string.Equals(d.Id, selectedDeviceId, StringComparison.Ordinal))?.FriendlyName;
            localStatus = _localStatusMessage;
            localStatusError = _localStatusIsError;
        }

        string statusMessage;
        bool statusIsError;
        if (active)
        {
            statusMessage = session.StatusMessage ?? session.Phase switch
            {
                ConnectionPhase.Connecting => "Connecting...",
                ConnectionPhase.Handshaking => "Handshaking...",
                ConnectionPhase.SwitchingMode => "Switching mode...",
                _ => "Connected.",
            };
            statusIsError = session.StatusIsError;
        }
        else if (!string.IsNullOrEmpty(localStatus))
        {
            statusMessage = localStatus!;
            statusIsError = localStatusError;
        }
        else if (!string.IsNullOrEmpty(session.StatusMessage))
        {
            statusMessage = session.StatusMessage!;
            statusIsError = session.StatusIsError;
        }
        else
        {
            statusMessage = "Ready - select a receiver or enter its IP address.";
            statusIsError = false;
        }

        string receiverName = session.ReceiverName ?? (session.ReceiverIp is { Length: > 0 } ip ? ip : "No receiver selected");
        AudioMode displayMode = active ? session.CurrentMode : selectedMode;

        return new AppSnapshot(
            session,
            devices,
            audioDevices,
            defaultDeviceId,
            selectedDeviceId,
            selectedDeviceName,
            audioDevicesError,
            selectedMode,
            displayMode,
            active ? session.PendingTargetMode : null,
            active,
            connected,
            canConnect,
            canDisconnect,
            session.Phase == ConnectionPhase.Connected,
            targetText,
            gainPercent,
            muted,
            capture,
            receiverName,
            session.ReceiverIp,
            session.ReceiverStats,
            session.LocalStats,
            session.SendBitrateBps,
            statusMessage,
            statusIsError,
            discoveryStarted);
    }

    // ---- Shutdown ----------------------------------------------------------

    public async ValueTask DisposeAsync()
    {
        bool alreadyDisposed;
        lock (_gate)
        {
            alreadyDisposed = _disposed;
            _disposed = true;
            CancelConnectLocked();
        }

        if (alreadyDisposed)
        {
            return;
        }

        try
        {
            await DisconnectCoreAsync("shutdown").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AddLog(LogLevel.Warning, $"Shutdown error while disconnecting: {ex.Message}");
        }

        try
        {
            await _discovery.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AddLog(LogLevel.Warning, $"Shutdown error while stopping discovery: {ex.Message}");
        }

        try
        {
            await _session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AddLog(LogLevel.Warning, $"Shutdown error while stopping the session: {ex.Message}");
        }

        try
        {
            _capture.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AddLog(LogLevel.Warning, $"Shutdown error while stopping audio capture: {ex.Message}");
        }
    }

    // ---- Helpers -----------------------------------------------------------

    private SessionTarget BuildTarget(IPAddress address)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        IReadOnlyList<DiscoveredDevice> devices = _registry.GetSnapshot(nowMs);
        foreach (DiscoveredDevice device in devices)
        {
            if (device.Address.Equals(address))
            {
                return new SessionTarget(address, device.ControlPort, device.AudioPort, device.DeviceId, device.DeviceName, FromDiscovery: true);
            }
        }

        return new SessionTarget(
            address,
            ProtocolConstants.ControlTcpPort,
            ProtocolConstants.AudioUdpPort,
            ReceiverDeviceId: null,
            ReceiverName: null,
            FromDiscovery: false);
    }

    private AudioMode GetSelectedMode()
    {
        lock (_gate)
        {
            return _selectedMode;
        }
    }

    private void SetLocalStatus(string message, bool isError)
    {
        lock (_gate)
        {
            _localStatusMessage = message;
            _localStatusIsError = isError;
        }
    }

    private void CancelConnectLocked()
    {
        try
        {
            _connectCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already completed and disposed.
        }
    }

    private void AddLog(LogLevel level, string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        var entry = new LogEntry(DateTimeOffset.Now, level, message);
        Action<LogEntry>? handler = LogAdded;
        if (handler is not null)
        {
            try
            {
                handler(entry);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A misbehaving log subscriber must never break networking or capture.
            }
        }

        try
        {
            _logSink(entry);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Logging is best effort.
        }
    }
}
