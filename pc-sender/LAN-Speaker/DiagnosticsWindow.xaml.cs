using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using LanSpeaker.Net;
using LanSpeaker.Protocol;

namespace LanSpeaker;

/// <summary>
/// Non-modal diagnostics panel. It reads the same controller snapshots as the
/// main window and shares its rolling log history, while leaving the consumer-
/// facing main window free of low-level counters.
/// </summary>
public partial class DiagnosticsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly SessionController _controller;
    private readonly ObservableCollection<LogRow> _logs;
    private readonly DispatcherTimer _uiTimer;
    private bool _uiReady;
    private bool _closed;

    public DiagnosticsWindow(SessionController controller, ObservableCollection<LogRow> logs)
    {
        InitializeComponent();
        App.FitWindowToWorkArea(this);
        _controller = controller;
        _logs = logs;

        LogList.ItemsSource = _logs;
        _logs.CollectionChanged += OnLogsChanged;

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(150),
        };
        _uiTimer.Tick += OnUiTimerTick;
        _uiReady = true;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_uiTimer.IsEnabled)
        {
            _uiTimer.Start();
        }

        RefreshUI();
        ScrollToLatest();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _uiTimer.Stop();
        _uiTimer.Tick -= OnUiTimerTick;
        _logs.CollectionChanged -= OnLogsChanged;
        base.OnClosed(e);
    }

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        RefreshUI();
    }

    private void RefreshUI()
    {
        if (!_uiReady || _closed || !IsLoaded)
        {
            return;
        }

        try
        {
            AppSnapshot snap = _controller.GetSnapshot();
            DiagnosticStatusText.Text = $"当前状态：{DescribeStatus(snap)}";
            DiagnosticStatusText.Foreground = snap.StatusIsError ? UiBrushes.Error : UiBrushes.Muted;
            DiagnosticStatusText.ToolTip = snap.StatusIsError ? snap.StatusMessage : null;
            UpdateMetrics(snap);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DiagnosticStatusText.Text = $"诊断刷新出错：{ex.Message}";
            DiagnosticStatusText.Foreground = UiBrushes.Error;
        }
    }

    private static string DescribeStatus(AppSnapshot snap)
    {
        return snap.Session.Phase switch
        {
            ConnectionPhase.Connecting => "正在连接接收端…",
            ConnectionPhase.Handshaking => "正在建立音频会话…",
            ConnectionPhase.Connected => snap.StatusIsError ? "已连接，但最近一次操作出现异常。" : "已连接，正在发送音频。",
            ConnectionPhase.SwitchingMode => "正在切换播放模式…",
            _ => snap.StatusIsError ? "未连接，最近一次操作出现异常。" : "准备就绪，等待连接。",
        };
    }

    private void UpdateMetrics(AppSnapshot snap)
    {
        bool active = snap.IsActive;
        ReceiverStatsSnapshot? receiver = snap.ReceiverStats;
        StatsMessage? stats = receiver?.Stats;
        AudioMode displayMode = snap.DisplayMode;

        SendBitrateText.Text = active ? UiText.FormatBitrate(snap.SendBitrateBps) : "—";
        SendBitrateText.Foreground = active ? UiBrushes.Accent : UiBrushes.Subtle;
        CurrentModeText.Text = $"{UiText.ModeName(displayMode)} · {ModeSpecs.Get(displayMode).PacketMs} ms";

        if (stats is not null && receiver is not null)
        {
            BufferText.Text = UiText.FormatMilliseconds(stats.BufferMs);
            LatencyText.Text = UiText.FormatMilliseconds(stats.LatencyMs);
            PlayingText.Text = stats.Playing ? "播放中" : "预缓冲";
            PlayingText.Foreground = stats.Playing ? UiBrushes.Success : UiBrushes.Warning;

            ReceivedText.Text = UiText.FormatCount(stats.PacketsReceived);
            LostText.Text = UiText.FormatCount(stats.PacketsLost);
            LostText.Foreground = stats.PacketsLost > 0 ? UiBrushes.Warning : UiBrushes.Text;
            RecoveredText.Text = UiText.FormatCount(stats.PacketsRecovered);
            RecoveredText.Foreground = stats.PacketsRecovered > 0 ? UiBrushes.Success : UiBrushes.Text;
            NackReqText.Text = UiText.FormatCount(stats.NackRequests);
            UnderrunsText.Text = UiText.FormatCount(stats.Underruns);
            UnderrunsText.Foreground = stats.Underruns > 0 ? UiBrushes.Warning : UiBrushes.Text;
            JitterText.Text = UiText.FormatMilliseconds(stats.JitterMs);

            bool modeMatches = stats.Mode == displayMode;
            bool stale = UiText.AgeSeconds(receiver.ReceivedAtMs) > 5.0;
            string modeText = modeMatches
                ? $"{UiText.ModeName(stats.Mode)}模式"
                : $"{UiText.ModeName(stats.Mode)}模式（与当前模式不一致）";
            ReceiverStatsMeta.Text = $"{modeText} · {UiText.FormatAge(receiver.ReceivedAtMs)}更新";
            ReceiverStatsMeta.Foreground = modeMatches && !stale ? UiBrushes.Subtle : UiBrushes.Warning;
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
            ReceiverStatsMeta.Text = "尚无数据";
            ReceiverStatsMeta.Foreground = UiBrushes.Subtle;
        }

        if (active)
        {
            AudioSendStats local = snap.LocalStats;
            PacketsSentText.Text = UiText.FormatCount(local.PacketsSent);
            PayloadSentText.Text = UiText.FormatBytes(local.PayloadBytesSent);
            LocalNackText.Text = UiText.FormatCount(local.NackDatagramsReceived);
            RetransmitText.Text = UiText.FormatCount(local.RetransmittedPackets);
            SilenceText.Text = UiText.FormatCount(local.SilencePacketsSent);
            LocalStatsMeta.Text = snap.Session.Phase switch
            {
                ConnectionPhase.Connecting => "连接中…",
                ConnectionPhase.Handshaking => "握手中…",
                ConnectionPhase.SwitchingMode => "切换模式，已暂停发送",
                _ => local.Paused ? "已暂停" : $"当前：{UiText.ModeName(displayMode)}模式",
            };
        }
        else
        {
            PacketsSentText.Text = "—";
            PayloadSentText.Text = "—";
            LocalNackText.Text = "—";
            RetransmitText.Text = "—";
            SilenceText.Text = "—";
            LocalStatsMeta.Text = "等待开始会话";
        }
    }

    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed || e.Action != NotifyCollectionChangedAction.Add)
        {
            return;
        }

        try
        {
            Dispatcher.BeginInvoke(new Action(ScrollToLatest), DispatcherPriority.Background);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Window is closing.
        }
    }

    private void ScrollToLatest()
    {
        if (_closed || !IsLoaded || _logs.Count == 0)
        {
            return;
        }

        try
        {
            LogList.ScrollIntoView(_logs[_logs.Count - 1]);
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            // Scrolling is best effort.
        }
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        _logs.Clear();
    }
}
