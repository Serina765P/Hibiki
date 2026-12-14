using System;
using System.Diagnostics;

namespace LanSpeaker.Net;

/// <summary>
/// Sender-side monotonic clock in microseconds. The same clock instance is used
/// for packet timestampUs values, retransmission window checks and NACK arrival
/// times so all comparisons are on one time base (and timestamps keep increasing
/// across mode switches).
/// </summary>
public sealed class MonotonicClock
{
    private readonly long _originTicks;

    public MonotonicClock()
    {
        _originTicks = Stopwatch.GetTimestamp();
    }

    /// <summary>Microseconds elapsed since this clock was created (monotonic).</summary>
    public ulong NowUs
    {
        get
        {
            long elapsed = Stopwatch.GetTimestamp() - _originTicks;
            return TicksToMicroseconds(elapsed);
        }
    }

    public long NowUsSigned => unchecked((long)NowUs);

    public static long NowTicks() => Stopwatch.GetTimestamp();

    /// <summary>Converts Stopwatch ticks to microseconds without overflowing for long uptimes.</summary>
    public static ulong TicksToMicroseconds(long ticks)
    {
        if (ticks <= 0)
        {
            return 0;
        }

        long frequency = Stopwatch.Frequency;
        long wholeSeconds = ticks / frequency;
        long remainderTicks = ticks % frequency;
        return (ulong)(wholeSeconds * 1_000_000L + (remainderTicks * 1_000_000L) / frequency);
    }
}
