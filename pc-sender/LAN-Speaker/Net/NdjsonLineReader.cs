using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LanSpeaker.Protocol;

namespace LanSpeaker.Net;

public enum LineReadKind
{
    Line,
    EndOfStream,
    LineTooLong,
}

public readonly record struct LineReadResult(LineReadKind Kind, byte[]? Line)
{
    public static LineReadResult ForLine(byte[] line) => new(LineReadKind.Line, line);

    public static LineReadResult EndOfStream => new(LineReadKind.EndOfStream, null);

    public static LineReadResult TooLong => new(LineReadKind.LineTooLong, null);
}

/// <summary>
/// NDJSON line reader for the TCP control channel. Enforces the 4096-byte line
/// limit DURING reading (so a malicious peer cannot make us buffer unbounded
/// data), accepts both \n and \r\n terminators, and never allocates beyond the
/// limit. A partial line at EOF is treated as end-of-stream.
/// </summary>
public sealed class NdjsonLineReader
{
    private readonly Stream _stream;
    private readonly byte[] _readBuffer = new byte[4096];
    private int _offset;
    private int _count;

    public NdjsonLineReader(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public async ValueTask<LineReadResult> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = new List<byte>(128);
        while (true)
        {
            if (_offset >= _count)
            {
                int read = await _stream.ReadAsync(_readBuffer.AsMemory(0, _readBuffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    return LineReadResult.EndOfStream;
                }

                _offset = 0;
                _count = read;
            }

            while (_offset < _count)
            {
                byte value = _readBuffer[_offset++];
                if (value == (byte)'\n')
                {
                    if (line.Count > 0 && line[^1] == (byte)'\r')
                    {
                        line.RemoveAt(line.Count - 1);
                    }

                    if (line.Count > ProtocolConstants.ControlMaxLineBytes)
                    {
                        return LineReadResult.TooLong;
                    }

                    return LineReadResult.ForLine(line.ToArray());
                }

                line.Add(value);

                // A CR immediately before LF does not count toward the 4096-byte
                // content limit; wait for the LF to decide.
                if (line.Count == ProtocolConstants.ControlMaxLineBytes + 1 && line[^1] == (byte)'\r')
                {
                    continue;
                }

                if (line.Count > ProtocolConstants.ControlMaxLineBytes)
                {
                    return LineReadResult.TooLong;
                }
            }
        }
    }
}
