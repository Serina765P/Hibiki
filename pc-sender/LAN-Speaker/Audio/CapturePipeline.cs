using System;
using LanSpeaker.Protocol;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LanSpeaker.Audio;

/// <summary>
/// ISampleProvider bridge that lets NAudio's WDL resampler pull stereo samples at
/// the capture rate from our bounded queue.
/// </summary>
internal sealed class AudioSampleQueueSampleProvider : ISampleProvider
{
    private readonly AudioSampleQueue _queue;

    public AudioSampleQueueSampleProvider(AudioSampleQueue queue, int sampleRate)
    {
        _queue = queue;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, ProtocolConstants.Channels);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count) => _queue.Read(buffer, offset, count);
}

/// <summary>
/// Converts one chunk of raw loopback capture bytes into 48 kHz stereo float
/// samples and writes them to the shared bounded output queue.
///  - capture bytes -> stereo float at capture rate (<see cref="CaptureSampleConverter"/>)
///  - if capture rate != 48000: resample with NAudio's
///    <see cref="WdlResamplingSampleProvider"/>
///  - otherwise write straight to the 48 kHz output queue.
/// </summary>
public sealed class CapturePipeline
{
    /// <summary>
    /// Input frames kept in reserve so WDL's <c>ResamplePrepare</c> can always be
    /// satisfied from real captured audio. If the source runs dry mid-read, NAudio's
    /// WdlResamplingSampleProvider zero-pads and flushes the resampler, which resets
    /// its filter state on every callback (audible periodic transients). Reserving a
    /// few frames and only requesting as many output frames as the available input
    /// supports keeps the resampler in steady streaming mode.
    /// </summary>
    private const int ReserveInputFrames = 24;

    private readonly object _gate = new();
    private readonly CaptureFormat _format;
    private readonly AudioSampleQueue _output;
    private readonly AudioSampleQueue? _resamplerInput;
    private readonly WdlResamplingSampleProvider? _resampler;
    private readonly double _inputFramesPerOutputFrame;
    private readonly float[] _resampleScratch = new float[8192];
    private float[] _conversionScratch = Array.Empty<float>();

    public CapturePipeline(CaptureFormat format, AudioSampleQueue output)
    {
        _format = format ?? throw new ArgumentNullException(nameof(format));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _inputFramesPerOutputFrame = format.SampleRate / (double)ProtocolConstants.SampleRate;

        if (format.SampleRate != ProtocolConstants.SampleRate)
        {
            // 1 s of capture-rate stereo headroom for the pull-based resampler.
            _resamplerInput = new AudioSampleQueue(format.SampleRate);
            var source = new AudioSampleQueueSampleProvider(_resamplerInput, format.SampleRate);
            _resampler = new WdlResamplingSampleProvider(source, ProtocolConstants.SampleRate);
        }
    }

    public CaptureFormat Format => _format;

    public bool NeedsResampling => _resampler is not null;

    public AudioSampleQueue Output => _output;

    /// <summary>
    /// Processes a chunk from DataAvailable. Safe to call from the capture
    /// callback thread; serialized internally.
    /// </summary>
    public void Process(ReadOnlySpan<byte> rawBytes)
    {
        int frames = rawBytes.Length / _format.FrameBytes;
        if (frames <= 0)
        {
            return;
        }

        int samples = frames * ProtocolConstants.Channels;
        if (_conversionScratch.Length < samples)
        {
            _conversionScratch = new float[Math.Max(samples, 4096)];
        }

        lock (_gate)
        {
            int converted = CaptureSampleConverter.ConvertToStereoFloat(rawBytes, _format, _conversionScratch);
            if (converted <= 0)
            {
                return;
            }

            if (_resampler is null || _resamplerInput is null)
            {
                _output.Write(_conversionScratch.AsSpan(0, converted));
                return;
            }

            _resamplerInput.Write(_conversionScratch.AsSpan(0, converted));
            DrainResamplerLocked();
        }
    }

    private void DrainResamplerLocked()
    {
        if (_resampler is null || _resamplerInput is null)
        {
            return;
        }

        int maxOutputFrames = _resampleScratch.Length / ProtocolConstants.Channels;
        for (int guard = 0; guard < 64; guard++)
        {
            int available = _resamplerInput.AvailableFrames;
            if (available <= ReserveInputFrames)
            {
                break;
            }

            // WDL's ResamplePrepare asks for floor(ratio * outFrames) + 4 input
            // frames (minus its internal carry). Requesting at most
            // (available - reserve) / ratio output frames guarantees the source can
            // supply everything in one read, so no zero-padding/flush/reset occurs.
            int outputFrames = (int)Math.Floor((available - ReserveInputFrames) / _inputFramesPerOutputFrame);
            if (outputFrames < 1)
            {
                break;
            }

            if (outputFrames > maxOutputFrames)
            {
                outputFrames = maxOutputFrames;
            }

            int requestedSamples = outputFrames * ProtocolConstants.Channels;
            int read = _resampler.Read(_resampleScratch, 0, requestedSamples);
            if (read <= 0)
            {
                break;
            }

            _output.Write(_resampleScratch.AsSpan(0, read));
            if (read < requestedSamples)
            {
                // WDL produced fewer frames than requested; wait for more input.
                break;
            }
        }
    }
}
