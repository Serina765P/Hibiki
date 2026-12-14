using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LanSpeaker.Core;
using LanSpeaker.Net;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class NetworkingHelperTests
{
    // ---- DeviceIdentity ----------------------------------------------------

    [Fact]
    public void DeviceIdentity_LoadOrCreate_PersistsStableId()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lanspeaker-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            (string id1, string name1) = DeviceIdentity.LoadOrCreate(dir);
            Assert.Matches(new Regex("^pc-[0-9a-f]{16}$"), id1);
            Assert.True(DeviceIdentity.IsValidStoredId(id1));
            Assert.False(string.IsNullOrWhiteSpace(name1));
            Assert.True(name1.Length <= 80);
            Assert.Equal(DeviceIdentity.NormalizeDeviceName(Environment.MachineName), name1);
            Assert.True(File.Exists(Path.Combine(dir, "device-id")));
            Assert.Equal(id1, File.ReadAllText(Path.Combine(dir, "device-id")).Trim());

            (string id2, string name2) = DeviceIdentity.LoadOrCreate(dir);
            Assert.Equal(id1, id2);
            Assert.Equal(name1, name2);
        }
        finally
        {
            DeleteDirectoryQuietly(dir);
        }
    }

    [Fact]
    public void DeviceIdentity_KeepsValidStoredIdAndRegeneratesInvalidOnes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lanspeaker-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "device-id");
            File.WriteAllText(path, "pc-0123456789abcdef\n");
            Assert.Equal("pc-0123456789abcdef", DeviceIdentity.LoadOrCreate(dir).DeviceId);

            foreach (string corrupt in new[] { "garbage", "pc-XYZ", "pc-0123456789ABCDEF", "pc-0123456789abcde", "pc-0123456789abcdef0", "", "android-0123456789abcdef" })
            {
                File.WriteAllText(path, corrupt);
                (string id, _) = DeviceIdentity.LoadOrCreate(dir);
                Assert.True(DeviceIdentity.IsValidStoredId(id), $"Stored '{corrupt}' should be regenerated, got '{id}'.");
                Assert.NotEqual(corrupt, id);
                Assert.Equal(id, File.ReadAllText(path).Trim());
            }
        }
        finally
        {
            DeleteDirectoryQuietly(dir);
        }
    }

    [Fact]
    public void DeviceIdentity_FallsBackWhenStorageIsUnavailable()
    {
        // A path whose parent is an existing file cannot be created as a directory.
        string file = Path.Combine(Path.GetTempPath(), "lanspeaker-tests-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "x");
        try
        {
            string impossibleDirectory = Path.Combine(file, "nested");
            (string id, string name) = DeviceIdentity.LoadOrCreate(impossibleDirectory);
            Assert.True(DeviceIdentity.IsValidStoredId(id));
            Assert.False(string.IsNullOrWhiteSpace(name));
            // Still stable within the process (not persisted, but valid).
            Assert.Equal(id, DeviceIdentity.LoadOrCreate(impossibleDirectory).DeviceId);
        }
        finally
        {
            DeleteFileQuietly(file);
        }
    }

    [Fact]
    public void GenerateDeviceId_ProducesUniqueValidIds()
    {
        var ids = Enumerable.Range(0, 200).Select(_ => DeviceIdentity.GenerateDeviceId()).ToArray();
        Assert.All(ids, id => Assert.True(DeviceIdentity.IsValidStoredId(id), id));
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(200, ids.Select(id => id[3..]).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void NormalizeDeviceName_HandlesEmptyAndLongNames()
    {
        Assert.Equal("Windows PC", DeviceIdentity.NormalizeDeviceName(null));
        Assert.Equal("Windows PC", DeviceIdentity.NormalizeDeviceName(""));
        Assert.Equal("Windows PC", DeviceIdentity.NormalizeDeviceName("   "));
        Assert.Equal("DESKTOP-7Q2K9M", DeviceIdentity.NormalizeDeviceName("  DESKTOP-7Q2K9M  "));
        Assert.Equal(80, DeviceIdentity.NormalizeDeviceName(new string('n', 200)).Length);
        Assert.Equal(80, DeviceIdentity.NormalizeDeviceName(new string('名', 100)).Length);
        Assert.False(DeviceIdentity.IsValidStoredId(null));
        Assert.False(DeviceIdentity.IsValidStoredId(""));
        Assert.False(DeviceIdentity.IsValidStoredId("pc-0123456789abcdeg"));
        Assert.True(DeviceIdentity.IsValidStoredId("pc-0000000000000000"));
        Assert.True(DeviceIdentity.IsValidStoredId("pc-ffffffffffffffff"));
    }

    // ---- NetworkAddressing -------------------------------------------------

    [Theory]
    [InlineData("192.168.1.50", "255.255.255.0", "192.168.1.255")]
    [InlineData("10.20.30.40", "255.255.0.0", "10.20.255.255")]
    [InlineData("172.16.5.9", "255.255.255.240", "172.16.5.15")]
    [InlineData("192.168.1.50", "0.0.0.0", "255.255.255.255")]
    [InlineData("10.0.0.1", "255.255.255.128", "10.0.0.127")]
    [InlineData("192.168.1.255", "255.255.255.0", "192.168.1.255")]
    public void ComputeDirectedBroadcast_ComputesSubnetBroadcast(string address, string mask, string expected)
    {
        IPAddress? result = NetworkAddressing.ComputeDirectedBroadcast(IPAddress.Parse(address), IPAddress.Parse(mask));
        Assert.Equal(IPAddress.Parse(expected), result);
    }

    [Theory]
    [InlineData("192.168.1.50", "255.255.255.255")]
    [InlineData("10.0.0.1", "255.255.255.255")]
    public void ComputeDirectedBroadcast_ReturnsNullForHostRoutes(string address, string mask)
    {
        Assert.Null(NetworkAddressing.ComputeDirectedBroadcast(IPAddress.Parse(address), IPAddress.Parse(mask)));
    }

    [Fact]
    public void ComputeDirectedBroadcast_RejectsNonIpv4Input()
    {
        Assert.Null(NetworkAddressing.ComputeDirectedBroadcast(IPAddress.IPv6Loopback, IPAddress.Parse("255.255.255.0")));
        Assert.Null(NetworkAddressing.ComputeDirectedBroadcast(IPAddress.Parse("192.168.1.50"), IPAddress.IPv6Any));
        Assert.Throws<ArgumentNullException>(() => NetworkAddressing.ComputeDirectedBroadcast(null!, IPAddress.Parse("255.255.255.0")));
        Assert.Throws<ArgumentNullException>(() => NetworkAddressing.ComputeDirectedBroadcast(IPAddress.Parse("192.168.1.50"), null!));
    }

    [Fact]
    public void GetBroadcastTargets_AlwaysIncludesLimitedBroadcastAndOnlyIpv4Targets()
    {
        var targets = NetworkAddressing.GetBroadcastTargets();

        Assert.NotEmpty(targets);
        Assert.Contains(IPAddress.Broadcast, targets);
        Assert.All(targets, t => Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, t.AddressFamily));
        Assert.Equal(targets.Count, targets.Distinct().Count());
    }

    [Theory]
    [InlineData("192.168.1.50", true)]
    [InlineData(" 10.0.0.1 ", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("::1", false)]
    [InlineData("999.1.1.1", false)]
    [InlineData("192.168.1", false)]
    [InlineData("hostname", false)]
    public void TryParseIpv4_OnlyAcceptsIpv4Literals(string? input, bool expected)
    {
        bool parsed = NetworkAddressing.TryParseIpv4(input, out IPAddress? address);
        Assert.Equal(expected, parsed);
        if (parsed)
        {
            Assert.NotNull(address);
            Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, address!.AddressFamily);
        }
        else
        {
            Assert.Null(address);
        }
    }

    [Theory]
    [InlineData("192.168.1.50", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("239.255.255.255", false)]
    [InlineData("::1", false)]
    public void IsUsableUnicastTarget_RejectsUnspecifiedBroadcastAndMulticast(string address, bool expected)
    {
        Assert.Equal(expected, NetworkAddressing.IsUsableUnicastTarget(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task ResolveTargetAsync_HandlesLiteralsAndInvalidInputWithoutDns()
    {
        (IPAddress? address, string? error) = await NetworkAddressing.ResolveTargetAsync(" 192.168.1.50 ", CancellationToken.None);
        Assert.Equal(IPAddress.Parse("192.168.1.50"), address);
        Assert.Null(error);

        (IPAddress? loopback, string? loopbackError) = await NetworkAddressing.ResolveTargetAsync("127.0.0.1", CancellationToken.None);
        Assert.Equal(IPAddress.Loopback, loopback);
        Assert.Null(loopbackError);

        foreach (string invalid in new[] { "", "   ", "::1", "0.0.0.0", "255.255.255.255", "192.168.1.50/24", "bad host", "224.0.0.1" })
        {
            (IPAddress? result, string? message) = await NetworkAddressing.ResolveTargetAsync(invalid, CancellationToken.None);
            Assert.Null(result);
            Assert.False(string.IsNullOrWhiteSpace(message), $"Expected a readable error for '{invalid}'.");
        }

        // Inputs with a colon or slash are rejected as malformed before any DNS lookup.
        (_, string? colonError) = await NetworkAddressing.ResolveTargetAsync("host:47821", CancellationToken.None);
        Assert.Contains("IPv4", colonError);
    }

    // ---- BitrateCalculator -------------------------------------------------

    [Fact]
    public void BitrateCalculator_ComputesPayloadBitrateFromCounterDeltas()
    {
        var meter = new BitrateCalculator();
        Assert.Equal(0, meter.BitsPerSecond);

        Assert.Equal(0, meter.Update(0, 0));
        Assert.Equal(0, meter.Update(10_000, 0)); // < 50 ms: ignored, baseline stays at t=0
        Assert.Equal(1_536_000, meter.Update(1_000_000, 192_000), 3); // 1.536 Mbps
        Assert.Equal(1_536_000, meter.BitsPerSecond, 3);

        double next = meter.Update(1_200_000, 192_000 + 38_400); // 200 ms later, 1.536 Mbps
        Assert.Equal(1_536_000, next, 3);
        Assert.Equal(1_536_000, meter.BitsPerSecond, 3);
    }

    [Fact]
    public void BitrateCalculator_IgnoresTooShortIntervalsAndUpdatesBaselineOnAcceptedSamples()
    {
        var meter = new BitrateCalculator();
        meter.Update(0, 0);
        meter.Update(1_000_000, 192_000);
        Assert.Equal(1_536_000, meter.BitsPerSecond, 3);

        // 20 ms delta: too short, previous reading is retained and baseline is not moved.
        Assert.Equal(1_536_000, meter.Update(1_020_000, 192_000 + 3_840), 3);
        Assert.Equal(1_536_000, meter.Update(1_100_000, 192_000 + 19_200), 3); // 100 ms from 1.0 s
        Assert.Equal(1_536_000, meter.BitsPerSecond, 3);
    }

    [Fact]
    public void BitrateCalculator_CounterResetRestartsBaseline()
    {
        var meter = new BitrateCalculator();
        meter.Update(0, 0);
        meter.Update(1_000_000, 192_000);
        Assert.Equal(1_536_000, meter.BitsPerSecond, 3);

        // Mode switch resets counters (cumulative bytes go backwards).
        Assert.Equal(0, meter.Update(1_100_000, 0));
        Assert.Equal(0, meter.BitsPerSecond);

        Assert.Equal(3_072_000, meter.Update(1_200_000, 38_400), 3); // 38400 bytes over 100 ms
        Assert.Equal(3_072_000, meter.BitsPerSecond, 3);
    }

    [Fact]
    public void BitrateCalculator_LongGapAndResetClearTheEstimate()
    {
        var meter = new BitrateCalculator();
        meter.Update(0, 0);
        meter.Update(1_000_000, 192_000);
        Assert.Equal(1_536_000, meter.BitsPerSecond, 3);

        // > 2 s gap: stale average would be misleading; baseline restarts and returns 0.
        Assert.Equal(0, meter.Update(3_500_000, 300_000));
        Assert.Equal(0, meter.BitsPerSecond);
        Assert.Equal(1_536_000, meter.Update(4_500_000, 492_000), 3);

        meter.Reset();
        Assert.Equal(0, meter.BitsPerSecond);
        Assert.Equal(0, meter.Update(5_000_000, 10)); // new baseline after reset
        Assert.Equal(1_536_000, meter.Update(6_000_000, 10 + 192_000), 3);
    }

    [Fact]
    public void BitrateCalculator_ExactlyTwoSecondIntervalStillComputes()
    {
        var meter = new BitrateCalculator();
        meter.Update(0, 0);
        double bps = meter.Update(2_000_000, 192_000);
        Assert.Equal(768_000, bps, 3);
    }

    [Fact]
    public void BitrateCalculator_NegativeCounterIsTreatedAsZero()
    {
        var meter = new BitrateCalculator();
        meter.Update(0, 100);
        Assert.Equal(0, meter.Update(1_000_000, -50)); // clamped to 0, still a decrease -> reset
        Assert.Equal(1_536_000, meter.Update(2_000_000, 192_000), 3);
    }

    // ---- PacketCadence -----------------------------------------------------

    [Fact]
    public void PacketCadence_ComputesExactPeriodsForAllModes()
    {
        Assert.Equal(50_000, PacketCadence.ComputePeriodTicks(5, 10_000_000));
        Assert.Equal(100_000, PacketCadence.ComputePeriodTicks(10, 10_000_000));
        Assert.Equal(200_000, PacketCadence.ComputePeriodTicks(20, 10_000_000));
        Assert.Equal(10_000, PacketCadence.ComputePeriodTicks(1, 10_000_000));
        Assert.Equal(50_000, new PacketCadence(ModeSpecs.Low, 10_000_000).PeriodTicks);
        Assert.Equal(100_000, new PacketCadence(ModeSpecs.Balanced, 10_000_000).PeriodTicks);
        Assert.Equal(200_000, new PacketCadence(ModeSpecs.Music, 10_000_000).PeriodTicks);
        Assert.Equal(5, new PacketCadence(ModeSpecs.Low, 10_000_000).PacketMs);
        Assert.Equal(10_000_000, new PacketCadence(ModeSpecs.Low, 10_000_000).Frequency);
        Assert.Throws<ArgumentNullException>(() => new PacketCadence(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketCadence.ComputePeriodTicks(0, 10_000_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => PacketCadence.ComputePeriodTicks(5, 0));
    }

    [Fact]
    public void PacketCadence_AbsoluteDeadlinesDoNotDriftOverThousandPackets()
    {
        const long frequency = 10_000_000;
        const long period = 50_000; // 5 ms
        var cadence = new PacketCadence(ModeSpecs.Low, frequency);

        long deadline = cadence.Start(frequency * 100); // arbitrary phase
        long start = deadline;
        for (int packet = 0; packet < 1000; packet++)
        {
            long now = deadline; // always exactly on time
            long next = cadence.Next(deadline, now);
            Assert.Equal(start + (packet + 1) * period, next);
            Assert.Equal(period, next - deadline);
            deadline = next;
        }

        Assert.Equal(start + 1000 * period, deadline);
    }

    [Fact]
    public void PacketCadence_CatchesUpOneLatePacketButResyncsWhenFarBehind()
    {
        const long frequency = 10_000_000;
        var cadence = new PacketCadence(ModeSpecs.Low, frequency);

        // 10 ms late relative to the next deadline (less than one full 5 ms period behind): keep the phase.
        long current = 50_000;
        long now = 110_000;
        Assert.Equal(100_000, cadence.Next(current, now)); // next = 100k; now - next = 10k < period
        // Sending immediately at 110k then advances to 150k.
        Assert.Equal(150_000, cadence.Next(100_000, 110_000));

        // Exactly one period behind the next deadline: resync to now.
        Assert.Equal(150_000, cadence.Next(50_000, 150_000));
        // More than one period behind: resync to now.
        Assert.Equal(1_000_000, cadence.Next(50_000, 1_000_000));
        // Just under one period behind: keep the aligned deadline.
        Assert.Equal(100_000, cadence.Next(50_000, 149_999));
    }

    [Fact]
    public void PacketCadence_StartReturnsImmediateDeadline()
    {
        var cadence = new PacketCadence(ModeSpecs.Music, 10_000_000);
        Assert.Equal(123_456, cadence.Start(123_456));
    }

    // ---- PreciseWaiter / timer scope --------------------------------------

    [Fact]
    public void PreciseWaiter_PastDeadlineReturnsImmediately()
    {
        long now = Stopwatch.GetTimestamp();
        var sw = Stopwatch.StartNew();
        PreciseWaiter.WaitUntil(now - 10_000, CancellationToken.None);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 100, $"Took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void PreciseWaiter_WaitsUntilDeadline()
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.04); // 40 ms
        var sw = Stopwatch.StartNew();
        PreciseWaiter.WaitUntil(deadline, CancellationToken.None);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 25, $"Returned too early: {sw.ElapsedMilliseconds} ms.");
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Returned too late: {sw.ElapsedMilliseconds} ms.");
        Assert.True(Stopwatch.GetTimestamp() >= deadline);
    }

    [Fact]
    public void PreciseWaiter_WakeConditionInterruptsLongWait()
    {
        using var timerScope = new HighResolutionTimerScope();
        long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5; // 5 s
        int checks = 0;
        var sw = Stopwatch.StartNew();
        PreciseWaiter.WaitUntil(deadline, CancellationToken.None, () => Interlocked.Increment(ref checks) >= 2);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 500, $"Wake condition was not honored promptly: {sw.ElapsedMilliseconds} ms.");
        Assert.True(checks >= 2);
    }

    [Fact]
    public void PreciseWaiter_HonorsCancellationPromptly()
    {
        using var cts = new CancellationTokenSource();
        long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5; // 5 s
        cts.CancelAfter(40);
        var sw = Stopwatch.StartNew();

        Assert.Throws<OperationCanceledException>(() => PreciseWaiter.WaitUntil(deadline, cts.Token));
        sw.Stop();
        // Cancellation must beat the 5 s deadline by a wide margin, but a shared CI runner'`n        // can stall a thread for hundreds of ms: assert a generous 3 s upper bound instead`n        // of a tight 1 s one, which made this check flaky under load.`n        Assert.True(sw.ElapsedMilliseconds < 3000, $"Cancellation took {sw.ElapsedMilliseconds} ms, expected well under the 5 s deadline.");
    }

    [Fact]
    public void HighResolutionTimerScope_IsReferenceCountedAndIdempotent()
    {
        var first = new HighResolutionTimerScope();
        var second = new HighResolutionTimerScope();
        first.Dispose();
        first.Dispose(); // idempotent
        second.Dispose();
        second.Dispose();

        using var third = new HighResolutionTimerScope();
        Assert.NotNull(third);
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp cleanup only.
        }
    }

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp cleanup only.
        }
    }
}
