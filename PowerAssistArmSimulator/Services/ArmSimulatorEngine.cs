using System.IO.Ports;
using PowerAssistArmSimulator.Models;
using PowerAssistArmSimulator.Protocol;

namespace PowerAssistArmSimulator.Services;

/// <summary>
/// 助力臂 RS485 从机模拟引擎：监听串口，解析客户端命令帧并按当前状态/配置返回响应帧。
/// 半双工主从模式：收到一条请求即回一条固定长度响应。
/// </summary>
/// <remarks>
/// 线程约定（高频通讯时不卡界面的关键）：
/// <list type="bullet">
/// <item>串口的读取、解析与应答全部在后台读取线程完成，UI 线程从不执行串口 I/O。</item>
/// <item>状态锁只保护接收缓冲区；串口 Write/Close 与日志事件都在锁外执行，
/// 即使串口写阻塞（客户端不取数据）也不会让 Start()/Stop() 卡在锁上。</item>
/// <item>串口由读取线程自己在退出时关闭，Stop() 只置停止标志并立即返回，
/// 避免“在 UI 线程 Close 一个正在 Read 的串口”导致界面假死。</item>
/// </list>
/// </remarks>
public sealed class ArmSimulatorEngine : IDisposable
{
    /// <summary>等待串口数据的超时，同时决定 Stop() 后读取线程退出的最大延迟。</summary>
    private const int ReceiveWaitMs = 50;

    /// <summary>串口写超时：客户端不取数据时按失败处理，而不是无限期阻塞。</summary>
    private const int WriteTimeoutMs = 500;

    /// <summary>接收缓冲区上限，异常数据不会无限堆积。</summary>
    private const int MaxBufferBytes = 4096;

    private readonly object _sync = new();
    private readonly List<byte> _buffer = new(256);

    private SerialPort? _port;
    private Thread? _readThread;
    private volatile bool _running;

    public ArmState State { get; }
    public ArmConfig Config { get; }

    /// <summary>通讯日志（后台线程触发，订阅方只应做轻量入队，不得阻塞）。</summary>
    public event Action<string>? Log;

    /// <summary>运行状态发生变化（启动/停止/异常退出）。</summary>
    public event Action? RunningChanged;

    public bool IsRunning => _running;

    public ArmSimulatorEngine(ArmConfig config, ArmState state)
    {
        Config = config;
        State = state;
    }

    public void Start()
    {
        if (_running)
            return;

        // 上一次 Stop 后读取线程可能还在收尾（关闭串口），最多等待一小段时间；
        // 否则紧接着重新打开同一串口会因“端口仍被占用”而失败。
        Thread? previous;
        lock (_sync)
        {
            previous = _readThread;
            _readThread = null;
        }

        if (previous is { IsAlive: true })
            previous.Join(TimeSpan.FromMilliseconds(500));

        lock (_sync)
        {
            if (_running)
                return;

            var port = new SerialPort(Config.PortName, Config.BaudRate)
            {
                DataBits = 8,
                Parity = Parity.None,
                StopBits = StopBits.One,
                Handshake = Handshake.None,
                ReadTimeout = ReceiveWaitMs,
                WriteTimeout = WriteTimeoutMs,
            };

            try
            {
                port.Open();
            }
            catch
            {
                port.Dispose();
                throw;
            }

            _port = port;
            _buffer.Clear();
            _running = true;

            _readThread = new Thread(() => ReadLoop(port))
            {
                IsBackground = true,
                Name = "ArmSimulatorReadLoop",
            };
            _readThread.Start();
        }

        EmitLog($"串口 {Config.PortName} 打开成功，波特率 {Config.BaudRate}，设备地址 0x{Config.Address:X2}");
    }

    public void Stop()
    {
        Thread? thread;
        lock (_sync)
        {
            if (!_running && _port == null)
                return;

            _running = false;
            thread = _readThread;
        }

        // 读取线程仍在运行时会自己关闭串口，这里绝不在 UI 线程上等待串口 Close。
        if (thread is { IsAlive: true })
            return;

        ClosePort();
        EmitLog("串口已关闭");
        RaiseRunningChanged();
    }

    private void ReadLoop(SerialPort port)
    {
        using var dataAvailable = new AutoResetEvent(false);

        void OnDataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            try
            {
                dataAvailable.Set();
            }
            catch (ObjectDisposedException)
            {
                // 串口已释放，忽略。
            }
        }

        port.DataReceived += OnDataReceived;

        var readBuf = new byte[1024];
        try
        {
            while (_running)
            {
                // 先取走已到达的数据（也覆盖“订阅事件之前就到达”的数据）。
                var available = port.BytesToRead;
                if (available > 0)
                {
                    ReadAllAvailable(port, readBuf);
                    continue;
                }

                // 无数据时阻塞等待，比 Thread.Sleep 轮询更省 CPU，延迟也更低。
                if (!dataAvailable.WaitOne(ReceiveWaitMs))
                    continue;
            }
        }
        catch (Exception ex)
        {
            if (_running)
                EmitLog($"串口读取异常：{ex.Message}");
        }
        finally
        {
            try
            {
                port.DataReceived -= OnDataReceived;
            }
            catch
            {
                // 忽略退订异常。
            }

            ClosePort();
            EmitLog("串口已关闭");
            RaiseRunningChanged();
        }
    }

    private void ReadAllAvailable(SerialPort port, byte[] readBuf)
    {
        while (_running)
        {
            var available = port.BytesToRead;
            if (available <= 0)
                return;

            var n = port.Read(readBuf, 0, Math.Min(available, readBuf.Length));
            if (n <= 0)
                return;

            HandleReceived(port, readBuf, n);
        }
    }

    /// <summary>解析新收到的字节，并在锁外完成应答与日志。</summary>
    private void HandleReceived(SerialPort port, byte[] data, int count)
    {
        var pending = new List<(string Log, byte[]? Response)>(2);

        lock (_sync)
        {
            if (!_running)
                return;

            AppendToBuffer(data, count);
            DrainBuffer(pending);
        }

        // 应答与日志都在锁外：慢速 Write 不会再阻塞 Start()/Stop()。
        foreach (var (log, response) in pending)
        {
            EmitLog(log);
            if (response == null)
                continue;

            try
            {
                port.Write(response, 0, response.Length);
                EmitLog($"TX {ArmFrame.ToHex(response)}");
            }
            catch (Exception ex)
            {
                EmitLog($"发送异常：{ex.Message}，模拟器已停止");
                _running = false;
                return;
            }
        }
    }

    private void AppendToBuffer(byte[] data, int count)
    {
        var overflow = _buffer.Count + count - MaxBufferBytes;
        if (overflow > 0)
        {
            if (overflow >= _buffer.Count)
                _buffer.Clear();
            else
                _buffer.RemoveRange(0, overflow);
        }

        for (var i = 0; i < count; i++)
            _buffer.Add(data[i]);
    }

    private void DrainBuffer(List<(string Log, byte[]? Response)> pending)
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
                pending.Add(($"RX 无效帧(CRC/包头错误)：{ArmFrame.ToHex(frame)}", null));
                continue;
            }

            var response = BuildReply(address, cmd, payload, out var note);
            var rxLog = $"RX 地址=0x{address:X2} 命令=0x{(byte)cmd:X2} {ArmFrame.ToHex(frame)}";
            pending.Add((note == null ? rxLog : $"{rxLog}  {note}", response));
        }
    }

    private byte[]? BuildReply(byte address, ArmCommand command, byte[] payload, out string? note)
    {
        note = null;

        // 只响应本机地址或广播地址
        if (address != ArmProtocol.BroadcastAddress && address != Config.Address)
        {
            note = $"← 忽略：地址 0x{address:X2} 不匹配本机地址 0x{Config.Address:X2}";
            return null;
        }

        switch (command)
        {
            case ArmCommand.GetEncoderData:
                return BuildEncoderData(address);
            case ArmCommand.GetAbsoluteAngle:
                return BuildAbsoluteAngle(address);
            case ArmCommand.GetEncoderSpeed:
                return BuildEncoderSpeed(address);
            case ArmCommand.GetDisplacement:
                return BuildDisplacement(address);
            case ArmCommand.GetSoftwareVersion:
                return BuildSoftwareVersion(address);
            case ArmCommand.InitZeroAngle:
                return BuildInitZeroAngle(address);
            case ArmCommand.InitZeroDisplacement:
                return BuildInitZeroDisplacement(address);
            case ArmCommand.InitProgrammableAddress:
                return BuildCommandResult(address, command);
            case ArmCommand.SetAddress:
                note = ApplyAddressChange(payload);
                return BuildCommandResult(address, command);
            case ArmCommand.ReadAddress:
                return BuildReadAddress(address);
            default:
                note = $"← 不支持的命令：0x{(byte)command:X2}";
                return null;
        }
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

    /// <summary>应用 F1 设置地址命令，返回需要写入日志的说明（无需记录时返回 null）。</summary>
    private string? ApplyAddressChange(byte[] payload)
    {
        if (payload.Length < 1 || payload[0] < ArmProtocol.MinAddress || payload[0] > ArmProtocol.MaxAddress)
            return null;

        var old = Config.Address;
        Config.Address = payload[0];
        return $"设置地址：0x{old:X2} → 0x{Config.Address:X2}";
    }

    private byte[] BuildReadAddress(byte address)
    {
        var data = new byte[] { Config.Address };
        return ArmFrame.BuildResponse(address, ArmCommand.ReadAddress, data);
    }

    private void ClosePort()
    {
        SerialPort? port;
        lock (_sync)
        {
            _running = false;
            port = _port;
            _port = null;
        }

        if (port == null)
            return;

        try
        {
            port.Close();
        }
        catch
        {
            // 忽略关闭异常。
        }

        try
        {
            port.Dispose();
        }
        catch
        {
            // 忽略释放异常。
        }
    }

    private void EmitLog(string message)
    {
        try
        {
            Log?.Invoke(message);
        }
        catch
        {
            // 日志订阅方的异常不应中断通讯。
        }
    }

    private void RaiseRunningChanged()
    {
        try
        {
            RunningChanged?.Invoke();
        }
        catch
        {
            // 订阅方的异常不应中断通讯。
        }
    }

    public void Dispose()
    {
        Stop();

        Thread? thread;
        lock (_sync)
        {
            thread = _readThread;
            _readThread = null;
        }

        if (thread is { IsAlive: true })
            thread.Join(TimeSpan.FromSeconds(1));
    }
}
