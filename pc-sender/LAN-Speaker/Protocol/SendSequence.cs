using System;

namespace LanSpeaker.Protocol;

/// <summary>
/// 32-bit audio sequence counter. Starts at 0 after handshake and after every
/// successful mode switch, increments per main packet and wraps 0xFFFFFFFF -> 0.
/// </summary>
public sealed class SendSequence
{
    private uint _next;

    public SendSequence(uint start = 0)
    {
        _next = start;
    }

    /// <summary>The sequence number that the next main packet will carry.</summary>
    public uint Next => _next;

    /// <summary>Returns the current sequence number and advances (wrapping at 2^32).</summary>
    public uint Take()
    {
        uint value = _next;
        _next = unchecked(_next + 1);
        return value;
    }

    public void Reset() => _next = 0;
}
