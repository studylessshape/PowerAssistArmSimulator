using System.IO.Ports;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerAssistArmSimulator.Models;
using PowerAssistArmSimulator.Protocol;
using PowerAssistArmSimulator.Services;

namespace PowerAssistArmSimulator.ViewModels;

/// <summary>
/// 助力臂模拟器主视图模型：承载启动配置、实时状态与运行控制。
/// </summary>
public partial class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>“跟随最新”时保留的日志行数。列表是虚拟化的，行数只影响内存，不影响渲染开销。</summary>
    private const int MaxRenderedLines = 2000;

    /// <summary>用户停下来看历史日志时允许继续累积的上限，避免裁剪把正在看的内容顶走。</summary>
    private const int MaxPausedRenderedLines = 20000;

    /// <summary>每次刷新最多追加的行数，限制单次 UI 工作量。</summary>
    private const int MaxLinesPerFlush = 100;

    /// <summary>待刷新日志队列上限，超过即丢弃，保证内存和 UI 负载有上界。</summary>
    private const int MaxPendingLogs = 3000;

    /// <summary>日志刷新周期。</summary>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(50);

    private readonly ArmSimulatorEngine _engine;
    private readonly object _logLock = new();
    private readonly Queue<string> _pendingLogs = new();
    private readonly DispatcherTimer _flushTimer;
    private int _droppedLogs;

    /// <summary>启动配置（启动前可编辑）。</summary>
    public ArmConfig Config { get; } = new();

    /// <summary>实时状态（角度/速度/方向/位移，可编辑，查询命令返回这些值）。</summary>
    public ArmState State { get; } = new();

    /// <summary>可用串口列表。</summary>
    public string[] AvailablePorts { get; private set; }

    /// <summary>常用波特率。</summary>
    public int[] BaudRates { get; } = { 9600, 19200, 38400, 57600, 115200 };

    /// <summary>设备地址（0-7）。</summary>
    public byte[] Addresses { get; } = { 0, 1, 2, 3, 4, 5, 6, 7 };

    /// <summary>方向选项。</summary>
    public ArmDirection[] Directions { get; } =
    {
        ArmDirection.Negative,
        ArmDirection.Positive,
        ArmDirection.Stopped,
    };

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private string _statusMessage = "就绪";

    /// <summary>通讯日志（只在 UI 线程增删，视图用虚拟化列表绑定）。</summary>
    public LogCollection LogLines { get; } = new();

    /// <summary>完成一次批量刷新（UI 线程触发），供视图滚动到最新一行。</summary>
    public event Action? LogFlushed;

    /// <summary>视图是否处于“跟随最新”状态（由视图在用户滚动时设置，用于决定裁剪策略）。</summary>
    public bool IsLogFollowEnabled { get; set; } = true;

    /// <summary>启动配置是否可编辑（未运行时可编辑）。</summary>
    public bool CanEditConfig => !IsRunning;

    public MainViewModel()
    {
        _engine = new ArmSimulatorEngine(Config, State);
        _engine.Log += OnEngineLog;
        _engine.RunningChanged += OnEngineRunningChanged;

        AvailablePorts = SerialPort.GetPortNames();

        // 日志不再逐条推送到 UI：后台线程只做入队，UI 线程按固定节奏批量追加。
        // 否则高频通讯时每秒上千次 Dispatcher 调用会把 UI 线程彻底淹没。
        _flushTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = FlushInterval,
        };
        _flushTimer.Tick += (_, _) => FlushLogs();
        _flushTimer.Start();
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditConfig));
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        StatusMessage = value ? "运行中" : "已停止";
    }

    private bool CanStart() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        try
        {
            _engine.Start();
            IsRunning = _engine.IsRunning;
            if (IsRunning)
                StatusMessage = "运行中";
        }
        catch (Exception ex)
        {
            AddLog($"启动失败：{ex.Message}");
            StatusMessage = "启动失败";
            IsRunning = false;
        }
    }

    private bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        _engine.Stop();
        IsRunning = false;
    }

    [RelayCommand]
    private void RefreshPorts()
    {
        AvailablePorts = SerialPort.GetPortNames();
        OnPropertyChanged(nameof(AvailablePorts));
        AddLog($"刷新串口：{(AvailablePorts.Length == 0 ? "(无可用串口)" : string.Join(", ", AvailablePorts))}");
    }

    [RelayCommand]
    private void ResetState()
    {
        State.Reset();
        AddLog("状态已复位（角度/速度/方向/位移归零）");
    }

    /// <summary>把当前日志复制到剪贴板，便于反馈问题。</summary>
    [RelayCommand]
    private void CopyLog()
    {
        if (LogLines.Count == 0)
        {
            AddLog("没有可复制的日志");
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, LogLines));
            AddLog($"已复制 {LogLines.Count} 条日志到剪贴板");
        }
        catch (Exception ex)
        {
            AddLog($"复制日志失败：{ex.Message}");
        }
    }

    /// <summary>清空日志（同时丢弃尚未刷新的待显示日志）。</summary>
    [RelayCommand]
    private void ClearLog()
    {
        lock (_logLock)
        {
            _pendingLogs.Clear();
            _droppedLogs = 0;
        }

        LogLines.Clear();
        FlushLogs();
        AddLog("日志已清空");
    }

    private void OnEngineLog(string message) => AddLog(message);

    private void OnEngineRunningChanged()
    {
        // 引擎意外停止（如串口被拔出），同步到 UI 线程
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            IsRunning = _engine.IsRunning;
            return;
        }
        dispatcher.InvokeAsync(() => IsRunning = _engine.IsRunning);
    }

    /// <summary>入队一条日志。可从任意线程调用，只做轻量操作，不触碰 UI。</summary>
    private void AddLog(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        lock (_logLock)
        {
            if (_pendingLogs.Count >= MaxPendingLogs)
            {
                _droppedLogs++;
                return;
            }
            _pendingLogs.Enqueue(line);
        }
    }

    /// <summary>在 UI 线程把待刷新日志批量追加到视图（由定时器驱动）。</summary>
    private void FlushLogs()
    {
        List<string>? batch = null;
        var dropped = 0;

        lock (_logLock)
        {
            if (_pendingLogs.Count == 0 && _droppedLogs == 0)
                return;

            dropped = _droppedLogs;
            _droppedLogs = 0;

            if (_pendingLogs.Count > 0)
            {
                var take = Math.Min(_pendingLogs.Count, MaxLinesPerFlush);
                batch = new List<string>(take);
                for (var i = 0; i < take; i++)
                    batch.Add(_pendingLogs.Dequeue());
            }
        }

        if (dropped > 0)
            LogLines.Add($"[{DateTime.Now:HH:mm:ss.fff}] 日志刷新跟不上通讯速率，已丢弃 {dropped} 条");

        if (batch != null)
        {
            foreach (var line in batch)
                LogLines.Add(line);
        }

        // 跟随最新时只保留最近一段；用户正在翻看历史时不裁剪，避免把他正在看的内容顶走。
        var limit = IsLogFollowEnabled ? MaxRenderedLines : MaxPausedRenderedLines;
        if (LogLines.Count > limit)
            LogLines.RemoveFromStart(LogLines.Count - MaxRenderedLines);

        LogFlushed?.Invoke();
    }

    public void Dispose()
    {
        _flushTimer.Stop();
        _engine.Log -= OnEngineLog;
        _engine.RunningChanged -= OnEngineRunningChanged;
        _engine.Dispose();
    }
}
