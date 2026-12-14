using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LanSpeaker.Net;
using LanSpeaker.Protocol;
using Xunit;

namespace LanSpeaker.Tests;

public sealed class NdjsonLineReaderTests
{
    [Fact]
    public async Task ReadsMultipleNewlineTerminatedLines()
    {
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes("one\ntwo\nthree\n")));

        Assert.Equal("one", await ReadLineTextAsync(reader));
        Assert.Equal("two", await ReadLineTextAsync(reader));
        Assert.Equal("three", await ReadLineTextAsync(reader));
        LineReadResult end = await reader.ReadLineAsync(CancellationToken.None);
        Assert.Equal(LineReadKind.EndOfStream, end.Kind);
        Assert.Null(end.Line);
    }

    [Fact]
    public async Task StripsCrLfTerminatorsAndAcceptsMixedEndings()
    {
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes("alpha\r\nbeta\ngamma\r\n")));

        Assert.Equal("alpha", await ReadLineTextAsync(reader));
        Assert.Equal("beta", await ReadLineTextAsync(reader));
        Assert.Equal("gamma", await ReadLineTextAsync(reader));
        Assert.Equal(LineReadKind.EndOfStream, (await reader.ReadLineAsync(CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task EmptyLinesAreReturnedAsEmptyByteArrays()
    {
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes("\n\r\n\n")));

        LineReadResult first = await reader.ReadLineAsync(CancellationToken.None);
        LineReadResult second = await reader.ReadLineAsync(CancellationToken.None);
        LineReadResult third = await reader.ReadLineAsync(CancellationToken.None);

        Assert.Equal(LineReadKind.Line, first.Kind);
        Assert.Empty(first.Line!);
        Assert.Equal(LineReadKind.Line, second.Kind);
        Assert.Empty(second.Line!);
        Assert.Equal(LineReadKind.Line, third.Kind);
        Assert.Empty(third.Line!);
        Assert.Equal(LineReadKind.EndOfStream, (await reader.ReadLineAsync(CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task PartialLineAtEndOfStream_IsDiscardedAsEndOfStream()
    {
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes("complete\npartial")));

        Assert.Equal("complete", await ReadLineTextAsync(reader));
        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);
        Assert.Equal(LineReadKind.EndOfStream, result.Kind);
        Assert.Null(result.Line);
    }

    [Fact]
    public async Task LineAtMaximumLength4096_IsAccepted()
    {
        string max = new('a', ProtocolConstants.ControlMaxLineBytes);
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes(max + "\n")));

        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);
        Assert.Equal(LineReadKind.Line, result.Kind);
        Assert.Equal(4096, result.Line!.Length);
        Assert.Equal(max, Encoding.UTF8.GetString(result.Line));
    }

    [Fact]
    public async Task LineAtMaximumLengthWithCrLf_IsAccepted()
    {
        string max = new('a', ProtocolConstants.ControlMaxLineBytes);
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes(max + "\r\n")));

        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);
        Assert.Equal(LineReadKind.Line, result.Kind);
        Assert.Equal(4096, result.Line!.Length);
        Assert.Equal(max, Encoding.UTF8.GetString(result.Line));
    }

    [Fact]
    public async Task LineOf4097Bytes_IsTooLong()
    {
        string tooLong = new('a', ProtocolConstants.ControlMaxLineBytes + 1);
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes(tooLong + "\n")));

        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);
        Assert.Equal(LineReadKind.LineTooLong, result.Kind);
        Assert.Null(result.Line);
    }

    [Fact]
    public async Task LineOf4097BytesWithCrLf_IsTooLong()
    {
        string tooLong = new('a', ProtocolConstants.ControlMaxLineBytes + 1);
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes(tooLong + "\r\n")));

        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);
        Assert.Equal(LineReadKind.LineTooLong, result.Kind);
    }

    [Fact]
    public async Task LineWith4096ContentPlusCarriageReturnAndExtraByte_IsTooLong()
    {
        string content = new string('a', ProtocolConstants.ControlMaxLineBytes) + "\rb";
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes(content + "\n")));

        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);
        Assert.Equal(LineReadKind.LineTooLong, result.Kind);
    }

    [Fact]
    public async Task HugeUnterminatedLine_ReturnsTooLongWithoutBufferingItAll()
    {
        byte[] huge = Encoding.UTF8.GetBytes(new string('x', 50_000));
        var stream = new MemoryStream(huge);
        var reader = new NdjsonLineReader(stream);

        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);

        Assert.Equal(LineReadKind.LineTooLong, result.Kind);
        // The reader stops as soon as the limit is exceeded instead of reading the whole stream.
        Assert.True(stream.Position < huge.Length, $"Stream position {stream.Position} should be well before {huge.Length}.");
    }

    [Fact]
    public async Task HandlesArbitraryTcpChunkingIncludingSplitCrLf()
    {
        // One byte at a time forces CR/LF and JSON tokens to be split across reads.
        var bytes = Encoding.UTF8.GetBytes("{\"type\":\"bye\"}\r\n{\"type\":\"heartbeat\",\"seq\":1,\"clientTimeMs\":0}\nlast");
        var reader = new NdjsonLineReader(new ChunkedStream(bytes, maxChunk: 1));

        Assert.Equal("{\"type\":\"bye\"}", await ReadLineTextAsync(reader));
        Assert.Equal("{\"type\":\"heartbeat\",\"seq\":1,\"clientTimeMs\":0}", await ReadLineTextAsync(reader));
        Assert.Equal(LineReadKind.EndOfStream, (await reader.ReadLineAsync(CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task RawNonUtf8BytesArePassedThroughForTheCodecToReject()
    {
        byte[] line = { 0xFF, 0xFE, (byte)'\n' };
        var reader = new NdjsonLineReader(new MemoryStream(line));

        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);

        Assert.Equal(LineReadKind.Line, result.Kind);
        Assert.Equal(new byte[] { 0xFF, 0xFE }, result.Line);
        Assert.False(ControlMessageCodec.TryParse(result.Line, out _, out ProtocolFormatException? error));
        Assert.Equal(ProtocolErrorCodes.BadJson, error!.ErrorCode);
    }

    [Fact]
    public async Task PreCancelledToken_ThrowsOperationCanceled()
    {
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes("line\n")));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadLineAsync(cts.Token));
    }

    [Fact]
    public async Task CancellationDuringBlockedRead_StopsWaiting()
    {
        using var stream = new NeverEndingStream();
        var reader = new NdjsonLineReader(stream);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadLineAsync(cts.Token));
    }

    [Fact]
    public async Task ControlVectors_RoundTripThroughLineReader()
    {
        TestVectors vectors = TestVectors.Load();
        string ndjson = string.Concat(vectors.ControlMessages.Select(v => v.Line + "\n"));
        var reader = new NdjsonLineReader(new MemoryStream(Encoding.UTF8.GetBytes(ndjson)));

        foreach (ControlMessageVector expected in vectors.ControlMessages)
        {
            LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);
            Assert.Equal(LineReadKind.Line, result.Kind);
            ControlMessage parsed = ControlMessageCodec.Parse(result.Line);
            Assert.Equal(expected.Type, parsed.Type);
        }

        Assert.Equal(LineReadKind.EndOfStream, (await reader.ReadLineAsync(CancellationToken.None)).Kind);
    }

    private static async Task<string> ReadLineTextAsync(NdjsonLineReader reader)
    {
        LineReadResult result = await reader.ReadLineAsync(CancellationToken.None);
        Assert.Equal(LineReadKind.Line, result.Kind);
        Assert.NotNull(result.Line);
        return Encoding.UTF8.GetString(result.Line!);
    }

    private sealed class ChunkedStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxChunk;
        private int _position;

        public ChunkedStream(byte[] data, int maxChunk)
        {
            _data = data;
            _maxChunk = maxChunk;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int available = Math.Min(Math.Min(count, _maxChunk), _data.Length - _position);
            if (available <= 0)
            {
                return 0;
            }

            Array.Copy(_data, _position, buffer, offset, available);
            _position += available;
            return available;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int available = Math.Min(Math.Min(buffer.Length, _maxChunk), _data.Length - _position);
            if (available <= 0)
            {
                return ValueTask.FromResult(0);
            }

            _data.AsSpan(_position, available).CopyTo(buffer.Span);
            _position += available;
            return ValueTask.FromResult(available);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class NeverEndingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
