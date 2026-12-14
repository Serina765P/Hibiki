using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LanSpeaker.Protocol;

namespace LanSpeaker.Net;

/// <summary>
/// Broadcasts discovery requests every 2000 ms to 255.255.255.255 and each active
/// interface's directed broadcast address, and receives unicast announces on the
/// same ephemeral UDP socket. Malformed or unknown datagrams are silently ignored;
/// network failures are logged and never crash the app.
/// </summary>
public sealed class DiscoveryClient : IAsyncDisposable
{
    private const long ErrorLogThrottleMs = 10_000;

    private readonly object _gate = new();
    private readonly DeviceRegistry _registry;
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly Action<LogLevel, string> _log;
    private readonly Func<long> _nowMs;

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _sendTask;
    private Task? _receiveTask;
    private bool _started;
    private bool _disposed;

    public DiscoveryClient(
        DeviceRegistry registry,
        string deviceId,
        string deviceName,
        Action<LogLevel, string> log,
        Func<long>? nowMs = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _deviceId = deviceId ?? throw new ArgumentNullException(nameof(deviceId));
        _deviceName = deviceName ?? throw new ArgumentNullException(nameof(deviceName));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>Starts the send/receive loops. Returns false (with a log entry) when the socket cannot be bound.</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_started)
            {
                return true;
            }

            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                udp.EnableBroadcast = true;
                _udp = udp;
                _cts = new CancellationTokenSource();
                _started = true;
                CancellationToken token = _cts.Token;
                _sendTask = Task.Run(() => SendLoopAsync(token), CancellationToken.None);
                _receiveTask = Task.Run(() => ReceiveLoopAsync(token), CancellationToken.None);
                _log(LogLevel.Info, $"Discovery started (UDP {ProtocolConstants.DiscoveryUdpPort}, broadcast every {ProtocolConstants.DiscoveryRequestIntervalMs} ms).");
                return true;
            }
            catch (SocketException ex)
            {
                CleanupLocked();
                _log(LogLevel.Warning, $"Discovery could not start: {ex.Message}. Manual IP connection is still available.");
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CleanupLocked();
                _log(LogLevel.Warning, $"Discovery could not start: {ex.Message}. Manual IP connection is still available.");
                return false;
            }
        }
    }

    public async Task StopAsync()
    {
        Task? sendTask;
        Task? receiveTask;
        lock (_gate)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            try
            {
                _cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already torn down.
            }

            CloseSocketLocked();
            sendTask = _sendTask;
            receiveTask = _receiveTask;
            _sendTask = null;
            _receiveTask = null;
        }

        await AwaitQuietlyAsync(sendTask).ConfigureAwait(false);
        await AwaitQuietlyAsync(receiveTask).ConfigureAwait(false);

        lock (_gate)
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _disposed = true;
            _udp = null;
        }
    }

    private static async Task AwaitQuietlyAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Expected during shutdown.
        }
        catch (SocketException)
        {
            // Expected during shutdown.
        }
    }

    private void CloseSocketLocked()
    {
        UdpClient? udp = _udp;
        _udp = null;
        if (udp is null)
        {
            return;
        }

        try
        {
            udp.Close();
            udp.Dispose();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Best-effort close.
        }
    }

    private void CleanupLocked()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore.
        }

        CloseSocketLocked();
        _cts?.Dispose();
        _cts = null;
        _started = false;
    }

    private async Task SendLoopAsync(CancellationToken token)
    {
        long lastErrorLog = long.MinValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                UdpClient? udp = _udp;
                if (udp is null)
                {
                    break;
                }

                string requestId = Guid.NewGuid().ToString("D");
                byte[] datagram = DiscoveryMessageCodec.BuildDiscoverBytes(_deviceId, _deviceName, requestId);
                IReadOnlyList<IPAddress> targets = NetworkAddressing.GetBroadcastTargets();
                int sent = 0;
                Exception? lastError = null;
                foreach (IPAddress target in targets)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await udp.SendAsync(datagram, datagram.Length, new IPEndPoint(target, ProtocolConstants.DiscoveryUdpPort)).ConfigureAwait(false);
                        sent++;
                    }
                    catch (SocketException ex)
                    {
                        lastError = ex;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }

                if (sent == 0 && lastError is not null)
                {
                    long now = _nowMs();
                    if (lastErrorLog == long.MinValue || now - lastErrorLog >= ErrorLogThrottleMs)
                    {
                        lastErrorLog = now;
                        _log(LogLevel.Warning, $"Discovery broadcast failed on all interfaces ({lastError.Message}). Manual IP connection is still available.");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or InvalidOperationException or ArgumentException)
            {
                long now = _nowMs();
                if (lastErrorLog == long.MinValue || now - lastErrorLog >= ErrorLogThrottleMs)
                {
                    lastErrorLog = now;
                    _log(LogLevel.Warning, $"Discovery broadcast failed: {ex.Message}. Manual IP connection is still available.");
                }
            }

            try
            {
                await Task.Delay(ProtocolConstants.DiscoveryRequestIntervalMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        long lastErrorLog = long.MinValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                UdpClient? udp = _udp;
                if (udp is null)
                {
                    break;
                }

                UdpReceiveResult result = await udp.ReceiveAsync(token).ConfigureAwait(false);
                if (result.Buffer.Length == 0)
                {
                    continue;
                }

                // Invalid datagrams (wrong magic/type/version/ports/modes/fields,
                // truncated JSON, garbage bytes) are ignored silently per §3.
                if (!DiscoveryMessageCodec.TryParseAnnounce(result.Buffer, out DiscoveryAnnounce? announce, out _) || announce is null)
                {
                    continue;
                }

                DeviceUpdateResult update = _registry.ApplyAnnounce(announce, result.RemoteEndPoint.Address, _nowMs());
                if (update == DeviceUpdateResult.Added)
                {
                    _log(
                        LogLevel.Success,
                        $"Discovered receiver '{announce.DeviceName}' at {result.RemoteEndPoint.Address} ({(announce.IsStreaming ? "busy" : "available")}).");
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex)
            {
                long now = _nowMs();
                if (lastErrorLog == long.MinValue || now - lastErrorLog >= ErrorLogThrottleMs)
                {
                    lastErrorLog = now;
                    _log(LogLevel.Warning, $"Discovery receive error: {ex.Message}.");
                }

                try
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Defensive: a malformed packet must never terminate discovery.
                long now = _nowMs();
                if (lastErrorLog == long.MinValue || now - lastErrorLog >= ErrorLogThrottleMs)
                {
                    lastErrorLog = now;
                    _log(LogLevel.Warning, $"Ignored unexpected discovery datagram error: {ex.Message}.");
                }
            }
        }
    }
}
