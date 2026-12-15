using System;
using System.Windows.Media;
using LanSpeaker.Net;

namespace LanSpeaker;

internal static class UiBrushes
{
    public static readonly Brush Text = Create("#172033");
    public static readonly Brush Muted = Create("#5C6A80");
    public static readonly Brush Subtle = Create("#66758B");
    public static readonly Brush Accent = Create("#3B5BEF");
    public static readonly Brush Success = Create("#0F8A63");
    public static readonly Brush Warning = Create("#B56A0A");
    public static readonly Brush Error = Create("#C63D34");
    public static readonly Brush Info = Create("#3B5BEF");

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
    private static readonly Brush AvailableBadgeBackground = Freeze("#E7F7F0");
    private static readonly Brush AvailableBadgeForeground = Freeze("#0E7C58");
    private static readonly Brush BusyBadgeBackground = Freeze("#FFF4E3");
    private static readonly Brush BusyBadgeForeground = Freeze("#9A5A00");

    public DeviceRow(DiscoveredDevice device)
    {
        DeviceId = device.DeviceId;
        Name = device.DeviceName;
        IpAddress = device.IpAddressText;
        StateText = UiText.DeviceState(device.IsStreaming);
        Subtitle = $"{device.IpAddressText}  ·  控制端口 {device.ControlPort} / 音频端口 {device.AudioPort}";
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

    public override string ToString() => $"{Name}，{IpAddress}，{StateText}";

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
        LevelText = entry.Level switch
        {
            LogLevel.Success => "成功",
            LogLevel.Warning => "警告",
            LogLevel.Error => "错误",
            _ => "信息",
        };
    }

    public string TimeText { get; }
    public string Message { get; }
    public Brush LevelBrush { get; }
    public string LevelText { get; }
}
