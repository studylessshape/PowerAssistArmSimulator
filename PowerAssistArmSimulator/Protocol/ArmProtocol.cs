namespace PowerAssistArmSimulator.Protocol;

/// <summary>
/// 助力臂 RS485 通讯协议常量与命令定义。
/// 帧结构：Header + Address + 功能码(CMD) + 数据(DATA) + CRC16(L) + CRC16(H)。
/// </summary>
public static class ArmProtocol
{
    /// <summary>包头（命令格式头）。</summary>
    public const byte Header = 0x3E;

    /// <summary>广播地址（F0/F1/F2 可编程地址命令使用）。</summary>
    public const byte BroadcastAddress = 0xFF;

    public const byte MinAddress = 0;
    public const byte MaxAddress = 7;

    /// <summary>操作成功标志。</summary>
    public const byte FlagSuccess = 0;

    /// <summary>获取命令对应的请求帧长度（含 CRC）。</summary>
    public static int GetRequestLength(ArmCommand command) =>
        command == ArmCommand.SetAddress ? 6 : 5;

    /// <summary>获取命令对应的响应帧长度（含 CRC）。</summary>
    public static int GetResponseLength(ArmCommand command) => command switch
    {
        ArmCommand.GetEncoderData => 18,
        ArmCommand.GetAbsoluteAngle => 8,
        ArmCommand.GetEncoderSpeed => 7,
        ArmCommand.GetDisplacement => 14,
        ArmCommand.GetSoftwareVersion => 7,
        ArmCommand.InitZeroAngle => 8,
        ArmCommand.InitZeroDisplacement => 13,
        ArmCommand.InitProgrammableAddress => 6,
        ArmCommand.SetAddress => 6,
        ArmCommand.ReadAddress => 6,
        _ => 0,
    };
}

/// <summary>助力臂功能码（命令码）。</summary>
public enum ArmCommand : byte
{
    GetEncoderData = 0x00,          // 获取编码器数据
    GetAbsoluteAngle = 0x01,        // 获取绝对值角度和旋转方向
    GetEncoderSpeed = 0x02,         // 获取编码器速度
    GetDisplacement = 0x03,         // 获取位移和方向
    GetSoftwareVersion = 0x04,      // 获取当前软件版本号
    InitZeroAngle = 0x05,           // 初始化编码器零角度
    InitZeroDisplacement = 0x06,    // 初始化位移零点
    InitProgrammableAddress = 0xF0, // 初始化可编程地址
    SetAddress = 0xF1,              // 设置 485 地址
    ReadAddress = 0xF2,             // 读取 RS485 地址
}

/// <summary>助力臂旋转方向。</summary>
public enum ArmDirection : byte
{
    Negative = 0,
    Positive = 1,
    Stopped = 2,
}
