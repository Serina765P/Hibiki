using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LanSpeaker.Audio;

public sealed record CaptureSnapshot(bool Running, string? DeviceName, string? FormatDescription, string? LastError);

/// <summary>
/// Owns a single <see cref="WasapiLoopbackCapture"/> on the selected render
/// endpoint. Raw loopback bytes are converted to 48 kHz stereo float and pushed
/// into the shared <see cref="AudioSampleQueue"/>; the sender clock keeps emitting
/// packets (with SILENCE) even when the capture stops delivering data.
/// Stop/dispose always tears the capture thread down so no ghost process or
/// orphaned audio thread is left behind.
/// </summary>
public sealed class LoopbackCaptureService : IDisposable
{
    private readonly object _gate = new();
    private readonly AudioSampleQueue _output;
    private readonly Action<LogLevel, string> _log;

    private volatile WasapiLoopbackCapture? _capture;
    private volatile CapturePipeline? _pipeline;
    private MMDevice? _device;
    private volatile bool _running;
    private volatile bool _stopping;
    private string? _deviceName;
    private CaptureFormat? _activeFormat;
    private string? _lastError;
    private bool _disposed;
    private long _lastDataErrorLogMs;

    public LoopbackCaptureService(AudioSampleQueue output, Action<LogLevel, string> log)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public bool IsRunning => _running;

    public string? LastError => _lastError;

    public CaptureSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new CaptureSnapshot(_running, _deviceName, _activeFormat?.Description, _lastError);
        }
    }

    /// <summary>
    /// Starts loopback capture for the given WASAPI render endpoint ID. Returns
    /// false (with <see cref="LastError"/> and a log entry) when the device cannot
    /// be opened or its format is unsupported; the stream still runs with silence.
    /// </summary>
    public bool Start(string? deviceId, string? displayName)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            string message = "No audio output device is selected; audio capture is unavailable (sending silence keepalive packets).";
            lock (_gate)
            {
                _lastError = message;
                _running = false;
            }

            _log(LogLevel.Warning, message);
            return false;
        }

        Stop();

        MMDevice? device = null;
        WasapiLoopbackCapture? capture = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDevice(deviceId);
            capture = new WasapiLoopbackCapture(device);
            WaveFormat waveFormat = capture.WaveFormat;
            CaptureFormat format = CaptureFormat.FromWaveFormat(waveFormat);
            var pipeline = new CapturePipeline(format, _output);
            string resolvedName = string.IsNullOrWhiteSpace(displayName) ? SafeFriendlyName(device) : displayName!.Trim();

            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;

            lock (_gate)
            {
                if (_disposed)
                {
                    capture.DataAvailable -= OnDataAvailable;
                    capture.RecordingStopped -= OnRecordingStopped;
                    capture.Dispose();
                    device.Dispose();
                    return false;
                }

                _capture = capture;
                _device = device;
                _pipeline = pipeline;
                _deviceName = resolvedName;
                _activeFormat = format;
                _lastError = null;
                _stopping = false;
                _running = true;
            }

            capture.StartRecording();
            _log(LogLevel.Info, $"Audio capture started: {resolvedName} ({format.Description}).");
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string message = DescribeStartFailure(ex, displayName);
            if (capture is not null)
            {
                capture.DataAvailable -= OnDataAvailable;
                capture.RecordingStopped -= OnRecordingStopped;
                try
                {
                    capture.Dispose();
                }
                catch (Exception cleanupEx) when (cleanupEx is COMException or InvalidOperationException or ObjectDisposedException)
                {
                    // Best-effort cleanup after a failed start.
                }
            }

            try
            {
                device?.Dispose();
            }
            catch (Exception cleanupEx) when (cleanupEx is COMException or ObjectDisposedException)
            {
                // Best-effort cleanup after a failed start.
            }

            lock (_gate)
            {
                _capture = null;
                _device = null;
                _pipeline = null;
                _deviceName = null;
                _activeFormat = null;
                _lastError = message;
                _running = false;
                _stopping = false;
            }

            _log(LogLevel.Warning, message);
            return false;
        }
    }

    /// <summary>
    /// Stops capture and joins NAudio's capture thread. Safe to call repeatedly.
    /// Any pending RecordingStopped callback from this capture is ignored.
    /// </summary>
    public void Stop()
    {
        WasapiLoopbackCapture? capture;
        MMDevice? device;
        lock (_gate)
        {
            capture = _capture;
            device = _device;
            _stopping = true;
            _capture = null;
            _device = null;
            _pipeline = null;
            _running = false;
        }

        if (capture is not null)
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
            try
            {
                capture.StopRecording();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
            {
                // Capture may already have stopped (device removed); disposal below still runs.
            }

            try
            {
                capture.Dispose();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
            {
                // Best-effort shutdown; the capture thread is a background thread.
            }
        }

        if (device is not null)
        {
            try
            {
                device.Dispose();
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException)
            {
                // Best-effort shutdown.
            }
        }

        _stopping = false;
        _output.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_stopping || !ReferenceEquals(sender, _capture))
        {
            return;
        }

        CapturePipeline? pipeline = _pipeline;
        if (pipeline is null || e.BytesRecorded <= 0)
        {
            return;
        }

        try
        {
            int byteCount = Math.Min(e.BytesRecorded, e.Buffer.Length);
            pipeline.Process(e.Buffer.AsSpan(0, byteCount));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Never let a conversion problem kill the audio callback; keep the
            // sender clock running with silence and report at most once per 5 s.
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastDataErrorLogMs) >= 5000)
            {
                Interlocked.Exchange(ref _lastDataErrorLogMs, now);
                _log(LogLevel.Warning, $"Audio capture processing error: {ex.Message}");
            }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        // Ignore our own intentional stops and stale callbacks from an old capture.
        if (_stopping || !ReferenceEquals(sender, _capture))
        {
            return;
        }

        _running = false;
        string message = e.Exception is null
            ? "Audio capture stopped unexpectedly; sending silence keepalive packets."
            : $"Audio capture stopped: {e.Exception.Message}. Sending silence keepalive packets.";
        lock (_gate)
        {
            _lastError = message;
            _activeFormat = null;
        }

        _log(LogLevel.Warning, message);
    }

    private static string SafeFriendlyName(MMDevice device)
    {
        try
        {
            string? name = device.FriendlyName;
            return string.IsNullOrWhiteSpace(name) ? "Selected output device" : name.Trim();
        }
        catch (COMException)
        {
            return "Selected output device";
        }
    }

    private static string DescribeStartFailure(Exception ex, string? displayName)
    {
        string target = string.IsNullOrWhiteSpace(displayName) ? "the selected audio device" : $"'{displayName!.Trim()}'";
        return ex switch
        {
            NotSupportedException => $"Unsupported audio output format on {target}: {ex.Message} Audio capture is unavailable; sending silence keepalive packets.",
            COMException => $"Could not open {target} for loopback capture ({ex.Message}). The device may be disconnected or in use; sending silence keepalive packets.",
            InvalidOperationException => $"Could not start audio capture on {target}: {ex.Message} Sending silence keepalive packets.",
            _ => $"Could not start audio capture on {target}: {ex.Message} Sending silence keepalive packets.",
        };
    }
}
