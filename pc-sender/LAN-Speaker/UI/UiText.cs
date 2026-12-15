using System;
using System.Globalization;
using LanSpeaker.Protocol;

namespace LanSpeaker;

/// <summary>
/// Simplified Chinese presentation strings and unit formatting shared by the
/// main window and the diagnostics panel.
/// </summary>
internal static class UiText
{
    public static string ModeName(AudioMode mode) => mode switch
    {
        AudioMode.Low => "低延迟",
        AudioMode.Balanced => "均衡",
        AudioMode.Music => "音乐",
        _ => mode.ToString(),
    };

    public static string DeviceState(bool busy) => busy ? "占用中" : "可用";

    public static string FormatBitrate(double bitsPerSecond)
    {
        if (!double.IsFinite(bitsPerSecond) || bitsPerSecond <= 0)
        {
            return "0.00 Mbps";
        }

        if (bitsPerSecond >= 1_000_000)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.00} Mbps", bitsPerSecond / 1_000_000.0);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0} kbps", bitsPerSecond / 1_000.0);
    }

    public static string FormatMilliseconds(double milliseconds)
    {
        return string.Format(CultureInfo.InvariantCulture, "{0:0.0} ms", milliseconds);
    }

    public static string FormatCount(long value)
    {
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1_000_000)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.00} MB", bytes / 1_000_000.0);
        }

        if (bytes >= 1_000)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.0} KB", bytes / 1_000.0);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);
    }

    public static double AgeSeconds(long receivedAtUnixMs)
    {
        double seconds = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - receivedAtUnixMs) / 1000.0;
        return Math.Max(0.0, seconds);
    }

    public static string FormatAge(long receivedAtUnixMs)
    {
        double seconds = AgeSeconds(receivedAtUnixMs);
        if (seconds < 0.05)
        {
            return "刚刚";
        }

        if (seconds > 5.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.0} 秒前（已过期）", seconds);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0.0} 秒前", seconds);
    }
}
