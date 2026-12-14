using System;
using System.Collections.Generic;

namespace LanSpeaker.Protocol;

/// <summary>Error codes defined for the control-channel <c>error</c> message.</summary>
public static class ProtocolErrorCodes
{
    public const string BadJson = "badJson";
    public const string UnsupportedVersion = "unsupportedVersion";
    public const string BadMessage = "badMessage";
    public const string Busy = "busy";
    public const string InvalidMode = "invalidMode";
    public const string SwitchInProgress = "switchInProgress";
    public const string Timeout = "timeout";
    public const string InternalError = "internalError";

    public static readonly IReadOnlyList<string> All = new[]
    {
        BadJson, UnsupportedVersion, BadMessage, Busy, InvalidMode, SwitchInProgress, Timeout, InternalError,
    };

    public static bool IsValid(string? code)
    {
        if (code is null)
        {
            return false;
        }

        foreach (string known in All)
        {
            if (string.Equals(code, known, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Error codes allowed on a failed <c>modeChanged</c> response.</summary>
public static class ModeSwitchErrorCodes
{
    public const string InvalidMode = "invalidMode";
    public const string SwitchInProgress = "switchInProgress";
    public const string InternalError = "internalError";

    public static bool IsValid(string? code) =>
        code is InvalidMode or SwitchInProgress or InternalError;
}

/// <summary>
/// Thrown when a wire message violates the frozen protocol. <see cref="ErrorCode"/>
/// is the control-channel error code the sender should report (<c>badJson</c> or
/// <c>badMessage</c>), or <c>badMessage</c> for binary audio/NACK datagrams.
/// </summary>
public sealed class ProtocolFormatException : Exception
{
    public ProtocolFormatException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }

    public bool IsBadJson => string.Equals(ErrorCode, ProtocolErrorCodes.BadJson, StringComparison.Ordinal);

    public static ProtocolFormatException BadJson(string message) => new(ProtocolErrorCodes.BadJson, message);

    public static ProtocolFormatException BadMessage(string message) => new(ProtocolErrorCodes.BadMessage, message);
}
