using System.IO.Ports;
using PowerAssistArmSimulator.Models;
using PowerAssistArmSimulator.Protocol;

namespace PowerAssistArmSimulator.Services;

/// <summary>
/// 助力臂 RS485 从机模拟引擎：监听串口，解析客户端命令帧并按当前状态/配置返回响应帧。
/// 半双工主从模式：收到一条请求即回一条固定长度响应。
/// </summary>
public sealed class ArmSimulatorEngine : IDisposable
{
    private SerialPort? _port;
    private Thread? _readThread;
    private volatile bool _running;
    private readonly object _gate = new();
    private readonly List<byte> _buffer = new();

    public ArmState State { get; }
    public ArmConfig Config { get; }

    /// <summary>通讯日志（后台线程触发，订阅方需自行切换到 UI 线程）。</summary>
    public event Action<string>? Log;

    /// <summary>运行状态发生变化（启动/停止）。</summary>
    public event Action? RunningChanged;

    public bool IsRunning => _running;

    public ArmSimulatorEngine(ArmConfig config, ArmState state)
    {
        Config = config;
        State = state;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_running)
                return;

            var port = new SerialPort(Config.PortName, Config.BaudRate)
            {
                DataBits = 8,
                Parity = Parity.None,
                StopBits = StopBits.One,
            };
            port.Open();
            _port = port;
            _running = true;
            _buffer.Clear();

            _readThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "ArmSimulatorReadLoop",
            };
            _readThread.Start();
            Log?.Invoke($"串口 {Config.PortName} 打开成功，波特率 {Config.BaudRate}，设备地址 0x{Config.Address:X2}");
        }
    }

    public void Stop()
    {
        SerialPort? port;
        lock (_gate)
        {
            if (!_running)
                return;

            _running = false;
            port = _port;
            _port = null;
        }

        try { port?.Close(); } catch { /* 忽略关闭异常 */ }
        Log?.Invoke("串口已关闭");
    }

    private void ReadLoop()
    {
        var readBuf = new byte[256];
        while (_running)
        {
            try
            {
                var port = _port;
                if (port == null || !port.IsOpen)
                    break;

                var available = port.BytesToRead;
                if (available <= 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                var toRead = Math.Min(available, readBuf.Length);
                var n = port.Read(readBuf, 0, toRead);
                if (n <= 0)
                    continue;

                lock (_gate)
                {
                    for (var i = 0; i < n; i++)
                        _buffer.Add(readBuf[i]);
                    ProcessBuffer(port);
                }
            }
            catch (Exception ex)
            {
                if (_running)
                    Log?.Invoke($"读取异常：{ex.Message}");
                break;
            }
        }

        if (_running)
        {
            _running = false;
            RunningChanged?.Invoke();
        }
    }

    private void ProcessBuffer(SerialPort port)
    {
        while (true)
        {
            var start = -1;
            for (var i = 0; i < _buffer.Count; i++)
            {
                if (_buffer[i] == ArmProtocol.Header)
                {
                    start = i;
                    break;
                }
            }

            if (start < 0)
            {
                _buffer.Clear();
                return;
            }
            if (start > 0)
                _buffer.RemoveRange(0, start);

            if (_buffer.Count < 3)
                return;

            var command = (ArmCommand)_buffer[2];
            var requestLength = ArmProtocol.GetRequestLength(command);
            if (requestLength <= 0)
            {
                _buffer.RemoveAt(0);
                continue;
            }

            if (_buffer.Count < requestLength)
                return;

            var frame = new byte[requestLength];
            _buffer.CopyTo(0, frame, 0, requestLength);
            _buffer.RemoveRange(0, requestLength);

            if (!ArmFrame.TryParseRequest(frame, out var address, out var cmd, out var payload))
            {
                Log?.Invoke($"RX 无效帧(CRC/包头错误)：{ArmFrame.ToHex(frame)}");
                continue;
            }

            Log?.Invoke($"RX 地址=0x{address:X2} 命令=0x{(byte)cmd:X2} {ArmFrame.ToHex(frame)}");
            HandleCommand(port, address, cmd, payload);
        }
    }

    private void HandleCommand(SerialPort port, byte address, ArmCommand command, byte[] payload)
    {
        // 只响应本机地址或广播地址
        if (address != ArmProtocol.BroadcastAddress && address != Config.Address)
        {
            Log?.Invoke($"忽略：地址 0x{address:X2} 不匹配本机地址 0x{Config.Address:X2}");
            return;
        }

        var response = command switch
        {
            ArmCommand.GetEncoderData => BuildEncoderData(address),
            ArmCommand.GetAbsoluteAngle => BuildAbsoluteAngle(address),
            ArmCommand.GetEncoderSpeed => BuildEncoderSpeed(address),
            ArmCommand.GetDisplacement => BuildDisplacement(address),
            ArmCommand.GetSoftwareVersion => BuildSoftwareVersion(address),
            ArmCommand.InitZeroAngle => BuildInitZeroAngle(address),
            ArmCommand.InitZeroDisplacement => BuildInitZeroDisplacement(address),
            ArmCommand.InitProgrammableAddress => BuildCommandResult(address, command),
            ArmCommand.SetAddress => HandleSetAddress(address, payload),
            ArmCommand.ReadAddress => BuildReadAddress(address),
            _ => null,
        };

        if (response == null)
        {
            Log?.Invoke($"不支持的命令：0x{(byte)command:X2}");
            return;
        }

        port.Write(response, 0, response.Length);
        Log?.Invoke($"TX {ArmFrame.ToHex(response)}");
    }

    private byte[] BuildEncoderData(byte address)
    {
        var data = new byte[13];
        ArmFrame.WriteUInt16LittleEndian(data, 0, State.Angle);
        ArmFrame.WriteInt16LittleEndian(data, 2, State.Speed);
        data[4] = (byte)State.Direction;
        ArmFrame.WriteInt64BigEndian(data, 5, State.Displacement);
        return ArmFrame.BuildResponse(address, ArmCommand.GetEncoderData, data);
    }

    private byte[] BuildAbsoluteAngle(byte address)
    {
        var data = new byte[3];
        ArmFrame.WriteUInt16LittleEndian(data, 0, State.Angle);
        data[2] = (byte)State.Direction;
        return ArmFrame.BuildResponse(address, ArmCommand.GetAbsoluteAngle, data);
    }

    private byte[] BuildEncoderSpeed(byte address)
    {
        var data = new byte[2];
        ArmFrame.WriteInt16LittleEndian(data, 0, State.Speed);
        return ArmFrame.BuildResponse(address, ArmCommand.GetEncoderSpeed, data);
    }

    private byte[] BuildDisplacement(byte address)
    {
        var data = new byte[9];
        ArmFrame.WriteInt64BigEndian(data, 0, State.Displacement);
        data[8] = (byte)State.Direction;
        return ArmFrame.BuildResponse(address, ArmCommand.GetDisplacement, data);
    }

    private byte[] BuildSoftwareVersion(byte address)
    {
        var data = new byte[2];
        ArmFrame.WriteUInt16LittleEndian(data, 0, Config.SoftwareVersion);
        return ArmFrame.BuildResponse(address, ArmCommand.GetSoftwareVersion, data);
    }

    private byte[] BuildInitZeroAngle(byte address)
    {
        State.Angle = 0; // 模拟真机置零
        var data = new byte[3];
        ArmFrame.WriteUInt16LittleEndian(data, 0, State.Angle);
        data[2] = ArmProtocol.FlagSuccess;
        return ArmFrame.BuildResponse(address, ArmCommand.InitZeroAngle, data);
    }

    private byte[] BuildInitZeroDisplacement(byte address)
    {
        State.Displacement = 0; // 模拟真机置零
        var data = new byte[8];
        ArmFrame.WriteInt64BigEndian(data, 0, State.Displacement);
        return ArmFrame.BuildResponse(address, ArmCommand.InitZeroDisplacement, data);
    }

    private byte[] BuildCommandResult(byte address, ArmCommand command)
    {
        var data = new byte[] { ArmProtocol.FlagSuccess };
        return ArmFrame.BuildResponse(address, command, data);
    }

    private byte[] HandleSetAddress(byte address, byte[] payload)
    {
        if (payload.Length >= 1 && payload[0] >= ArmProtocol.MinAddress && payload[0] <= ArmProtocol.MaxAddress)
        {
            var old = Config.Address;
            Config.Address = payload[0];
            Log?.Invoke($"设置地址：0x{old:X2} → 0x{Config.Address:X2}");
        }
        return BuildCommandResult(address, ArmCommand.SetAddress);
    }

    private byte[] BuildReadAddress(byte address)
    {
        var data = new byte[] { Config.Address };
        return ArmFrame.BuildResponse(address, ArmCommand.ReadAddress, data);
    }

    public void Dispose() => Stop();
}
