using System;
using System.Windows.Media;
using LanSpeaker.Net;

namespace LanSpeaker;

internal static class UiBrushes
{
    public static readonly Brush Text = Create("#E6EDF7");
    public static readonly Brush Muted = Create("#8FA3BF");
    public static readonly Brush Subtle = Create("#6F86A6");
    public static readonly Brush Accent = Create("#38BDF8");
    public static readonly Brush Success = Create("#34D399");
    public static readonly Brush Warning = Create("#FBBF24");
    public static readonly Brush Error = Create("#F87171");
    public static readonly Brush Info = Create("#93C5FD");

    private static SolidColorBrush Create(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

/// <summary>Row model for the discovered-receiver list.</summary>
public sealed class DeviceRow
{
    private static readonly Brush AvailableDot = UiBrushes.Success;
    private static readonly Brush BusyDot = UiBrushes.Warning;
    private static readonly Brush AvailableBadgeBackground = Freeze("#14382E");
    private static readonly Brush AvailableBadgeForeground = Freeze("#6EE7B7");
    private static readonly Brush BusyBadgeBackground = Freeze("#3B2B12");
    private static readonly Brush BusyBadgeForeground = Freeze("#FCD34D");

    public DeviceRow(DiscoveredDevice device)
    {
        DeviceId = device.DeviceId;
        Name = device.DeviceName;
        IpAddress = device.IpAddressText;
        StateText = device.IsStreaming ? "Busy" : "Available";
        Subtitle = $"{device.IpAddressText}  ·  control {device.ControlPort} / audio {device.AudioPort}";
        StatusBrush = device.IsStreaming ? BusyDot : AvailableDot;
        BadgeBackground = device.IsStreaming ? BusyBadgeBackground : AvailableBadgeBackground;
        BadgeForeground = device.IsStreaming ? BusyBadgeForeground : AvailableBadgeForeground;
        IsStreaming = device.IsStreaming;
    }

    public string DeviceId { get; }
    public string Name { get; }
    public string IpAddress { get; }
    public string StateText { get; }
    public string Subtitle { get; }
    public Brush StatusBrush { get; }
    public Brush BadgeBackground { get; }
    public Brush BadgeForeground { get; }
    public bool IsStreaming { get; }

    public string Signature => $"{DeviceId}|{Name}|{IpAddress}|{StateText}";

    private static Brush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>Row model for the WASAPI output-device selector.</summary>
public sealed class AudioDeviceRow
{
    public AudioDeviceRow(string id, string displayName, bool isPlaceholder = false)
    {
        Id = id;
        DisplayName = displayName;
        IsPlaceholder = isPlaceholder;
    }

    public string Id { get; }
    public string DisplayName { get; }
    public bool IsPlaceholder { get; }
    public string Signature => $"{Id}|{DisplayName}";

    // Used by the ComboBox selection box and item templates when no explicit
    // template is applied; keeps the UI showing the friendly device name.
    public override string ToString() => DisplayName;
}

/// <summary>Row model for one event-log line.</summary>
public sealed class LogRow
{
    public LogRow(LogEntry entry)
    {
        TimeText = entry.Timestamp.ToString("HH:mm:ss");
        Message = entry.Message;
        LevelBrush = entry.Level switch
        {
            LogLevel.Success => UiBrushes.Success,
            LogLevel.Warning => UiBrushes.Warning,
            LogLevel.Error => UiBrushes.Error,
            _ => UiBrushes.Info,
        };
        LevelText = entry.Level.ToString();
    }

    public string TimeText { get; }
    public string Message { get; }
    public Brush LevelBrush { get; }
    public string LevelText { get; }
}
