using CommunityToolkit.Mvvm.ComponentModel;
using PowerAssistArmSimulator.Protocol;

namespace PowerAssistArmSimulator.Models;

/// <summary>
/// 助力臂实时状态（模拟器内部状态，同时用于 UI 展示与编辑）。
/// 客户端查询命令返回的就是这里的值。
/// </summary>
public partial class ArmState : ObservableObject
{
    /// <summary>编码器角度（uint16，小端）。</summary>
    [ObservableProperty]
    private ushort _angle;

    /// <summary>旋转速度（int16，小端）。</summary>
    [ObservableProperty]
    private short _speed;

    /// <summary>旋转方向。</summary>
    [ObservableProperty]
    private ArmDirection _direction = ArmDirection.Stopped;

    /// <summary>位移/坐标（int64，大端），对应拉线位移传感器。</summary>
    [ObservableProperty]
    private long _displacement;

    /// <summary>复位所有状态到默认值。</summary>
    public void Reset()
    {
        Angle = 0;
        Speed = 0;
        Direction = ArmDirection.Stopped;
        Displacement = 0;
    }
}
