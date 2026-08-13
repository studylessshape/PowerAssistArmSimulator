using CommunityToolkit.Mvvm.ComponentModel;

namespace PowerAssistArmSimulator.Models;

/// <summary>
/// 助力臂模拟器的启动配置（启动前可编辑，启动后锁定）。
/// 继承 ObservableObject 以支持"实时配置"随 F1 设置地址等命令变化而刷新。
/// </summary>
public partial class ArmConfig : ObservableObject
{
    /// <summary>串口名，如 "COM3"。</summary>
    [ObservableProperty]
    private string _portName = "COM1";

    /// <summary>波特率。</summary>
    [ObservableProperty]
    private int _baudRate = 9600;

    /// <summary>设备 RS485 地址（0-7）。</summary>
    [ObservableProperty]
    private byte _address = 1;

    /// <summary>软件版本号（uint16，小端返回）。</summary>
    [ObservableProperty]
    private ushort _softwareVersion = 100;
}
