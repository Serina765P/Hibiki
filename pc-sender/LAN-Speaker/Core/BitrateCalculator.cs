namespace LanSpeaker.Core;

/// <summary>
/// Converts a monotonically increasing cumulative payload-byte counter into a live
/// bitrate, sampled by the UI timer. Counter resets (mode switch) and long pauses
/// restart the baseline instead of producing bogus spikes.
/// </summary>
public sealed class BitrateCalculator
{
    private const long MinimumIntervalUs = 50_000;
    private const long MaximumIntervalUs = 2_000_000;

    private long _lastTimestampUs = long.MinValue;
    private long _lastBytes;
    private double _bitsPerSecond;

    public double BitsPerSecond => _bitsPerSecond;

    /// <summary>Feeds a sample and returns the current bitrate estimate in bits/second.</summary>
    public double Update(long timestampUs, long cumulativeBytes)
    {
        if (cumulativeBytes < 0)
        {
            cumulativeBytes = 0;
        }

        if (_lastTimestampUs == long.MinValue || cumulativeBytes < _lastBytes)
        {
            // First sample or counters reset (successful mode switch): new baseline.
            _lastTimestampUs = timestampUs;
            _lastBytes = cumulativeBytes;
            _bitsPerSecond = 0;
            return 0;
        }

        long deltaUs = timestampUs - _lastTimestampUs;
        if (deltaUs < MinimumIntervalUs)
        {
            return _bitsPerSecond;
        }

        if (deltaUs > MaximumIntervalUs)
        {
            // The UI timer was stalled; do not report an average over a long gap.
            _lastTimestampUs = timestampUs;
            _lastBytes = cumulativeBytes;
            _bitsPerSecond = 0;
            return 0;
        }

        long deltaBytes = cumulativeBytes - _lastBytes;
        _bitsPerSecond = deltaBytes * 8.0 * 1_000_000.0 / deltaUs;
        _lastTimestampUs = timestampUs;
        _lastBytes = cumulativeBytes;
        return _bitsPerSecond;
    }

    public void Reset()
    {
        _lastTimestampUs = long.MinValue;
        _lastBytes = 0;
        _bitsPerSecond = 0;
    }
}
