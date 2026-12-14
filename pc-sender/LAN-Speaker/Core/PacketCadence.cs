using System;
using System.Diagnostics;
using LanSpeaker.Protocol;

namespace LanSpeaker.Core;

/// <summary>
/// Pure packet-cadence scheduler: absolute deadlines (no drift) at the mode's
/// packet period, with bounded catch-up when a tick is late. The sender clock
/// thread uses this with <see cref="Stopwatch.GetTimestamp"/> ticks.
/// </summary>
public sealed class PacketCadence
{
    private readonly long _periodTicks;
    private readonly long _frequency;

    public PacketCadence(ModeSpec spec, long stopwatchFrequency = 0)
    {
        ArgumentNullException.ThrowIfNull(spec);
        _frequency = stopwatchFrequency > 0 ? stopwatchFrequency : Stopwatch.Frequency;
        PacketMs = spec.PacketMs;
        _periodTicks = ComputePeriodTicks(spec.PacketMs, _frequency);
    }

    public int PacketMs { get; }

    public long Frequency => _frequency;

    public long PeriodTicks => _periodTicks;

    public static long ComputePeriodTicks(int packetMs, long frequency)
    {
        if (packetMs < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(packetMs), packetMs, "Packet duration must be positive.");
        }

        if (frequency < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frequency), frequency, "Frequency must be positive.");
        }

        return (frequency * packetMs + 500) / 1000;
    }

    /// <summary>The first packet after Start/Resume is emitted immediately.</summary>
    public long Start(long nowTicks) => nowTicks;

    /// <summary>
    /// Computes the next deadline after sending. Deadlines stay aligned to the
    /// original phase so the average cadence is exact; if the thread fell more than
    /// a full period behind, the schedule resynchronizes to <paramref name="nowTicks"/>
    /// instead of emitting an unbounded burst.
    /// </summary>
    public long Next(long currentDeadlineTicks, long nowTicks)
    {
        long next = currentDeadlineTicks + _periodTicks;
        if (nowTicks - next >= _periodTicks)
        {
            return nowTicks;
        }

        return next;
    }
}
