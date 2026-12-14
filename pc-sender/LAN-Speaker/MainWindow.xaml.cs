using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LanSpeaker.Audio;
using LanSpeaker.Net;
using LanSpeaker.Protocol;

namespace LanSpeaker;

public partial class MainWindow : Window
{
    private const int MaxLogRows = 400;

    private static readonly Brush IdlePillBackground = MakeBrush("#13223A");
    private static readonly Brush IdlePillBorder = MakeBrush("#243654");
    private static readonly Brush SuccessPillBackground = MakeBrush("#0F332A");
    private static readonly Brush SuccessPillBorder = MakeBrush("#1D6B57");
    private static readonly Brush WarmPillBackground = MakeBrush("#3A2E14");
    private static readonly Brush WarmPillBorder = MakeBrush("#7A5A1A");
    private static readonly Brush InfoPillBackground = MakeBrush("#102C44");
    private static readonly Brush InfoPillBorder = MakeBrush("#1E5A82");
    private static readonly Brush ErrorPillBackground = MakeBrush("#3D1B23");
    private static readonly Brush ErrorPillBorder = MakeBrush("#7F2B36");
    private static readonly Brush IdleDot = MakeBrush("#64748B");
    private static readonly Brush WarningText = MakeBrush("#FCD34D");
    private static readonly Brush ErrorText = MakeBrush("#FCA5A5");
    private static readonly Brush FooterText = MakeBrush("#C9D6E8");

    private readonly SessionController _controller;
    private readonly ObservableCollection<DeviceRow> _deviceRows = new();
    private readonly ObservableCollection<AudioDeviceRow> _audioRows = new();
    private readonly ObservableCollection<LogRow> _logRows = new();
    private readonly DispatcherTimer _uiTimer;

    private TrayIconManager? _tray;
    private bool _uiReady;
    private bool _loaded;
    private bool _exiting;
    private bool _syncingTarget;
    private bool _syncingGain;
    private bool _syncingAudioCombo;
    private bool _syncingDeviceList;
    private bool _balloonShown;
    private string? _selectedDeviceId;
    private string _deviceSignature = string.Empty;
    private string _audioSignature = string.Empty;

    public MainWindow()
    {
        InitializeComponent();
        _controller = new SessionController();
        _controller.LogAdded += OnLogAdded;

        DeviceList.ItemsSource = _deviceRows;
        AudioDeviceCombo.ItemsSource = _audioRows;
        LogList.ItemsSource = _logRows;

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(150),
        };
        _uiTimer.Tick += OnUiTimerTick;
        _uiReady = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            int enabled = 1;
            // DWMWA_USE_IMMERSIVE_DARK_MODE (20 on current Windows 10/11, 19 on older builds).
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Dark title bar is cosmetic; keep the standard title bar.
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static Brush MakeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    // ---- Lifecycle ---------------------------------------------------------

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        try
        {
            _controller.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"Startup error: {ex.Message}");
        }

        try
        {
            _tray = new TrayIconManager();
            _tray.ShowRequested += OnTrayShowRequested;
            _tray.ExitRequested += OnTrayExitRequested;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"System tray icon unavailable: {ex.Message}");
        }

        _uiTimer.Start();
        RefreshUi();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exiting)
        {
            CleanupWindowResources();
            return;
        }

        // Closing the window only hides it; streaming keeps running in the tray.
        e.Cancel = true;
        HideToTray();
    }

    private void CleanupWindowResources()
    {
        try
        {
            _uiTimer.Stop();
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            // Timer already gone.
        }

        _controller.LogAdded -= OnLogAdded;
        TrayIconManager? tray = _tray;
        _tray = null;
        tray?.Dispose();
    }

    private void HideToTray()
    {
        if (_exiting)
        {
            return;
        }

        Hide();
        ShowInTaskbar = false;
        if (!_balloonShown && _tray is not null)
        {
            _balloonShown = true;
            _tray.ShowBalloon("LAN-Speaker is still running", "Audio streaming continues in the background. Double-click the tray icon to reopen.");
        }
    }

    private void ShowFromTray()
    {
        if (_exiting)
        {
            return;
        }

        ShowInTaskbar = true;
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void OnTrayShowRequested()
    {
        if (Dispatcher.CheckAccess())
        {
            ShowFromTray();
        }
        else
        {
            Dispatcher.BeginInvoke(new Action(ShowFromTray));
        }
    }

    private void OnTrayExitRequested()
    {
        if (Dispatcher.CheckAccess())
        {
            _ = ExitApplicationAsync();
        }
        else
        {
            Dispatcher.BeginInvoke(new Action(() => _ = ExitApplicationAsync()));
        }
    }

    private async Task ExitApplicationAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        try
        {
            _uiTimer.Stop();
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            // Timer already gone.
        }

        _controller.LogAdded -= OnLogAdded;
        TrayIconManager? tray = _tray;
        _tray = null;
        tray?.Dispose();

        try
        {
            await _controller.DisposeAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Shutdown continues even if a cleanup step fails.
        }

        try
        {
            Application.Current.Shutdown();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Application already shutting down.
        }
    }

    // ---- Logging -----------------------------------------------------------

    private void OnLogAdded(LogEntry entry)
    {
        if (Dispatcher.CheckAccess())
        {
            AppendLogRow(entry);
        }
        else
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() => AppendLogRow(entry)));
            }
            catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException or ObjectDisposedException)
            {
                // Dispatcher is shutting down; drop the line.
            }
        }
    }

    private void AppendLogRow(LogEntry entry)
    {
        if (_exiting)
        {
            return;
        }

        var row = new LogRow(entry);
        while (_logRows.Count >= MaxLogRows)
        {
            _logRows.RemoveAt(0);
        }

        _logRows.Add(row);
        if (LogList.IsLoaded)
        {
            try
            {
                LogList.ScrollIntoView(row);
            }
            catch (Exception ex) when (ex is InvalidOperationException)
            {
                // Auto-scroll is best effort.
            }
        }
    }

    private void AppendSystemLog(string message)
    {
        AppendLogRow(new LogEntry(DateTimeOffset.Now, LogLevel.Warning, message));
    }

    // ---- UI tick -----------------------------------------------------------

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        RefreshUi();
    }

    private void RefreshUi()
    {
        if (!_uiReady || _exiting)
        {
            return;
        }

        try
        {
            AppSnapshot snap = _controller.GetSnapshot();
            UpdateStatus(snap);
            UpdateDevices(snap);
            UpdateAudioDevices(snap);
            UpdateCapture(snap);
            UpdateGainMute(snap);
            UpdateModes(snap);
            UpdateButtons(snap);
            UpdateTelemetry(snap);
            UpdateTargetPlaceholder();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"UI refresh error: {ex.Message}");
        }
    }

    private void UpdateStatus(AppSnapshot snap)
    {
        ConnectionPhase phase = snap.Session.Phase;
        string pillText;
        Brush pillDot;
        Brush pillBackground;
        Brush pillBorder;
        Brush footerDot;

        switch (phase)
        {
            case ConnectionPhase.Connecting:
                pillText = "Connecting...";
                pillDot = UiBrushes.Warning;
                pillBackground = WarmPillBackground;
                pillBorder = WarmPillBorder;
                footerDot = UiBrushes.Warning;
                break;
            case ConnectionPhase.Handshaking:
                pillText = "Handshaking...";
                pillDot = UiBrushes.Warning;
                pillBackground = WarmPillBackground;
                pillBorder = WarmPillBorder;
                footerDot = UiBrushes.Warning;
                break;
            case ConnectionPhase.Connected:
                pillText = "Connected";
                pillDot = UiBrushes.Success;
                pillBackground = SuccessPillBackground;
                pillBorder = SuccessPillBorder;
                footerDot = snap.StatusIsError ? UiBrushes.Error : UiBrushes.Success;
                break;
            case ConnectionPhase.SwitchingMode:
                pillText = "Switching mode...";
                pillDot = UiBrushes.Accent;
                pillBackground = InfoPillBackground;
                pillBorder = InfoPillBorder;
                footerDot = UiBrushes.Warning;
                break;
            default:
                pillText = "Not connected";
                if (snap.StatusIsError)
                {
                    pillDot = UiBrushes.Error;
                    pillBackground = ErrorPillBackground;
                    pillBorder = ErrorPillBorder;
                }
                else
                {
                    pillDot = IdleDot;
                    pillBackground = IdlePillBackground;
                    pillBorder = IdlePillBorder;
                }

                footerDot = snap.StatusIsError ? UiBrushes.Error : IdleDot;
                break;
        }

        StatusPill.Background = pillBackground;
        StatusPill.BorderBrush = pillBorder;
        StatusPillDot.Fill = pillDot;
        StatusPillText.Text = pillText;
        StatusFooterDot.Fill = footerDot;
        StatusFooterText.Text = snap.StatusMessage;
        StatusFooterText.Foreground = snap.StatusIsError ? ErrorText : FooterText;
    }

    private void UpdateDevices(AppSnapshot snap)
    {
        IReadOnlyList<DiscoveredDevice> devices = snap.DiscoveredDevices;
        DeviceCountText.Text = devices.Count == 1 ? "1 found" : $"{devices.Count} found";

        string signature = string.Join("|", devices.Select(d => $"{d.DeviceId}:{d.DeviceName}:{d.IpAddressText}:{d.State}"));
        if (!string.Equals(signature, _deviceSignature, StringComparison.Ordinal))
        {
            _deviceSignature = signature;
            _syncingDeviceList = true;
            try
            {
                _deviceRows.Clear();
                foreach (DiscoveredDevice device in devices)
                {
                    _deviceRows.Add(new DeviceRow(device));
                }

                DeviceRow? match = _selectedDeviceId is null
                    ? null
                    : _deviceRows.FirstOrDefault(r => string.Equals(r.DeviceId, _selectedDeviceId, StringComparison.Ordinal));
                DeviceList.SelectedItem = match;
                if (_selectedDeviceId is not null && match is null)
                {
                    _selectedDeviceId = null;
                }
            }
            finally
            {
                _syncingDeviceList = false;
            }
        }

        bool hasDevices = devices.Count > 0;
        DeviceList.Visibility = hasDevices ? Visibility.Visible : Visibility.Collapsed;
        DeviceEmptyPanel.Visibility = hasDevices ? Visibility.Collapsed : Visibility.Visible;
        if (!hasDevices)
        {
            DeviceEmptyText.Text = snap.DiscoveryStarted
                ? "Searching for receivers on the local network...\nMake sure the LAN-Speaker Android receiver is listening on the same Wi-Fi."
                : "Discovery is unavailable. Enter the receiver's IP address and connect manually.";
        }
    }

    private void UpdateAudioDevices(AppSnapshot snap)
    {
        IReadOnlyList<CaptureDeviceInfo> devices = snap.AudioDevices;
        string signature = snap.AudioDevicesError is null
            ? string.Join("|", devices.Select(d => $"{d.Id}:{d.FriendlyName}:{d.IsDefault}"))
            : "error:" + snap.AudioDevicesError;

        if (!string.Equals(signature, _audioSignature, StringComparison.Ordinal))
        {
            _audioSignature = signature;
            _syncingAudioCombo = true;
            try
            {
                _audioRows.Clear();
                if (devices.Count == 0)
                {
                    _audioRows.Add(new AudioDeviceRow(string.Empty, "No audio output devices found", isPlaceholder: true));
                    AudioDeviceCombo.SelectedIndex = 0;
                }
                else
                {
                    foreach (CaptureDeviceInfo device in devices)
                    {
                        string label = device.IsDefault ? $"{device.FriendlyName}  ·  system default" : device.FriendlyName;
                        _audioRows.Add(new AudioDeviceRow(device.Id, label));
                    }

                    AudioDeviceRow? match = _audioRows.FirstOrDefault(r => string.Equals(r.Id, snap.SelectedAudioDeviceId, StringComparison.Ordinal));
                    AudioDeviceCombo.SelectedItem = match ?? _audioRows[0];
                }
            }
            finally
            {
                _syncingAudioCombo = false;
            }
        }
        else if (devices.Count > 0)
        {
            AudioDeviceRow? match = _audioRows.FirstOrDefault(r => string.Equals(r.Id, snap.SelectedAudioDeviceId, StringComparison.Ordinal));
            if (match is not null && !ReferenceEquals(AudioDeviceCombo.SelectedItem, match))
            {
                _syncingAudioCombo = true;
                try
                {
                    AudioDeviceCombo.SelectedItem = match;
                }
                finally
                {
                    _syncingAudioCombo = false;
                }
            }
        }

        AudioDeviceCombo.IsEnabled = devices.Count > 0;
        RefreshAudioButton.IsEnabled = !snap.IsActive;
    }

    private void UpdateCapture(AppSnapshot snap)
    {
        CaptureSnapshot capture = snap.Capture;
        if (capture.Running)
        {
            CaptureDot.Fill = UiBrushes.Success;
            CaptureStatusText.Foreground = UiBrushes.Muted;
            string format = string.IsNullOrEmpty(capture.FormatDescription) ? string.Empty : $" ({capture.FormatDescription})";
            CaptureStatusText.Text = $"Capturing: {capture.DeviceName ?? "audio output"}{format}";
        }
        else if (!string.IsNullOrEmpty(capture.LastError))
        {
            CaptureDot.Fill = UiBrushes.Warning;
            CaptureStatusText.Foreground = WarningText;
            CaptureStatusText.Text = capture.LastError;
        }
        else if (!string.IsNullOrEmpty(snap.AudioDevicesError))
        {
            CaptureDot.Fill = UiBrushes.Warning;
            CaptureStatusText.Foreground = WarningText;
            CaptureStatusText.Text = snap.AudioDevicesError;
        }
        else
        {
            CaptureDot.Fill = IdleDot;
            CaptureStatusText.Foreground = UiBrushes.Muted;
            CaptureStatusText.Text = "Capture idle";
        }
    }

    private void UpdateGainMute(AppSnapshot snap)
    {
        _syncingGain = true;
        try
        {
            GainSlider.Value = Math.Clamp(snap.GainPercent, 0f, 200f);
        }
        finally
        {
            _syncingGain = false;
        }

        GainValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0}%", snap.GainPercent);
        bool silent = snap.Muted || snap.GainPercent <= 0.5f;
        GainValueText.Foreground = silent ? UiBrushes.Warning : UiBrushes.Accent;

        if (MuteToggle.IsChecked != snap.Muted)
        {
            MuteToggle.IsChecked = snap.Muted;
        }

        MuteToggle.Content = snap.Muted ? "Muted" : "Mute";
    }

    private void UpdateModes(AppSnapshot snap)
    {
        AudioMode? pending = snap.PendingTargetMode;
        AudioMode checkedMode = pending ?? snap.DisplayMode;

        ModeLowRadio.IsChecked = checkedMode == AudioMode.Low;
        ModeBalancedRadio.IsChecked = checkedMode == AudioMode.Balanced;
        ModeMusicRadio.IsChecked = checkedMode == AudioMode.Music;

        bool enabled = snap.Session.Phase is ConnectionPhase.Idle or ConnectionPhase.Connected;
        ModeLowRadio.IsEnabled = enabled;
        ModeBalancedRadio.IsEnabled = enabled;
        ModeMusicRadio.IsEnabled = enabled;

        AudioMode display = snap.DisplayMode;
        ModeSpec spec = ModeSpecs.Get(display);
        if (pending is { } pendingMode)
        {
            ModeHintText.Text = $"Switching to {ModeName(pendingMode)} - waiting for receiver...";
            ModeHintText.Foreground = UiBrushes.Warning;
        }
        else if (snap.IsConnected)
        {
            ModeHintText.Text = $"Current mode: {ModeName(display)}  ·  {spec.PacketMs} ms packets";
            ModeHintText.Foreground = UiBrushes.Muted;
        }
        else
        {
            ModeHintText.Text = $"Preferred for next connection: {ModeName(display)}  ·  {spec.PacketMs} ms packets";
            ModeHintText.Foreground = UiBrushes.Muted;
        }
    }

    private void UpdateButtons(AppSnapshot snap)
    {
        ConnectButton.IsEnabled = snap.CanConnect;
        DisconnectButton.IsEnabled = snap.CanDisconnect;
        ConnectButton.Content = snap.Session.Phase switch
        {
            ConnectionPhase.Connecting => "Connecting...",
            ConnectionPhase.Handshaking => "Handshaking...",
            _ => "Connect",
        };

        TargetIpBox.IsEnabled = !snap.IsActive;
        DeviceList.IsEnabled = !snap.IsActive;
    }

    private void UpdateTelemetry(AppSnapshot snap)
    {
        bool active = snap.IsActive;
        ReceiverStatsSnapshot? receiver = snap.ReceiverStats;
        StatsMessage? stats = receiver?.Stats;

        SendBitrateText.Text = active ? FormatBitrate(snap.SendBitrateBps) : "—";
        SendBitrateText.Foreground = active ? UiBrushes.Accent : UiBrushes.Muted;
        AudioMode displayMode = snap.DisplayMode;
        CurrentModeText.Text = $"{ModeName(displayMode)} · {ModeSpecs.Get(displayMode).PacketMs} ms";

        if (stats is not null)
        {
            BufferText.Text = FormatMilliseconds(stats.BufferMs);
            LatencyText.Text = FormatMilliseconds(stats.LatencyMs);
            PlayingText.Text = stats.Playing ? "Playing" : "Prebuffering";
            PlayingText.Foreground = stats.Playing ? UiBrushes.Success : UiBrushes.Warning;

            ReceivedText.Text = FormatCount(stats.PacketsReceived);
            LostText.Text = FormatCount(stats.PacketsLost);
            LostText.Foreground = stats.PacketsLost > 0 ? WarningText : UiBrushes.Text;
            RecoveredText.Text = FormatCount(stats.PacketsRecovered);
            RecoveredText.Foreground = stats.PacketsRecovered > 0 ? UiBrushes.Success : UiBrushes.Text;
            NackReqText.Text = FormatCount(stats.NackRequests);
            UnderrunsText.Text = FormatCount(stats.Underruns);
            UnderrunsText.Foreground = stats.Underruns > 0 ? WarningText : UiBrushes.Text;
            JitterText.Text = FormatMilliseconds(stats.JitterMs);

            string age = receiver is null ? string.Empty : FormatAge(receiver.ReceivedAtMs);
            bool modeMatches = stats.Mode == displayMode;
            ReceiverStatsMeta.Text = modeMatches
                ? $"mode {ModeName(stats.Mode)}  ·  updated {age}"
                : $"mode {ModeName(stats.Mode)} (stale)  ·  updated {age}";
            ReceiverStatsMeta.Foreground = modeMatches ? UiBrushes.Subtle : UiBrushes.Warning;
        }
        else
        {
            BufferText.Text = "—";
            LatencyText.Text = "—";
            PlayingText.Text = "—";
            PlayingText.Foreground = UiBrushes.Muted;
            ReceivedText.Text = "—";
            LostText.Text = "—";
            LostText.Foreground = UiBrushes.Text;
            RecoveredText.Text = "—";
            RecoveredText.Foreground = UiBrushes.Text;
            NackReqText.Text = "—";
            UnderrunsText.Text = "—";
            UnderrunsText.Foreground = UiBrushes.Text;
            JitterText.Text = "—";
            ReceiverStatsMeta.Text = "no stats yet";
            ReceiverStatsMeta.Foreground = UiBrushes.Subtle;
        }

        if (active)
        {
            AudioSendStats local = snap.LocalStats;
            PacketsSentText.Text = FormatCount(local.PacketsSent);
            PayloadSentText.Text = FormatBytes(local.PayloadBytesSent);
            LocalNackText.Text = FormatCount(local.NackDatagramsReceived);
            RetransmitText.Text = FormatCount(local.RetransmittedPackets);
            SilenceText.Text = FormatCount(local.SilencePacketsSent);
            LocalStatsMeta.Text = snap.Session.Phase switch
            {
                ConnectionPhase.Connecting => "connecting...",
                ConnectionPhase.Handshaking => "handshaking...",
                ConnectionPhase.SwitchingMode => "paused for switch",
                _ => local.Paused ? "paused" : $"mode {ModeName(displayMode)}",
            };
        }
        else
        {
            PacketsSentText.Text = "—";
            PayloadSentText.Text = "—";
            LocalNackText.Text = "—";
            RetransmitText.Text = "—";
            SilenceText.Text = "—";
            LocalStatsMeta.Text = "waiting for a session";
        }
    }

    private void UpdateTargetPlaceholder()
    {
        if (TargetPlaceholder is null)
        {
            return;
        }

        TargetPlaceholder.Visibility = TargetIpBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- Event handlers ----------------------------------------------------

    private void OnTargetIpChanged(object sender, TextChangedEventArgs e)
    {
        UpdateTargetPlaceholder();
        if (!_uiReady || _syncingTarget)
        {
            return;
        }

        _controller.SetTargetText(TargetIpBox.Text);
        if (_selectedDeviceId is not null)
        {
            DeviceRow? selected = _deviceRows.FirstOrDefault(r => string.Equals(r.DeviceId, _selectedDeviceId, StringComparison.Ordinal));
            if (selected is null || !string.Equals(selected.IpAddress, TargetIpBox.Text.Trim(), StringComparison.Ordinal))
            {
                _selectedDeviceId = null;
                _syncingDeviceList = true;
                try
                {
                    DeviceList.SelectedItem = null;
                }
                finally
                {
                    _syncingDeviceList = false;
                }
            }
        }
    }

    private void OnDeviceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _syncingDeviceList)
        {
            return;
        }

        if (DeviceList.SelectedItem is not DeviceRow row)
        {
            return;
        }

        _selectedDeviceId = row.DeviceId;
        _syncingTarget = true;
        try
        {
            TargetIpBox.Text = row.IpAddress;
            TargetIpBox.CaretIndex = TargetIpBox.Text.Length;
        }
        finally
        {
            _syncingTarget = false;
        }

        _controller.SetTargetText(row.IpAddress);
        UpdateTargetPlaceholder();
    }

    private void OnDeviceDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_uiReady || _exiting || DeviceList.SelectedItem is not DeviceRow row)
        {
            return;
        }

        _selectedDeviceId = row.DeviceId;
        _syncingTarget = true;
        try
        {
            TargetIpBox.Text = row.IpAddress;
        }
        finally
        {
            _syncingTarget = false;
        }

        _controller.SetTargetText(row.IpAddress);
        UpdateTargetPlaceholder();
        _ = ConnectFromUiAsync();
    }

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        await ConnectFromUiAsync();
    }

    private async Task ConnectFromUiAsync()
    {
        if (_exiting)
        {
            return;
        }

        try
        {
            _controller.SetTargetText(TargetIpBox.Text);
            await _controller.ConnectAsync();
            RefreshUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"Connection error: {ex.Message}");
            RefreshUi();
        }
    }

    private async void OnDisconnectClick(object sender, RoutedEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        try
        {
            await _controller.DisconnectAsync("userStopped");
            RefreshUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"Disconnect error: {ex.Message}");
            RefreshUi();
        }
    }

    private async void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _exiting || sender is not RadioButton radio || radio.Tag is not string tag)
        {
            return;
        }

        AudioMode mode;
        switch (tag)
        {
            case "Low":
                mode = AudioMode.Low;
                break;
            case "Balanced":
                mode = AudioMode.Balanced;
                break;
            case "Music":
                mode = AudioMode.Music;
                break;
            default:
                return;
        }

        try
        {
            await _controller.SelectModeAsync(mode);
            RefreshUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"Mode switch error: {ex.Message}");
            RefreshUi();
        }
    }

    private void OnGainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _syncingGain)
        {
            return;
        }

        double value = Math.Clamp(e.NewValue, 0.0, 200.0);
        _controller.SetGainPercent(value);
        GainValueText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0}%", value);
        GainValueText.Foreground = value <= 0.5 ? UiBrushes.Warning : UiBrushes.Accent;
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _exiting)
        {
            return;
        }

        _controller.SetMuted(MuteToggle.IsChecked == true);
        RefreshUi();
    }

    private async void OnAudioDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _syncingAudioCombo || _exiting)
        {
            return;
        }

        if (AudioDeviceCombo.SelectedItem is not AudioDeviceRow row || row.IsPlaceholder || row.Id.Length == 0)
        {
            return;
        }

        try
        {
            await _controller.SelectAudioDeviceAsync(row.Id);
            RefreshUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"Audio device change error: {ex.Message}");
            RefreshUi();
        }
    }

    private async void OnRefreshAudioClick(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _exiting)
        {
            return;
        }

        try
        {
            await _controller.RefreshAudioDevicesAsync();
            RefreshUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"Audio device refresh error: {ex.Message}");
            RefreshUi();
        }
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        _logRows.Clear();
    }

    // ---- Formatting helpers ------------------------------------------------

    private static string ModeName(AudioMode mode) => mode switch
    {
        AudioMode.Low => "Low latency",
        AudioMode.Balanced => "Balanced",
        AudioMode.Music => "Music",
        _ => mode.ToString(),
    };

    private static string FormatBitrate(double bitsPerSecond)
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

    private static string FormatMilliseconds(double milliseconds)
    {
        return string.Format(CultureInfo.InvariantCulture, "{0:0.0} ms", milliseconds);
    }

    private static string FormatCount(long value)
    {
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static string FormatBytes(long bytes)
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

    private static string FormatAge(long receivedAtUnixMs)
    {
        double seconds = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - receivedAtUnixMs) / 1000.0;
        if (seconds < 0.05)
        {
            return "just now";
        }

        if (seconds > 5.0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0}s ago (stale)", seconds);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0:0.0}s ago", seconds);
    }
}
