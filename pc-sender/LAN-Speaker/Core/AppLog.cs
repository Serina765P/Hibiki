using System;

namespace LanSpeaker;

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>One timestamped line in the UI event log.</summary>
public sealed record LogEntry(DateTimeOffset Timestamp, LogLevel Level, string Message);
