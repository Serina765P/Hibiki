using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using LanSpeaker.Net;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class DeviceRegistryTests
{
    private static readonly IPAddress SourceA = IPAddress.Parse("192.168.1.50");
    private static readonly IPAddress SourceB = IPAddress.Parse("192.168.1.51");

    private static DiscoveryAnnounce Announce(
        string deviceId = "android-8f3c2a1b4d5e6f70",
        string deviceName = "Pixel Tablet",
        string state = "listening",
        int controlPort = 47821,
        int audioPort = 47822,
        string[]? modes = null,
        string requestId = "req-1")
    {
        return new DiscoveryAnnounce(
            deviceId,
            deviceName,
            controlPort,
            audioPort,
            state,
            modes ?? new[] { "low", "balanced", "music" },
            requestId);
    }

    [Fact]
    public void ApplyAnnounce_AddsDeviceUsingSourceAddressAsIp()
    {
        var registry = new DeviceRegistry();

        DeviceUpdateResult result = registry.ApplyAnnounce(Announce(), SourceA, 1000);

        Assert.Equal(DeviceUpdateResult.Added, result);
        Assert.Equal(1, registry.Count);

        IReadOnlyList<DiscoveredDevice> snapshot = registry.GetSnapshot(1000);
        DiscoveredDevice device = Assert.Single(snapshot);
        Assert.Equal("android-8f3c2a1b4d5e6f70", device.DeviceId);
        Assert.Equal("Pixel Tablet", device.DeviceName);
        Assert.Equal(SourceA, device.Address);
        Assert.Equal("192.168.1.50", device.IpAddressText);
        Assert.Equal(47821, device.ControlPort);
        Assert.Equal(47822, device.AudioPort);
        Assert.Equal("listening", device.State);
        Assert.False(device.IsStreaming);
        Assert.Equal(new[] { "low", "balanced", "music" }, device.Modes);
        Assert.Equal("req-1", device.RequestId);
        Assert.Equal(1000, device.LastSeenMs);
        Assert.True(registry.TryGet(device.DeviceId, 1000, out DiscoveredDevice? found));
        Assert.Equal(device.DeviceId, found!.DeviceId);
    }

    [Fact]
    public void ApplyAnnounce_DeduplicatesByDeviceIdAndRefreshesFields()
    {
        var registry = new DeviceRegistry();
        registry.ApplyAnnounce(Announce(), SourceA, 1000);

        DeviceUpdateResult update = registry.ApplyAnnounce(
            Announce(deviceName: "Living Room Tablet", state: "streaming", requestId: "req-2"),
            SourceB,
            3000);

        Assert.Equal(DeviceUpdateResult.Updated, update);
        Assert.Equal(1, registry.Count);

        DiscoveredDevice device = Assert.Single(registry.GetSnapshot(3000));
        Assert.Equal("Living Room Tablet", device.DeviceName);
        Assert.True(device.IsStreaming);
        Assert.Equal("streaming", device.State);
        Assert.Equal(SourceB, device.Address);
        Assert.Equal("192.168.1.51", device.IpAddressText);
        Assert.Equal("req-2", device.RequestId);
        Assert.Equal(3000, device.LastSeenMs);
    }

    [Fact]
    public void DeviceExpiresAtSevenSecondsWithoutRefresh()
    {
        var registry = new DeviceRegistry();
        registry.ApplyAnnounce(Announce(), SourceA, 1000);

        Assert.Single(registry.GetSnapshot(1000 + 6999)); // 6999 ms old: still present
        Assert.Empty(registry.GetSnapshot(1000 + 7000));  // 7000 ms old: expired
        Assert.Equal(0, registry.Count);
        Assert.False(registry.TryGet("android-8f3c2a1b4d5e6f70", 8000, out _));

        // Refresh brings it back.
        Assert.Equal(DeviceUpdateResult.Added, registry.ApplyAnnounce(Announce(requestId: "req-refresh"), SourceA, 9000));
        Assert.Equal(DeviceUpdateResult.Updated, registry.ApplyAnnounce(Announce(requestId: "req-2"), SourceA, 10_000));
        Assert.Single(registry.GetSnapshot(10_000 + 6999));
        Assert.Empty(registry.GetSnapshot(10_000 + 7000));
    }

    [Fact]
    public void DeviceStaysListedWhileAnnouncesKeepArrivingEveryTwoSeconds()
    {
        var registry = new DeviceRegistry();
        long now = 0;
        for (int i = 0; i < 6; i++)
        {
            registry.ApplyAnnounce(Announce(requestId: $"req-{i}"), SourceA, now);
            Assert.Single(registry.GetSnapshot(now + 1999));
            now += 2000;
        }

        long lastSeen = now - 2000;
        Assert.Single(registry.GetSnapshot(lastSeen + 6999));
        Assert.Empty(registry.GetSnapshot(lastSeen + 7000));
        Assert.Equal(0, registry.Count); // snapshot pruning keeps the dictionary clean
    }

    [Fact]
    public void RemoveExpired_ReturnsNumberOfRemovedDevices()
    {
        var registry = new DeviceRegistry(expiryMs: 100);
        registry.ApplyAnnounce(Announce(deviceId: "a"), SourceA, 0);
        registry.ApplyAnnounce(Announce(deviceId: "b"), SourceB, 50);

        Assert.Equal(0, registry.RemoveExpired(99));
        Assert.Equal(2, registry.Count);
        Assert.Equal(1, registry.RemoveExpired(100));
        Assert.Equal(1, registry.Count);
        Assert.Equal(1, registry.RemoveExpired(150));
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void Snapshot_IsSortedByDeviceNameThenIpThenId()
    {
        var registry = new DeviceRegistry();
        registry.ApplyAnnounce(Announce(deviceId: "id-pixel", deviceName: "Pixel", requestId: "r"), IPAddress.Parse("192.168.1.50"), 1000);
        registry.ApplyAnnounce(Announce(deviceId: "id-alpha-2", deviceName: "Alpha", requestId: "r"), IPAddress.Parse("192.168.1.20"), 1000);
        registry.ApplyAnnounce(Announce(deviceId: "id-alpha-1", deviceName: "alpha", requestId: "r"), IPAddress.Parse("192.168.1.10"), 1000);
        registry.ApplyAnnounce(Announce(deviceId: "id-alpha-3", deviceName: "ALPHA", requestId: "r"), IPAddress.Parse("192.168.1.10"), 1000);

        IReadOnlyList<DiscoveredDevice> snapshot = registry.GetSnapshot(2000);

        Assert.Equal(4, snapshot.Count);
        // Names compare case-insensitively; ties sort by IP, then deviceId.
        Assert.Equal(new[] { "alpha", "ALPHA", "Alpha", "Pixel" }, snapshot.Select(d => d.DeviceName).ToArray());
        Assert.Equal(new[] { "192.168.1.10", "192.168.1.10", "192.168.1.20", "192.168.1.50" }, snapshot.Select(d => d.IpAddressText).ToArray());
        // Same name and same IP -> deterministic by deviceId.
        Assert.Equal(new[] { "id-alpha-1", "id-alpha-3" }, snapshot.Take(2).Select(d => d.DeviceId).ToArray());
    }

    [Fact]
    public void UnknownExtraModesFromAnnounce_ArePreserved()
    {
        var registry = new DeviceRegistry();
        string[] modes = { "low", "balanced", "music", "studio" };
        registry.ApplyAnnounce(Announce(modes: modes), SourceA, 1000);

        DiscoveredDevice device = Assert.Single(registry.GetSnapshot(1000));
        Assert.Equal(modes, device.Modes);
    }

    [Fact]
    public void InvalidAnnounces_AreRejectedWithoutChangingTheTable()
    {
        var registry = new DeviceRegistry();
        registry.ApplyAnnounce(Announce(), SourceA, 1000);

        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(null, SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(), null, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(), IPAddress.Any, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(controlPort: 47820), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(audioPort: 47823), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(state: "idle"), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(modes: Array.Empty<string>()), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(modes: new[] { "low", "balanced" }), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(deviceId: ""), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(deviceId: new string('a', 65)), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(deviceName: ""), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(deviceName: new string('n', 81)), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(requestId: ""), SourceA, 2000));
        Assert.Equal(DeviceUpdateResult.Rejected, registry.ApplyAnnounce(Announce(requestId: new string('r', 65)), SourceA, 2000));

        Assert.Equal(1, registry.Count);
        DiscoveredDevice device = Assert.Single(registry.GetSnapshot(2000));
        Assert.Equal(1000, device.LastSeenMs);
        Assert.Equal(SourceA, device.Address);
        Assert.Equal("listening", device.State);
    }

    [Fact]
    public void RemoveAndClear_Work()
    {
        var registry = new DeviceRegistry();
        registry.ApplyAnnounce(Announce(deviceId: "a"), SourceA, 0);
        registry.ApplyAnnounce(Announce(deviceId: "b"), SourceB, 0);
        Assert.Equal(2, registry.Count);

        Assert.True(registry.Remove("a"));
        Assert.False(registry.Remove("a"));
        Assert.Equal(1, registry.Count);
        Assert.Equal("b", Assert.Single(registry.GetSnapshot(100)).DeviceId);

        registry.Clear();
        Assert.Equal(0, registry.Count);
        Assert.Empty(registry.GetSnapshot(100));
    }

    [Fact]
    public void ExpiryCanBeConfigured()
    {
        var registry = new DeviceRegistry(expiryMs: 250);
        Assert.Equal(250, registry.ExpiryMs);
        registry.ApplyAnnounce(Announce(), SourceA, 0);
        Assert.Single(registry.GetSnapshot(249));
        Assert.Empty(registry.GetSnapshot(250));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeviceRegistry(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeviceRegistry(-10));
    }

    [Fact]
    public async Task ConcurrentAppliesAndSnapshots_AreThreadSafe()
    {
        var registry = new DeviceRegistry();
        var errors = new List<Exception>();

        Task[] tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 200; i++)
                {
                    registry.ApplyAnnounce(
                        Announce(deviceId: "android-shared", deviceName: $"Worker {worker}", requestId: $"r-{worker}-{i}"),
                        SourceA,
                        1000 + i);
                    _ = registry.GetSnapshot(1000 + i);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lock (errors)
                {
                    errors.Add(ex);
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Empty(errors);
        Assert.Equal(1, registry.Count);
        Assert.Single(registry.GetSnapshot(1500));
    }
}
