using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LanSpeaker.Audio;
using LanSpeaker.Protocol;
using NAudio.Wave;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class AudioCaptureTests
{
    // ---- CaptureFormat classification --------------------------------------

    [Fact]
    public void CaptureFormat_FromStandardIeeeFloatWaveFormat()
    {
        WaveFormat waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        CaptureFormat format = CaptureFormat.FromWaveFormat(waveFormat);

        Assert.Equal(CaptureSampleKind.Float, format.Kind);
        Assert.True(format.IsFloat);
        Assert.Equal(32, format.ContainerBits);
        Assert.Equal(32, format.ValidBits);
        Assert.Equal(2, format.Channels);
        Assert.Equal(48000, format.SampleRate);
        Assert.Equal(4, format.BytesPerSample);
        Assert.Equal(8, format.FrameBytes);
        Assert.Contains("32-bit float", format.Description);
        Assert.Contains("2 ch", format.Description);
        Assert.Contains("48000 Hz", format.Description);
    }

    [Fact]
    public void CaptureFormat_ExplicitlyHandlesWaveFormatExtensibleSubFormat()
    {
        var floatExtensible = new WaveFormatExtensible(48000, 32, 2);
        Assert.Equal(CaptureFormat.IeeeFloatSubFormat, floatExtensible.SubFormat);
        Assert.Equal(WaveFormatEncoding.Extensible, floatExtensible.Encoding); // Encoding alone is not enough

        CaptureFormat floatFormat = CaptureFormat.FromWaveFormat(floatExtensible);
        Assert.Equal(CaptureSampleKind.Float, floatFormat.Kind);
        Assert.Equal(32, floatFormat.ContainerBits);
        Assert.Equal(2, floatFormat.Channels);
        Assert.Equal(48000, floatFormat.SampleRate);

        var pcmExtensible = new WaveFormatExtensible(44100, 16, 2);
        Assert.Equal(CaptureFormat.PcmSubFormat, pcmExtensible.SubFormat);
        CaptureFormat pcmFormat = CaptureFormat.FromWaveFormat(pcmExtensible);
        Assert.Equal(CaptureSampleKind.Pcm, pcmFormat.Kind);
        Assert.Equal(16, pcmFormat.ContainerBits);
        Assert.Equal(44100, pcmFormat.SampleRate);
        Assert.Equal(2, pcmFormat.Channels);
        Assert.Equal(4, pcmFormat.FrameBytes);
    }

    [Fact]
    public void CaptureFormat_HandlesPcmAndFloatVariants()
    {
        CaptureFormat pcm16 = CaptureFormat.FromWaveFormat(new WaveFormat(48000, 16, 2));
        Assert.Equal(CaptureSampleKind.Pcm, pcm16.Kind);
        Assert.Equal(16, pcm16.ContainerBits);

        CaptureFormat pcm24 = CaptureFormat.FromWaveFormat(new WaveFormat(44100, 24, 2));
        Assert.Equal(CaptureSampleKind.Pcm, pcm24.Kind);
        Assert.Equal(24, pcm24.ContainerBits);
        Assert.Equal(3, pcm24.BytesPerSample);
        Assert.Equal(6, pcm24.FrameBytes);

        CaptureFormat pcm32 = CaptureFormat.FromWaveFormat(new WaveFormat(48000, 32, 2));
        Assert.Equal(CaptureSampleKind.Pcm, pcm32.Kind);
        Assert.Equal(32, pcm32.ContainerBits);

        CaptureFormat pcm8 = CaptureFormat.FromWaveFormat(new WaveFormat(8000, 8, 1));
        Assert.Equal(CaptureSampleKind.Pcm, pcm8.Kind);
        Assert.Equal(8, pcm8.ContainerBits);
        Assert.Equal(1, pcm8.Channels);

        CaptureFormat valid24In32 = CaptureFormat.Create(CaptureSampleKind.Pcm, 32, 24, 2, 48000);
        Assert.Equal(24, valid24In32.ValidBits);
        Assert.Equal(32, valid24In32.ContainerBits);
        Assert.Equal(4, valid24In32.BytesPerSample);
        Assert.Contains("24-in-32-bit", valid24In32.Description);
    }

    [Fact]
    public void CaptureFormat_RejectsUnsupportedFormats()
    {
        WaveFormat alaw = WaveFormat.CreateCustomFormat(WaveFormatEncoding.ALaw, 8000, 1, 8000, 1, 8);
        Assert.Throws<NotSupportedException>(() => CaptureFormat.FromWaveFormat(alaw));

        // Extensible tagged format that is not a WaveFormatExtensible instance cannot be classified.
        WaveFormat custom = WaveFormat.CreateCustomFormat(WaveFormatEncoding.Extensible, 48000, 2, 384000, 8, 32);
        Assert.Throws<NotSupportedException>(() => CaptureFormat.FromWaveFormat(custom));

        Assert.Throws<NotSupportedException>(() => CaptureFormat.Create(CaptureSampleKind.Float, 16, 16, 2, 48000));
        Assert.Throws<NotSupportedException>(() => CaptureFormat.Create(CaptureSampleKind.Float, 24, 24, 2, 48000));
        Assert.Throws<NotSupportedException>(() => CaptureFormat.Create(CaptureSampleKind.Pcm, 12, 12, 2, 48000));
        Assert.Throws<NotSupportedException>(() => CaptureFormat.Create(CaptureSampleKind.Pcm, 64, 64, 2, 48000));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 0, 2, 48000));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 17, 2, 48000));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 16, 0, 48000));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 16, 65, 48000));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 16, 2, 4000));
        Assert.Throws<ArgumentOutOfRangeException>(() => CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 16, 2, 500_000));
        Assert.Throws<ArgumentNullException>(() => CaptureFormat.FromWaveFormat(null!));
    }

    // ---- Raw bytes -> stereo float -----------------------------------------

    [Fact]
    public void Converter_Float32Stereo_LittleEndianToInterleavedStereo()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 2, 48000);
        float[] input = { 0.5f, -0.5f, 1.0f, -1.0f, 0.25f, -0.25f };
        byte[] raw = Float32LittleEndian(input);

        float[] output = CaptureSampleConverter.ConvertToStereoFloat(raw, format);

        Assert.Equal(input.Length, output.Length);
        Assert.Equal(input, output);

        var destination = new float[input.Length];
        Assert.Equal(input.Length, CaptureSampleConverter.ConvertToStereoFloat(raw, format, destination));
        Assert.Equal(input, destination);
    }

    [Fact]
    public void Converter_MonoIsDuplicatedToBothChannels()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 1, 48000);
        byte[] raw = Float32LittleEndian(new[] { 0.5f, -0.25f, 0.0f });

        float[] output = CaptureSampleConverter.ConvertToStereoFloat(raw, format);

        Assert.Equal(new[] { 0.5f, 0.5f, -0.25f, -0.25f, 0.0f, 0.0f }, output);
    }

    [Fact]
    public void Converter_MoreThanTwoChannels_TakesFrontLeftAndFrontRight()
    {
        // 4-channel frame: FL, FR, RL, RR.
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 4, 48000);
        float[] input =
        {
            0.1f, 0.2f, 0.3f, 0.4f,
            -0.5f, 0.6f, -0.7f, 0.8f,
        };

        float[] output = CaptureSampleConverter.ConvertToStereoFloat(Float32LittleEndian(input), format);

        Assert.Equal(new[] { 0.1f, 0.2f, -0.5f, 0.6f }, output);

        // 6-channel (5.1): still first two channels.
        CaptureFormat surround = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 6, 48000);
        float[] frame6 = { 0.5f, -0.5f, 0.9f, 0.9f, 0.9f, 0.9f };
        float[] output6 = CaptureSampleConverter.ConvertToStereoFloat(Float32LittleEndian(frame6), surround);
        Assert.Equal(new[] { 0.5f, -0.5f }, output6);
    }

    [Fact]
    public void Converter_Float64AndSpecialValues()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 64, 64, 2, 48000);
        double[] input = { 0.5, -0.25, double.NaN, 2.0 };
        var raw = new byte[input.Length * 8];
        for (int i = 0; i < input.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(i * 8, 8), BitConverter.DoubleToInt64Bits(input[i]));
        }

        float[] output = CaptureSampleConverter.ConvertToStereoFloat(raw, format);

        // Frame 0: (0.5, -0.25); frame 1: (NaN -> 0, 2.0 -> clamped 1.0).
        Assert.Equal(4, output.Length);
        Assert.Equal(0.5f, output[0]);
        Assert.Equal(-0.25f, output[1]);
        Assert.Equal(0f, output[2]);
        Assert.Equal(1f, output[3]);
    }

    [Fact]
    public void Converter_SpecialFloatValues_AreSanitized()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 2, 48000);
        float[] input = { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2.0f, -2.0f, 0.5f };

        float[] output = CaptureSampleConverter.ConvertToStereoFloat(Float32LittleEndian(input), format);

        Assert.Equal(new[] { 0f, 1f, -1f, 1f, -1f, 0.5f }, output);
    }

    [Fact]
    public void Converter_Pcm16Stereo_SignedLittleEndian()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 16, 2, 48000);
        short[] input = { short.MaxValue, short.MinValue, 16384, -16384, 0, 0 };
        byte[] raw = Pcm16LittleEndian(input);

        float[] output = CaptureSampleConverter.ConvertToStereoFloat(raw, format);

        Assert.Equal(6, output.Length);
        Assert.Equal(32767f / 32768f, output[0]);
        Assert.Equal(-1f, output[1]);
        Assert.Equal(0.5f, output[2]);
        Assert.Equal(-0.5f, output[3]);
        Assert.Equal(0f, output[4]);
        Assert.Equal(0f, output[5]);
    }

    [Fact]
    public void Converter_Pcm24AndPcm32AndPcm8_LittleEndian()
    {
        // 24-bit stereo: +0.5, -0.5, -1.0, max positive.
        CaptureFormat pcm24 = CaptureFormat.Create(CaptureSampleKind.Pcm, 24, 24, 2, 48000);
        byte[] raw24 = Concat(
            Int24LittleEndian(0x400000), Int24LittleEndian(unchecked((int)0xC00000)),
            Int24LittleEndian(unchecked((int)0x800000)), Int24LittleEndian(0x7FFFFF));
        float[] out24 = CaptureSampleConverter.ConvertToStereoFloat(raw24, pcm24);
        Assert.Equal(4, out24.Length);
        Assert.Equal(0.5f, out24[0]);
        Assert.Equal(-0.5f, out24[1]);
        Assert.Equal(-1f, out24[2]);
        Assert.Equal(8388607f / 8388608f, out24[3]);

        CaptureFormat pcm32 = CaptureFormat.Create(CaptureSampleKind.Pcm, 32, 32, 2, 48000);
        byte[] raw32 = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(raw32.AsSpan(0, 4), 0x40000000);
        BinaryPrimitives.WriteInt32LittleEndian(raw32.AsSpan(4, 4), unchecked((int)0x80000000));
        float[] out32 = CaptureSampleConverter.ConvertToStereoFloat(raw32, pcm32);
        Assert.Equal(0.5f, out32[0]);
        Assert.Equal(-1f, out32[1]);

        // 8-bit PCM is unsigned: 0x80 -> 0, 0xFF -> 127/128, 0x00 -> -1, 0x40 -> -0.5.
        CaptureFormat pcm8 = CaptureFormat.Create(CaptureSampleKind.Pcm, 8, 8, 1, 48000);
        float[] out8 = CaptureSampleConverter.ConvertToStereoFloat(new byte[] { 0x80, 0xFF, 0x00, 0x40 }, pcm8);
        Assert.Equal(8, out8.Length);
        Assert.Equal(0f, out8[0]);
        Assert.Equal(0f, out8[1]);
        Assert.Equal(127f / 128f, out8[2]);
        Assert.Equal(127f / 128f, out8[3]);
        Assert.Equal(-1f, out8[4]);
        Assert.Equal(-1f, out8[5]);
        Assert.Equal(-0.5f, out8[6]);
        Assert.Equal(-0.5f, out8[7]);
    }

    [Fact]
    public void Converter_Pcm24In32ValidBits_LeftJustifiedContainer()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Pcm, 32, 24, 2, 48000);
        byte[] raw = new byte[8];
        // 24-bit values left-justified in a 32-bit container: 0.5, -1.0.
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0, 4), 0x40000000);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4, 4), unchecked((int)0x80000000));

        float[] output = CaptureSampleConverter.ConvertToStereoFloat(raw, format);

        Assert.Equal(0.5f, output[0]);
        Assert.Equal(-1f, output[1]);
    }

    [Fact]
    public void Converter_IgnoresTrailingPartialFrameAndValidatesDestination()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 2, 48000);
        byte[] frame = Float32LittleEndian(new[] { 0.5f, -0.5f });
        byte[] withPartial = frame.Concat(new byte[] { 0x01, 0x02, 0x03 }).ToArray();

        float[] output = CaptureSampleConverter.ConvertToStereoFloat(withPartial, format);

        Assert.Equal(new[] { 0.5f, -0.5f }, output);
        Assert.Equal(0, CaptureSampleConverter.ConvertToStereoFloat(Array.Empty<byte>(), format).Length);
        Assert.Equal(0, CaptureSampleConverter.ConvertToStereoFloat(new byte[] { 1, 2, 3 }, format).Length);

        var tooSmall = new float[1];
        Assert.Throws<ArgumentException>(() => CaptureSampleConverter.ConvertToStereoFloat(frame, format, tooSmall));
        Assert.Throws<ArgumentNullException>(() => CaptureSampleConverter.ConvertToStereoFloat(frame, null!));
    }

    // ---- Bounded queue -----------------------------------------------------

    [Fact]
    public void SampleQueue_DefaultCapacityCapsAtOneHundredMilliseconds()
    {
        AudioSampleQueue queue = AudioSampleQueue.CreateDefault();
        Assert.Equal(4800, queue.CapacityFrames);
        Assert.Equal(9600, queue.CapacitySamples);
        Assert.Equal(100, AudioSampleQueue.DefaultMaxLatencyMs);
        Assert.Equal(24000, AudioSampleQueue.ForDurationMs(500).CapacityFrames);
        Assert.Equal(2400, AudioSampleQueue.ForDurationMs(50, sampleRate: 48000).CapacityFrames);
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioSampleQueue(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioSampleQueue.ForDurationMs(0));
    }

    [Fact]
    public void SampleQueue_ReadsAndWritesFramesInOrder()
    {
        var queue = new AudioSampleQueue(10);
        queue.Write(Frames(1, 2, 3)); // 3 frames: (1,-1), (2,-2), (3,-3)

        Assert.Equal(3, queue.AvailableFrames);
        Assert.Equal(6, queue.AvailableSamples);

        var read = new float[8];
        int first = queue.Read(read, 4); // 2 frames
        Assert.Equal(4, first);
        Assert.Equal(new[] { 1f, -1f, 2f, -2f }, read[..4]);
        Assert.Equal(1, queue.AvailableFrames);

        int second = queue.Read(read, 8); // only 1 frame available
        Assert.Equal(2, second);
        Assert.Equal(new[] { 3f, -3f }, read[..2]);
        Assert.Equal(0, queue.AvailableSamples);

        Assert.Equal(0, queue.Read(read, 8));
        Assert.Equal(0, queue.Read(new float[8], 2)); // odd request rounds down
    }

    [Fact]
    public void SampleQueue_RoundsDownOddRequestsAndIgnoresTrailingOddSample()
    {
        var queue = new AudioSampleQueue(10);
        queue.Write(new[] { 1f, -1f, 2f, -2f, 3f, -3f, 4f }); // trailing 4 ignored
        Assert.Equal(6, queue.AvailableSamples);

        var read = new float[8];
        int got = queue.Read(read, 3); // rounds down to 2 samples (1 frame)
        Assert.Equal(2, got);
        Assert.Equal(1f, read[0]);
        Assert.Equal(-1f, read[1]);
        Assert.Equal(2, queue.AvailableFrames);
    }

    [Fact]
    public void SampleQueue_WrapsAroundAndPreservesOrder()
    {
        var queue = new AudioSampleQueue(4);
        queue.Write(Frames(1, 2, 3, 4));
        var read = new float[8];

        Assert.Equal(4, queue.Read(read, 4)); // consume frames 1,2
        Assert.Equal(new[] { 1f, -1f, 2f, -2f }, read[..4]);
        Assert.Equal(2, queue.AvailableFrames);

        queue.Write(Frames(5, 6)); // writes wrap the ring buffer; frames 3,4,5,6 now queued
        Assert.Equal(4, queue.AvailableFrames);
        Assert.Equal(0, queue.DroppedFrames);

        int got = queue.Read(read, 8);
        Assert.Equal(8, got);
        Assert.Equal(new[] { 3f, -3f, 4f, -4f, 5f, -5f, 6f, -6f }, read);
        Assert.Equal(0, queue.AvailableFrames);

        queue.Write(Frames(7, 8));
        Assert.Equal(4, queue.Read(read, 8));
        Assert.Equal(new[] { 7f, -7f, 8f, -8f }, read[..4]);
    }

    [Fact]
    public void SampleQueue_DropsOldestFramesWhenFull()
    {
        var queue = new AudioSampleQueue(4);
        queue.Write(Frames(0, 1, 2, 3, 4, 5)); // 6 frames into capacity 4 -> keep 2..5

        Assert.Equal(4, queue.AvailableFrames);
        Assert.Equal(2, queue.DroppedFrames);

        var read = new float[10];
        int got = queue.Read(read, 10);
        Assert.Equal(8, got);
        Assert.Equal(new[] { 2f, -2f, 3f, -3f, 4f, -4f, 5f, -5f }, read[..8]);

        // A single write larger than the capacity keeps only the newest capacity frames.
        queue.Clear();
        Assert.Equal(0, queue.DroppedFrames);
        queue.Write(Frames(10, 11, 12, 13, 14, 15, 16, 17, 18, 19)); // 10 frames into capacity 4
        Assert.Equal(6, queue.DroppedFrames);
        Assert.Equal(4, queue.AvailableFrames);
        Assert.Equal(8, queue.Read(read, 8));
        Assert.Equal(new[] { 16f, -16f, 17f, -17f, 18f, -18f, 19f, -19f }, read[..8]);
    }

    [Fact]
    public void SampleQueue_ClearResetsStateAndDroppedCounter()
    {
        var queue = new AudioSampleQueue(2);
        queue.Write(Frames(1, 2, 3, 4));
        Assert.Equal(2, queue.DroppedFrames);
        queue.Clear();
        Assert.Equal(0, queue.AvailableSamples);
        Assert.Equal(0, queue.DroppedFrames);
        queue.Write(Frames(5));
        var read = new float[2];
        Assert.Equal(2, queue.Read(read, 2));
        Assert.Equal(5f, read[0]);
    }

    [Fact]
    public async Task SampleQueue_ConcurrentWritersAndReader_KeepFramesIntact()
    {
        const int framesPerWriter = 500;
        var queue = new AudioSampleQueue(4 * 1000);
        Task[] writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < framesPerWriter; i++)
            {
                float value = (w + 1) * 1000f + i;
                queue.Write(new[] { value, -value });
            }
        })).ToArray();

        var received = new List<float>();
        var buffer = new float[64];
        Task reader = Task.Run(() =>
        {
            while (received.Count < 4 * framesPerWriter * 2)
            {
                int got = queue.Read(buffer, buffer.Length);
                if (got == 0)
                {
                    Thread.Yield();
                    continue;
                }

                for (int i = 0; i < got; i++)
                {
                    received.Add(buffer[i]);
                }
            }
        });

        await Task.WhenAll(writers.Append(reader));
        Assert.Equal(4 * framesPerWriter * 2, received.Count);
        // Every stereo frame must remain paired (L == -R); no torn frames from concurrent access.
        for (int i = 0; i < received.Count; i += 2)
        {
            Assert.Equal(-received[i], received[i + 1]);
        }

        Assert.Equal(0, queue.DroppedFrames);
    }

    // ---- CapturePipeline (conversion + WDL resampling) ---------------------

    [Fact]
    public void Pipeline_48kStereoFloat_PassesThroughUnchanged()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 2, 48000);
        var output = new AudioSampleQueue(48000);
        var pipeline = new CapturePipeline(format, output);

        Assert.False(pipeline.NeedsResampling);
        Assert.Same(format, pipeline.Format);
        Assert.Same(output, pipeline.Output);

        float[] input = { 0.5f, -0.5f, 0.25f, -0.25f, 0.125f, -0.125f };
        pipeline.Process(Float32LittleEndian(input));

        Assert.Equal(3, output.AvailableFrames);
        var read = new float[6];
        Assert.Equal(6, output.Read(read, 6));
        Assert.Equal(input, read);
        Assert.Equal(0, output.DroppedFrames);
    }

    [Fact]
    public void Pipeline_48kMonoAndPcm16_AreNormalizedToStereo()
    {
        // Mono float -> duplicated stereo.
        CaptureFormat mono = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 1, 48000);
        var monoOutput = new AudioSampleQueue(48000);
        new CapturePipeline(mono, monoOutput).Process(Float32LittleEndian(new[] { 0.5f, -0.25f }));
        var readMono = new float[4];
        Assert.Equal(4, monoOutput.Read(readMono, 4));
        Assert.Equal(new[] { 0.5f, 0.5f, -0.25f, -0.25f }, readMono);

        // PCM16 stereo -> floats.
        CaptureFormat pcm = CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 16, 2, 48000);
        var pcmOutput = new AudioSampleQueue(48000);
        new CapturePipeline(pcm, pcmOutput).Process(Pcm16LittleEndian(new short[] { 16384, -16384, 0, 0 }));
        var readPcm = new float[4];
        Assert.Equal(4, pcmOutput.Read(readPcm, 4));
        Assert.Equal(new[] { 0.5f, -0.5f, 0f, 0f }, readPcm);
    }

    [Fact]
    public void Pipeline_44k1FloatStereo_ResamplesTo48k()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 2, 44100);
        var output = new AudioSampleQueue(48000);
        var pipeline = new CapturePipeline(format, output);
        Assert.True(pipeline.NeedsResampling);

        // 0.2 s of constant 0.5 L / -0.25 R at 44.1 kHz, delivered in 10 ms callbacks.
        const int inputFrames = 8820;
        const int chunkFrames = 441;
        float[] chunk = new float[chunkFrames * 2];
        for (int i = 0; i < chunkFrames; i++)
        {
            chunk[i * 2] = 0.5f;
            chunk[i * 2 + 1] = -0.25f;
        }

        byte[] rawChunk = Float32LittleEndian(chunk);
        for (int sent = 0; sent < inputFrames; sent += chunkFrames)
        {
            pipeline.Process(rawChunk);
        }

        int outputFrames = output.AvailableFrames;
        // 0.2 s * 48000 = 9600 output frames; the resampler intentionally holds a
        // small (~30-frame, <1 ms) input tail in reserve to avoid flush/reset.
        Assert.InRange(outputFrames, 9550, 9610);

        var all = new float[output.CapacitySamples];
        int got = output.Read(all, all.Length);
        Assert.Equal(outputFrames * 2, got);

        // Mid-stream samples should be near the constant levels; endpoints tolerate resampler startup.
        for (int frame = 100; frame < outputFrames - 100; frame++)
        {
            Assert.InRange(all[frame * 2], 0.45f, 0.55f);
            Assert.InRange(all[frame * 2 + 1], -0.30f, -0.20f);
        }

        Assert.Equal(0, output.DroppedFrames);
    }

    [Fact]
    public void Pipeline_44k1Pcm16Mono_ConvertsAndResamples()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Pcm, 16, 16, 1, 44100);
        var output = new AudioSampleQueue(48000);
        var pipeline = new CapturePipeline(format, output);

        // 0.1 s of mono 0.25 at 44.1 kHz = 4410 frames, in 441-frame chunks.
        short[] chunk = Enumerable.Repeat((short)8192, 441).ToArray();
        byte[] rawChunk = Pcm16LittleEndian(chunk);
        for (int sent = 0; sent < 4410; sent += 441)
        {
            pipeline.Process(rawChunk);
        }

        int outputFrames = output.AvailableFrames;
        // 0.1 s * 48000 = 4800 output frames (minus the small buffered tail).
        Assert.InRange(outputFrames, 4750, 4810);

        var all = new float[output.CapacitySamples];
        int got = output.Read(all, all.Length);
        Assert.Equal(outputFrames * 2, got);
        for (int frame = 100; frame < outputFrames - 100; frame++)
        {
            Assert.InRange(all[frame * 2], 0.2f, 0.3f);
            Assert.InRange(all[frame * 2 + 1], 0.2f, 0.3f);
        }
    }

    [Fact]
    public void Pipeline_OutputQueueCapsBacklogAndCountsDroppedFrames()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 2, 48000);
        var output = new AudioSampleQueue(4); // only 4 frames of backlog allowed
        var pipeline = new CapturePipeline(format, output);
        // Exact binary fractions within [-1, 1] so float conversion is lossless and
        // no clamping occurs: frame i = (i * 0.0625, -i * 0.0625).
        float[] tenFrames = new float[20];
        for (int i = 0; i < 10; i++)
        {
            tenFrames[i * 2] = i * 0.0625f;
            tenFrames[i * 2 + 1] = -i * 0.0625f;
        }

        pipeline.Process(Float32LittleEndian(tenFrames));

        Assert.Equal(4, output.AvailableFrames);
        Assert.Equal(6, output.DroppedFrames);
        var read = new float[8];
        Assert.Equal(8, output.Read(read, 8));
        Assert.Equal(new[] { 0.375f, -0.375f, 0.4375f, -0.4375f, 0.5f, -0.5f, 0.5625f, -0.5625f }, read);
    }

    [Fact]
    public void Pipeline_HandlesEmptyAndPartialChunksGracefully()
    {
        CaptureFormat format = CaptureFormat.Create(CaptureSampleKind.Float, 32, 32, 2, 48000);
        var output = new AudioSampleQueue(100);
        var pipeline = new CapturePipeline(format, output);

        pipeline.Process(ReadOnlySpan<byte>.Empty);
        pipeline.Process(new byte[] { 1, 2, 3 }); // partial frame: ignored
        Assert.Equal(0, output.AvailableFrames);

        pipeline.Process(Float32LittleEndian(new[] { 0.5f, -0.5f }));
        Assert.Equal(1, output.AvailableFrames);
    }

    // ---- helpers -----------------------------------------------------------

    private static byte[] Float32LittleEndian(float[] samples)
    {
        var bytes = new byte[samples.Length * 4];
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * 4, 4), BitConverter.SingleToInt32Bits(samples[i]));
        }

        return bytes;
    }

    private static byte[] Pcm16LittleEndian(short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), samples[i]);
        }

        return bytes;
    }

    private static byte[] Int24LittleEndian(int value)
    {
        return new[] { (byte)(value & 0xFF), (byte)((value >> 8) & 0xFF), (byte)((value >> 16) & 0xFF) };
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    private static float[] Frames(params float[] values)
    {
        var samples = new float[values.Length * 2];
        for (int i = 0; i < values.Length; i++)
        {
            samples[i * 2] = values[i];
            samples[i * 2 + 1] = -values[i];
        }

        return samples;
    }
}
