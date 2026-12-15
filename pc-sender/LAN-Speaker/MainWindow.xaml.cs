using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LanSpeaker.Audio;
using LanSpeaker.Net;
using LanSpeaker.Protocol;

namespace LanSpeaker;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private const int MaxLogRows = 400;

    private static readonly Brush IdleDot = MakeBrush("#94A3B8");
    private static readonly Brush FooterText = MakeBrush("#5C6A80");
    private static readonly Brush HeroDotIdle = MakeBrush("#CBD5E1");
    private static readonly Brush HeroDotWarning = MakeBrush("#FCD34D");
    private static readonly Brush HeroDotSuccess = MakeBrush("#86EFAC");
    private static readonly Brush HeroDotInfo = MakeBrush("#BFDBFE");
    private static readonly Brush HeroDotError = MakeBrush("#FCA5A5");
    private static readonly Brush HeroButtonLightBackground = MakeBrush("#FFFFFF");
    private static readonly Brush HeroButtonLightForeground = MakeBrush("#1B2A6B");
    private static readonly Brush HeroButtonLightBorder = MakeBrush("#00FFFFFF");
    private static readonly Brush HeroButtonGlassBackground = MakeBrush("#26FFFFFF");
    private static readonly Brush HeroButtonGlassForeground = MakeBrush("#FFFFFF");
    private static readonly Brush HeroButtonGlassBorder = MakeBrush("#5CFFFFFF");

    private readonly SessionController _controller;
    private readonly ObservableCollection<DeviceRow> _deviceRows = new();
    private readonly ObservableCollection<AudioDeviceRow> _audioRows = new();
    private readonly ObservableCollection<LogRow> _logRows = new();
    private readonly DispatcherTimer _uiTimer;

    private TrayIconManager? _tray;
    private DiagnosticsWindow? _diagnosticsWindow;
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
    private bool _audioSignatureInitialized;

    public MainWindow()
    {
        InitializeComponent();
        App.FitWindowToWorkArea(this);
        _controller = new SessionController();
        _controller.LogAdded += OnLogAdded;

        DeviceList.ItemsSource = _deviceRows;
        AudioDeviceCombo.ItemsSource = _audioRows;

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(150),
        };
        _uiTimer.Tick += OnUiTimerTick;
        _uiReady = true;
    }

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
            AppendSystemLog($"启动失败：{ex.Message}");
        }

        try
        {
            _tray = new TrayIconManager();
            _tray.ShowRequested += OnTrayShowRequested;
            _tray.ExitRequested += OnTrayExitRequested;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"系统托盘图标不可用：{ex.Message}");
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
        CloseDiagnosticsWindow();
        TrayIconManager? tray = _tray;
        _tray = null;
        tray?.Dispose();
    }

    private void CloseDiagnosticsWindow()
    {
        DiagnosticsWindow? window = _diagnosticsWindow;
        _diagnosticsWindow = null;
        if (window is null)
        {
            return;
        }

        try
        {
            window.Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Already closing.
        }
    }

    private void HideToTray()
    {
        if (_exiting)
        {
            return;
        }

        CloseDiagnosticsWindow();
        Hide();
        ShowInTaskbar = false;
        if (!_balloonShown && _tray is not null)
        {
            _balloonShown = true;
            _tray.ShowBalloon(
                "LAN-Speaker 仍在运行",
                "声音发送会在后台继续。双击托盘图标可重新打开窗口。");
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
        CloseDiagnosticsWindow();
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

        while (_logRows.Count >= MaxLogRows)
        {
            _logRows.RemoveAt(0);
        }

        _logRows.Add(new LogRow(entry));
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
            UpdateHero(snap);
            UpdateFooter(snap);
            UpdateDevices(snap);
            UpdateAudioDevices(snap);
            UpdateCapture(snap);
            UpdateGainMute(snap);
            UpdateModes(snap);
            UpdateButtons(snap);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"界面刷新失败：{ex.Message}");
        }
    }

    private void UpdateHero(AppSnapshot snap)
    {
        ConnectionPhase phase = UiConnectionState.EffectivePhase(snap.Session.Phase, snap.CanDisconnect);
        AudioMode displayMode = snap.DisplayMode;
        string modeName = UiText.ModeName(displayMode);
        bool hasTarget = !string.IsNullOrWhiteSpace(snap.TargetText);
        string target = snap.TargetText.Trim();

        string pillText;
        string title;
        string subtitle;
        Brush dot;

        switch (phase)
        {
            case ConnectionPhase.Connecting:
                pillText = "正在连接";
                title = "正在连接接收端…";
                subtitle = hasTarget ? $"正在连接 {target}，请稍候。" : "正在建立连接，请稍候。";
                dot = HeroDotWarning;
                break;
            case ConnectionPhase.Handshaking:
                pillText = "正在握手";
                title = "正在建立音频会话…";
                subtitle = hasTarget ? $"已连接 {target}，正在确认播放参数。" : "正在确认播放参数，请稍候。";
                dot = HeroDotWarning;
                break;
            case ConnectionPhase.Connected:
                pillText = "已连接";
                title = string.IsNullOrWhiteSpace(snap.Session.ReceiverName)
                    ? (string.IsNullOrWhiteSpace(snap.ReceiverIp) ? "接收端" : snap.ReceiverIp!)
                    : snap.Session.ReceiverName!;
                subtitle = $"{snap.ReceiverIp ?? "未知地址"} · {modeName}模式 · 正在发送电脑声音";
                dot = HeroDotSuccess;
                break;
            case ConnectionPhase.SwitchingMode:
                pillText = "正在切换";
                title = string.IsNullOrWhiteSpace(snap.Session.ReceiverName)
                    ? (string.IsNullOrWhiteSpace(snap.ReceiverIp) ? "接收端" : snap.ReceiverIp!)
                    : snap.Session.ReceiverName!;
                subtitle = snap.PendingTargetMode is { } pending
                    ? $"正在切换到{UiText.ModeName(pending)}模式，请稍候…"
                    : "正在切换播放模式，请稍候…";
                dot = HeroDotInfo;
                break;
            default:
                if (snap.StatusIsError)
                {
                    pillText = "连接异常";
                    title = "让电脑的声音，从手机播放";
                    subtitle = "连接失败或已中断，请检查接收端与网络设置。";
                    dot = HeroDotError;
                }
                else
                {
                    pillText = "未连接";
                    title = "让电脑的声音，从手机播放";
                    subtitle = hasTarget
                        ? $"已选择 {target}，点击“连接设备”开始。"
                        : "选择同一 Wi-Fi 下的 Android 接收端，然后开始连接。";
                    dot = HeroDotIdle;
                }

                break;
        }

        HeroStatusDot.Fill = dot;
        HeroStatusText.Text = pillText;
        HeroTitleText.Text = title;
        HeroSubtitleText.Text = subtitle;
    }

    private void UpdateFooter(AppSnapshot snap)
    {
        ConnectionPhase phase = UiConnectionState.EffectivePhase(snap.Session.Phase, snap.CanDisconnect);
        string message;
        Brush dot;
        Brush textBrush = FooterText;

        if (snap.StatusIsError)
        {
            message = "操作未完成或连接异常，打开调试面板可查看详细原因。";
            dot = UiBrushes.Error;
            textBrush = UiBrushes.Error;
        }
        else
        {
            switch (phase)
            {
                case ConnectionPhase.Connecting:
                    message = "正在连接接收端…";
                    dot = UiBrushes.Warning;
                    break;
                case ConnectionPhase.Handshaking:
                    message = "正在建立音频会话…";
                    dot = UiBrushes.Warning;
                    break;
                case ConnectionPhase.Connected:
                    message = "已连接，电脑正在播放的声音会实时发送到接收端。";
                    dot = UiBrushes.Success;
                    break;
                case ConnectionPhase.SwitchingMode:
                    message = "正在切换播放模式，请稍候…";
                    dot = UiBrushes.Warning;
                    break;
                default:
                    bool hasTarget = !string.IsNullOrWhiteSpace(snap.TargetText);
                    message = hasTarget
                        ? "准备就绪，点击“连接设备”开始。"
                        : "准备就绪。选择接收端或输入 IP 地址后即可连接。";
                    dot = IdleDot;
                    break;
            }
        }

        StatusFooterDot.Fill = dot;
        StatusFooterText.Text = message;
        StatusFooterText.Foreground = textBrush;
        StatusFooterText.ToolTip = snap.StatusIsError ? snap.StatusMessage : null;
    }

    private void UpdateDevices(AppSnapshot snap)
    {
        IReadOnlyList<DiscoveredDevice> devices = snap.DiscoveredDevices;
        DeviceCountText.Text = devices.Count == 0 ? "未发现设备" : $"{devices.Count} 台";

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
                ? "正在搜索同一局域网内的接收端…\n请确认 Android 端已开启接收服务，并与电脑连接同一个 Wi-Fi。"
                : "自动发现不可用。\n请在下方输入接收端 IP 地址或主机名后连接。";
        }
    }

    private void UpdateAudioDevices(AppSnapshot snap)
    {
        IReadOnlyList<CaptureDeviceInfo> devices = snap.AudioDevices;
        string signature = snap.AudioDevicesError is null
            ? string.Join("|", devices.Select(d => $"{d.Id}:{d.FriendlyName}:{d.IsDefault}"))
            : "error:" + snap.AudioDevicesError;

        if (!_audioSignatureInitialized || !string.Equals(signature, _audioSignature, StringComparison.Ordinal))
        {
            _audioSignatureInitialized = true;
            _audioSignature = signature;
            _syncingAudioCombo = true;
            try
            {
                _audioRows.Clear();
                if (devices.Count == 0)
                {
                    _audioRows.Add(new AudioDeviceRow(string.Empty, "未找到播放设备", isPlaceholder: true));
                    AudioDeviceCombo.SelectedIndex = 0;
                }
                else
                {
                    foreach (CaptureDeviceInfo device in devices)
                    {
                        string label = device.IsDefault ? $"{device.FriendlyName}（系统默认）" : device.FriendlyName;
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

        bool audioSelectionAllowed = snap.Session.Phase == ConnectionPhase.Idle
            ? snap.CanConnect
            : snap.CanDisconnect;
        AudioDeviceCombo.IsEnabled = devices.Count > 0 && audioSelectionAllowed;
        RefreshAudioButton.IsEnabled = snap.CanConnect;
    }

    private void UpdateCapture(AppSnapshot snap)
    {
        CaptureSnapshot capture = snap.Capture;
        if (capture.Running)
        {
            CaptureDot.Fill = UiBrushes.Success;
            CaptureStatusText.Foreground = UiBrushes.Muted;
            CaptureStatusText.Text = $"正在捕获：{capture.DeviceName ?? "播放设备"}";
            CaptureStatusText.ToolTip = string.IsNullOrEmpty(capture.FormatDescription)
                ? null
                : $"当前捕获格式：{capture.FormatDescription}";
        }
        else if (!string.IsNullOrEmpty(capture.LastError))
        {
            CaptureDot.Fill = UiBrushes.Warning;
            CaptureStatusText.Foreground = UiBrushes.Warning;
            CaptureStatusText.Text = "无法捕获电脑声音，请检查播放设备";
            CaptureStatusText.ToolTip = capture.LastError;
        }
        else if (!string.IsNullOrEmpty(snap.AudioDevicesError))
        {
            CaptureDot.Fill = UiBrushes.Warning;
            CaptureStatusText.Foreground = UiBrushes.Warning;
            CaptureStatusText.Text = "无法读取播放设备";
            CaptureStatusText.ToolTip = snap.AudioDevicesError;
        }
        else
        {
            CaptureDot.Fill = IdleDot;
            CaptureStatusText.Foreground = UiBrushes.Muted;
            CaptureStatusText.Text = "未开始捕获，连接后自动启动";
            CaptureStatusText.ToolTip = null;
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
    }

    private void UpdateModes(AppSnapshot snap)
    {
        AudioMode? pending = snap.PendingTargetMode;
        AudioMode checkedMode = pending ?? snap.DisplayMode;

        ModeLowRadio.IsChecked = checkedMode == AudioMode.Low;
        ModeBalancedRadio.IsChecked = checkedMode == AudioMode.Balanced;
        ModeMusicRadio.IsChecked = checkedMode == AudioMode.Music;

        ConnectionPhase phase = snap.Session.Phase;
        bool enabled = (phase == ConnectionPhase.Idle && snap.CanConnect)
            || (phase == ConnectionPhase.Connected && snap.CanDisconnect);
        ModeLowRadio.IsEnabled = enabled;
        ModeBalancedRadio.IsEnabled = enabled;
        ModeMusicRadio.IsEnabled = enabled;

        ConnectionPhase displayPhase = UiConnectionState.EffectivePhase(phase, snap.CanDisconnect);
        AudioMode display = snap.DisplayMode;
        if (pending is { } pendingMode)
        {
            ModeHintText.Text = $"正在切换到{UiText.ModeName(pendingMode)}…";
            ModeHintText.Foreground = UiBrushes.Warning;
        }
        else if (snap.IsConnected)
        {
            ModeHintText.Text = $"当前：{UiText.ModeName(display)}模式 · 可随时切换";
            ModeHintText.Foreground = UiBrushes.Muted;
        }
        else if (displayPhase is ConnectionPhase.Connecting or ConnectionPhase.Handshaking)
        {
            ModeHintText.Text = "连接完成后可切换模式";
            ModeHintText.Foreground = UiBrushes.Muted;
        }
        else
        {
            ModeHintText.Text = "连接后将使用此模式";
            ModeHintText.Foreground = UiBrushes.Muted;
        }
    }

    private void UpdateButtons(AppSnapshot snap)
    {
        ConnectionPhase phase = snap.Session.Phase;
        ConnectionButtonState state = UiConnectionState.Compute(
            phase,
            snap.CanConnect,
            snap.CanDisconnect,
            !string.IsNullOrWhiteSpace(snap.TargetText));

        bool isConnectAction = state.Action == ConnectionButtonAction.Connect;
        if (isConnectAction)
        {
            ConnectButton.Background = HeroButtonLightBackground;
            ConnectButton.Foreground = HeroButtonLightForeground;
            ConnectButton.BorderBrush = HeroButtonLightBorder;
        }
        else
        {
            ConnectButton.Background = HeroButtonGlassBackground;
            ConnectButton.Foreground = HeroButtonGlassForeground;
            ConnectButton.BorderBrush = HeroButtonGlassBorder;
        }

        ConnectButtonIcon.Symbol = state.UseStopIcon
            ? Wpf.Ui.Controls.SymbolRegular.Stop24
            : isConnectAction
                ? Wpf.Ui.Controls.SymbolRegular.PlugConnected24
                : Wpf.Ui.Controls.SymbolRegular.PlugDisconnected24;
        ConnectButtonText.Text = state.Text;
        System.Windows.Automation.AutomationProperties.SetName(ConnectButton, state.Text);
        ConnectButton.IsEnabled = state.IsEnabled;

        TargetIpBox.IsEnabled = snap.CanConnect;
        DeviceList.IsEnabled = snap.CanConnect;
    }

    // ---- Event handlers ----------------------------------------------------

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F12)
        {
            e.Handled = true;
            ShowDiagnostics();
        }
    }

    private void OnDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        ShowDiagnostics();
    }

    private void ShowDiagnostics()
    {
        if (_exiting)
        {
            return;
        }

        if (_diagnosticsWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var window = new DiagnosticsWindow(_controller, _logRows)
        {
            Owner = this,
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_diagnosticsWindow, window))
            {
                _diagnosticsWindow = null;
            }
        };
        _diagnosticsWindow = window;
        window.Show();
    }

    private void OnTargetIpChanged(object sender, TextChangedEventArgs e)
    {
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

        try
        {
            UpdateButtons(_controller.GetSnapshot());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The periodic refresh will surface any persistent problem.
        }
    }

    private void OnTargetIpKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !_uiReady || _exiting)
        {
            return;
        }

        e.Handled = true;
        if (_controller.GetSnapshot().IsActive || string.IsNullOrWhiteSpace(TargetIpBox.Text))
        {
            return;
        }

        _ = ConnectFromUiAsync();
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
        try
        {
            UpdateButtons(_controller.GetSnapshot());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The periodic refresh will surface any persistent problem.
        }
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
        _ = ConnectFromUiAsync();
    }

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        try
        {
            AppSnapshot snap = _controller.GetSnapshot();
            ConnectionButtonState state = UiConnectionState.Compute(
                snap.Session.Phase,
                snap.CanConnect,
                snap.CanDisconnect,
                !string.IsNullOrWhiteSpace(snap.TargetText));
            if (!state.IsEnabled)
            {
                return;
            }

            if (state.Action == ConnectionButtonAction.Disconnect)
            {
                await DisconnectFromUiAsync();
            }
            else
            {
                await ConnectFromUiAsync();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"连接操作失败：{ex.Message}");
            RefreshUi();
        }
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
            if (string.IsNullOrWhiteSpace(TargetIpBox.Text))
            {
                AppendSystemLog("连接失败：请先选择接收端或输入 IP 地址。");
                RefreshUi();
                return;
            }

            await _controller.ConnectAsync();
            RefreshUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"连接失败：{ex.Message}");
            RefreshUi();
        }
    }

    private async Task DisconnectFromUiAsync()
    {
        try
        {
            await _controller.DisconnectAsync("userStopped");
            RefreshUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"断开连接时出错：{ex.Message}");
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
            AppSnapshot snap = _controller.GetSnapshot();
            AudioMode effectiveMode = snap.Session.Phase == ConnectionPhase.Connected
                ? snap.PendingTargetMode ?? snap.DisplayMode
                : snap.SelectedMode;
            if (mode == effectiveMode)
            {
                return;
            }

            await _controller.SelectModeAsync(mode);
            RefreshUi();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendSystemLog($"切换播放模式失败：{ex.Message}");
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
            AppendSystemLog($"切换播放设备失败：{ex.Message}");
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
            AppendSystemLog($"刷新播放设备失败：{ex.Message}");
            RefreshUi();
        }
    }
}
