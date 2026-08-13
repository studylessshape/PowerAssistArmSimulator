using System.IO.Ports;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerAssistArmSimulator.Models;
using PowerAssistArmSimulator.Protocol;
using PowerAssistArmSimulator.Services;

namespace PowerAssistArmSimulator.ViewModels;

/// <summary>
/// 助力臂模拟器主视图模型：承载启动配置、实时状态与运行控制。
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private const int MaxLogCount = 2000;

    private readonly ArmSimulatorEngine _engine;
    private readonly List<string> _logLines = new();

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

    [ObservableProperty]
    private string _logText = "";

    /// <summary>启动配置是否可编辑（未运行时可编辑）。</summary>
    public bool CanEditConfig => !IsRunning;

    public MainViewModel()
    {
        _engine = new ArmSimulatorEngine(Config, State);
        _engine.Log += OnEngineLog;
        _engine.RunningChanged += OnEngineRunningChanged;

        AvailablePorts = SerialPort.GetPortNames();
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

    private void AddLog(string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            AppendLog(message);
            return;
        }
        dispatcher.InvokeAsync(() => AppendLog(message));
    }

    private void AppendLog(string message)
    {
        _logLines.Add($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        while (_logLines.Count > MaxLogCount)
            _logLines.RemoveAt(0);
        LogText = string.Join(Environment.NewLine, _logLines) + Environment.NewLine;
    }
}
