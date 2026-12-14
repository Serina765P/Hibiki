using System;
using System.Collections.Generic;
using System.Net;
using LanSpeaker.Protocol;

namespace LanSpeaker.Net;

/// <summary>A receiver announced via UDP discovery. The IP is always the datagram source address.</summary>
public sealed record DiscoveredDevice(
    string DeviceId,
    string DeviceName,
    IPAddress Address,
    int ControlPort,
    int AudioPort,
    string State,
    IReadOnlyList<string> Modes,
    string RequestId,
    long LastSeenMs)
{
    public bool IsStreaming => string.Equals(State, ProtocolConstants.StateStreaming, StringComparison.Ordinal);

    public string IpAddressText => Address.ToString();
}

public enum DeviceUpdateResult
{
    Rejected,
    Added,
    Updated,
}

/// <summary>
/// Pure, thread-safe discovery device table: deduplicates by deviceId, refreshes
/// lastSeen, and expires entries 7 s after their last announce (§3).
/// </summary>
public sealed class DeviceRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DiscoveredDevice> _devices = new(StringComparer.Ordinal);
    private readonly long _expiryMs;

    public DeviceRegistry(long expiryMs = ProtocolConstants.DeviceExpiryMs)
    {
        if (expiryMs < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(expiryMs), expiryMs, "Expiry must be positive.");
        }

        _expiryMs = expiryMs;
    }

    public long ExpiryMs => _expiryMs;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _devices.Count;
            }
        }
    }

    /// <summary>
    /// Applies a parsed announce. Invalid announces (which should already have been
    /// rejected by the codec) are rejected defensively; the source address is used
    /// as the device IP regardless of any value claimed in the JSON.
    /// </summary>
    public DeviceUpdateResult ApplyAnnounce(DiscoveryAnnounce? announce, IPAddress? sourceAddress, long nowMs)
    {
        if (!DiscoveryMessageCodec.IsValidAnnounce(announce) || sourceAddress is null || sourceAddress.Equals(IPAddress.Any))
        {
            return DeviceUpdateResult.Rejected;
        }

        string deviceId = announce!.DeviceId;
        lock (_gate)
        {
            var device = new DiscoveredDevice(
                announce.DeviceId,
                announce.DeviceName,
                sourceAddress,
                announce.ControlPort,
                announce.AudioPort,
                announce.State,
                announce.Modes,
                announce.RequestId,
                nowMs);

            if (_devices.ContainsKey(deviceId))
            {
                _devices[deviceId] = device;
                return DeviceUpdateResult.Updated;
            }

            _devices[deviceId] = device;
            return DeviceUpdateResult.Added;
        }
    }

    /// <summary>Removes entries whose last announce is at least <see cref="ExpiryMs"/> old.</summary>
    public int RemoveExpired(long nowMs)
    {
        lock (_gate)
        {
            return RemoveExpiredLocked(nowMs);
        }
    }

    /// <summary>Returns the non-expired devices sorted by name, then IP, then deviceId.</summary>
    public IReadOnlyList<DiscoveredDevice> GetSnapshot(long nowMs)
    {
        lock (_gate)
        {
            RemoveExpiredLocked(nowMs);
            var result = new List<DiscoveredDevice>(_devices.Values);
            result.Sort(static (a, b) =>
            {
                int byName = string.Compare(a.DeviceName, b.DeviceName, StringComparison.OrdinalIgnoreCase);
                if (byName != 0)
                {
                    return byName;
                }

                int byIp = string.CompareOrdinal(a.IpAddressText, b.IpAddressText);
                if (byIp != 0)
                {
                    return byIp;
                }

                return string.CompareOrdinal(a.DeviceId, b.DeviceId);
            });
            return result;
        }
    }

    public bool TryGet(string deviceId, long nowMs, out DiscoveredDevice? device)
    {
        lock (_gate)
        {
            if (_devices.TryGetValue(deviceId, out DiscoveredDevice? found) && nowMs - found.LastSeenMs < _expiryMs)
            {
                device = found;
                return true;
            }

            device = null;
            return false;
        }
    }

    public bool Remove(string deviceId)
    {
        lock (_gate)
        {
            return _devices.Remove(deviceId);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _devices.Clear();
        }
    }

    private int RemoveExpiredLocked(long nowMs)
    {
        var expired = new List<string>();
        foreach (KeyValuePair<string, DiscoveredDevice> pair in _devices)
        {
            if (nowMs - pair.Value.LastSeenMs >= _expiryMs)
            {
                expired.Add(pair.Key);
            }
        }

        foreach (string id in expired)
        {
            _devices.Remove(id);
        }

        return expired.Count;
    }
}
