using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace LanSpeaker.Core;

/// <summary>
/// Requests 1 ms system timer resolution from winmm for the lifetime of the
/// scope. This makes Thread.Sleep(1) and the short spin in <see cref="PreciseWaiter"/>
/// accurate enough for 5 ms audio packets. Reference counted; failures are
/// non-fatal (the waiter still spins to the deadline).
/// </summary>
public sealed class HighResolutionTimerScope : IDisposable
{
    private static int _refCount;
    private bool _disposed;

    public HighResolutionTimerScope()
    {
        if (Interlocked.Increment(ref _refCount) == 1)
        {
            try
            {
                TimeBeginPeriod(1);
            }
            catch (DllNotFoundException)
            {
                // winmm is always present on Windows; if it is not, the spin waiter still works.
            }
            catch (EntryPointNotFoundException)
            {
                // Same as above: best-effort resolution improvement only.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            try
            {
                TimeEndPeriod(1);
            }
            catch (DllNotFoundException)
            {
                // Best-effort cleanup.
            }
            catch (EntryPointNotFoundException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);
}

/// <summary>High-resolution deadline waiter (Sleep(1) while far, then yield/spin).</summary>
public static class PreciseWaiter
{
    /// <summary>
    /// Blocks until <paramref name="deadlineTicks"/> (Stopwatch ticks), until the
    /// token is cancelled, or until <paramref name="wakeCondition"/> returns true
    /// (used by the sender clock so Resume/Stop are observed promptly). Polling
    /// granularity is about 1 ms thanks to the high-resolution timer scope.
    /// </summary>
    public static void WaitUntil(long deadlineTicks, CancellationToken token, Func<bool>? wakeCondition = null)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (wakeCondition is not null && wakeCondition())
            {
                return;
            }

            long remaining = deadlineTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                return;
            }

            double remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
            if (remainingMs > 3.0)
            {
                Thread.Sleep(1);
            }
            else if (remainingMs > 1.0)
            {
                Thread.Sleep(0);
            }
            else if (remainingMs > 0.25)
            {
                Thread.Yield();
            }
            else
            {
                Thread.SpinWait(60);
            }
        }
    }
}
