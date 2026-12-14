using System;
using LanSpeaker.Protocol;

namespace LanSpeaker.Core;

/// <summary>
/// Pure audio send-side state: current mode, 32-bit sequence counter, running and
/// paused flags. It encodes the sequencing rules from §5.3 and §4.3 so they can be
/// unit tested without sockets or an audio device:
///  - Start (handshake complete / fresh session): mode applied, sequence = 0, running.
///  - Pause (PC-initiated mode switch): stop emitting, keep sequence and mode.
///  - Resume (switch rejected): continue from the next sequence, mode unchanged.
///  - SwitchModeAndPause (successful switch): new mode, sequence = 0, stay paused
///    until Resume so the caller can send modeChanged first.
///  - Stop: no further packets.
/// </summary>
public sealed class SendCursor
{
    private readonly SendSequence _sequence = new();

    public SendCursor(AudioMode mode)
    {
        Mode = mode;
    }

    public AudioMode Mode { get; private set; }
    public bool Running { get; private set; }
    public bool Paused { get; private set; }
    public uint NextSequence => _sequence.Next;
    public bool CanSend => Running && !Paused;

    public void Start(AudioMode mode)
    {
        Mode = mode;
        _sequence.Reset();
        Running = true;
        Paused = false;
    }

    public void Pause()
    {
        Paused = true;
    }

    public void Resume()
    {
        if (Running)
        {
            Paused = false;
        }
    }

    public void SwitchModeAndPause(AudioMode mode)
    {
        Mode = mode;
        _sequence.Reset();
        Paused = true;
    }

    public void Stop()
    {
        Running = false;
        Paused = false;
    }

    /// <summary>Reserves the next sequence number for a main packet; caller must check <see cref="CanSend"/>.</summary>
    public uint TakeSequence()
    {
        if (!CanSend)
        {
            throw new InvalidOperationException("Cannot take a sequence number while audio sending is stopped or paused.");
        }

        return _sequence.Take();
    }

    /// <summary>Returns the sequence number the next main packet would use without consuming it.</summary>
    public uint PeekSequence() => _sequence.Next;
}
