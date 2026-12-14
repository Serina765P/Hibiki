using System;
using LanSpeaker.Protocol;

namespace LanSpeaker.Audio;

/// <summary>
/// Bounded thread-safe ring buffer of interleaved stereo 48 kHz float samples.
/// The sender clock drains exactly one packet's worth of frames per tick while the
/// WASAPI callback enqueues converted/resampled audio. When full, the OLDEST frames
/// are dropped (and counted) so local capture backlog adds at most
/// <see cref="CapacityFrames"/> frames of latency.
/// </summary>
public sealed class AudioSampleQueue
{
    private readonly object _gate = new();
    private readonly float[] _buffer;
    private readonly int _capacityFrames;
    private int _readIndex;
    private int _count; // samples, always even (frame aligned)
    private long _droppedFrames;

    public AudioSampleQueue(int capacityFrames)
    {
        if (capacityFrames < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacityFrames), capacityFrames, "Capacity must be at least one frame.");
        }

        _capacityFrames = capacityFrames;
        _buffer = new float[capacityFrames * ProtocolConstants.Channels];
    }

    /// <summary>Default capture backlog cap: 100 ms at 48 kHz stereo.</summary>
    public const int DefaultMaxLatencyMs = 100;

    public static AudioSampleQueue CreateDefault() => ForDurationMs(DefaultMaxLatencyMs);

    public static AudioSampleQueue ForDurationMs(int milliseconds, int sampleRate = ProtocolConstants.SampleRate)
    {
        if (milliseconds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(milliseconds), milliseconds, "Duration must be positive.");
        }

        return new AudioSampleQueue((int)((long)sampleRate * milliseconds / 1000));
    }

    public int CapacityFrames => _capacityFrames;

    public int CapacitySamples => _capacityFrames * ProtocolConstants.Channels;

    public int AvailableSamples
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public int AvailableFrames
    {
        get
        {
            lock (_gate)
            {
                return _count / ProtocolConstants.Channels;
            }
        }
    }

    /// <summary>Frames dropped because writers outran the sender clock (oldest data dropped).</summary>
    public long DroppedFrames
    {
        get
        {
            lock (_gate)
            {
                return _droppedFrames;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _readIndex = 0;
            _count = 0;
            _droppedFrames = 0;
        }
    }

    /// <summary>Enqueues interleaved stereo samples; a trailing odd sample is ignored.</summary>
    public void Write(ReadOnlySpan<float> stereoInterleaved)
    {
        int incomingSamples = stereoInterleaved.Length & ~1;
        if (incomingSamples == 0)
        {
            return;
        }

        lock (_gate)
        {
            WriteLocked(stereoInterleaved.Slice(0, incomingSamples));
        }
    }

    /// <summary>
    /// Reads up to <paramref name="sampleCount"/> samples (rounded down to a whole
    /// number of frames) into <paramref name="destination"/>. Returns samples read.
    /// </summary>
    public int Read(Span<float> destination, int sampleCount)
    {
        int requested = Math.Min(sampleCount & ~1, destination.Length & ~1);
        if (requested <= 0)
        {
            return 0;
        }

        lock (_gate)
        {
            int toRead = Math.Min(requested, _count);
            if (toRead <= 0)
            {
                return 0;
            }

            int firstChunk = Math.Min(toRead, _buffer.Length - _readIndex);
            _buffer.AsSpan(_readIndex, firstChunk).CopyTo(destination);
            if (firstChunk < toRead)
            {
                _buffer.AsSpan(0, toRead - firstChunk).CopyTo(destination.Slice(firstChunk));
            }

            _readIndex = (_readIndex + toRead) % _buffer.Length;
            _count -= toRead;
            return toRead;
        }
    }

    /// <summary>Reads up to <paramref name="count"/> samples into a float[] (ISampleProvider bridge).</summary>
    public int Read(float[] buffer, int offset, int count)
    {
        if (buffer is null)
        {
            throw new ArgumentNullException(nameof(buffer));
        }

        return Read(buffer.AsSpan(offset, count), count);
    }

    private void WriteLocked(ReadOnlySpan<float> samples)
    {
        int incomingSamples = samples.Length;
        int incomingFrames = incomingSamples / 2;
        int capacitySamples = _buffer.Length;

        if (incomingFrames > _capacityFrames)
        {
            // Keep only the newest capacity worth of audio.
            int skipFrames = incomingFrames - _capacityFrames;
            _droppedFrames += skipFrames;
            samples = samples.Slice(skipFrames * 2);
            incomingSamples = samples.Length;
            incomingFrames = _capacityFrames;
        }

        int freeFrames = _capacityFrames - (_count / 2);
        if (incomingFrames > freeFrames)
        {
            int dropFrames = incomingFrames - freeFrames;
            _readIndex = (_readIndex + dropFrames * 2) % capacitySamples;
            _count -= dropFrames * 2;
            _droppedFrames += dropFrames;
        }

        int writeIndex = (_readIndex + _count) % capacitySamples;
        int firstChunk = Math.Min(incomingSamples, capacitySamples - writeIndex);
        samples.Slice(0, firstChunk).CopyTo(_buffer.AsSpan(writeIndex, firstChunk));
        if (firstChunk < incomingSamples)
        {
            samples.Slice(firstChunk).CopyTo(_buffer.AsSpan(0, incomingSamples - firstChunk));
        }

        _count += incomingSamples;
    }
}
