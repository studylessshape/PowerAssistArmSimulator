using System.Buffers.Binary;

namespace PowerAssistArmSimulator.Protocol;

/// <summary>
/// 助力臂帧的组包与解析辅助。
/// 字节序约定：uint16/int16 小端，int64（位移）大端。
/// </summary>
public static class ArmFrame
{
    /// <summary>构建响应帧：Header + Address + CMD + 数据 + CRC16(L) + CRC16(H)。</summary>
    public static byte[] BuildResponse(byte address, ArmCommand command, ReadOnlySpan<byte> data)
    {
        var head = new byte[3 + data.Length];
        head[0] = ArmProtocol.Header;
        head[1] = address;
        head[2] = (byte)command;
        data.CopyTo(head.AsSpan(3));
        return Crc16.Append(head);
    }

    /// <summary>
    /// 解析完整请求帧，校验 CRC。成功返回 true，并通过 out 参数输出地址、命令与数据段。
    /// </summary>
    public static bool TryParseRequest(ReadOnlySpan<byte> frame, out byte address, out ArmCommand command, out byte[] payload)
    {
        address = 0;
        command = 0;
        payload = Array.Empty<byte>();

        if (frame.Length < 5)
            return false;
        if (frame[0] != ArmProtocol.Header)
            return false;
        if (!Crc16.Verify(frame))
            return false;

        address = frame[1];
        command = (ArmCommand)frame[2];
        payload = frame.Slice(3, frame.Length - 5).ToArray();
        return true;
    }

    public static void WriteUInt16LittleEndian(Span<byte> dst, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(offset, 2), value);

    public static void WriteInt16LittleEndian(Span<byte> dst, int offset, short value) =>
        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(offset, 2), value);

    public static void WriteInt64BigEndian(Span<byte> dst, int offset, long value) =>
        BinaryPrimitives.WriteInt64BigEndian(dst.Slice(offset, 8), value);

    public static string ToHex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(bytes);
}
