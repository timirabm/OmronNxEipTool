using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace OmronNxEipTool.Protocol;

public enum CipTransportMode
{
    Auto = 0,
    DirectUcmm = 1,
    UnconnectedSend52 = 2
}

public sealed class PlcIdentityInfo
{
    public ushort VendorId { get; init; }
    public ushort DeviceType { get; init; }
    public ushort ProductCode { get; init; }
    public byte MajorRevision { get; init; }
    public byte MinorRevision { get; init; }
    public uint SerialNumber { get; init; }
    public string ProductName { get; init; } = string.Empty;

    public string Summary =>
        string.IsNullOrWhiteSpace(ProductName)
            ? $"Vendor=0x{VendorId:X4}, Code={ProductCode}, Rev={MajorRevision}.{MinorRevision}"
            : $"{ProductName} (Rev {MajorRevision}.{MinorRevision}, SN: {SerialNumber:X8})";
}

public sealed class CipReadResult
{
    public bool Success { get; init; }
    public string TagName { get; init; } = string.Empty;
    public ushort DataTypeCode { get; init; }
    public string DataTypeName { get; init; } = string.Empty;
    public string ValueText { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public string RawRequestHex { get; init; } = string.Empty;
    public string RawResponseHex { get; init; } = string.Empty;
    public byte GeneralStatus { get; init; }
    public string TransportUsed { get; init; } = string.Empty;
}

public sealed class CipWriteResult
{
    public bool Success { get; init; }
    public string TagName { get; init; } = string.Empty;
    public string WrittenDescription { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public string RawRequestHex { get; init; } = string.Empty;
    public string RawResponseHex { get; init; } = string.Empty;
    public byte GeneralStatus { get; init; }
    public string TransportUsed { get; init; } = string.Empty;
}

/// <summary>
/// 欧姆龙 NJ/NX 系列 (含 NX1P2) 原生 EtherNet/IP (CIP) 显式报文客户端。
/// 支持：
/// - ListIdentity (0x0063) 读取 PLC 型号与固件信息
/// - RegisterSession (0x0065) / UnregisterSession (0x0066)
/// - SendRRData (0x006F) + Read Tag (0x4C) 直接 UCMM 方式与 Unconnected Send (0x52) 路由方式
/// - 自动解码 STRING (0x00D0) 及 BOOL/INT/DINT/UINT/WORD/REAL 等常见 CIP 类型
/// </summary>
public sealed class OmronEipClient : IDisposable
{
    private const ushort CmdListIdentity = 0x0063;
    private const ushort CmdRegisterSession = 0x0065;
    private const ushort CmdUnregisterSession = 0x0066;
    private const ushort CmdSendRRData = 0x006F;

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private uint _sessionHandle;
    private ulong _contextCounter;
    private CipTransportMode _resolvedMode = CipTransportMode.DirectUcmm;
    private int _preferredBoolWriteBytes = 2; // 欧姆龙 NJ/NX 默认 2 字节 BOOL，若报错自动回退 1 字节
    private readonly Dictionary<string, ushort> _tagTypeCache = new(StringComparer.OrdinalIgnoreCase);

    public bool IsConnected => _tcp is { Connected: true } && _stream != null && _sessionHandle != 0;
    public string Host { get; private set; } = string.Empty;
    public int Port { get; private set; } = 44818;
    public int TimeoutMs { get; set; } = 3000;
    public byte RouteSlot { get; set; } = 0;

    public async Task<PlcIdentityInfo?> ConnectAsync(string host, int port = 44818, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            CloseInternal();

            Host = host.Trim();
            Port = port;
            _resolvedMode = CipTransportMode.DirectUcmm;
            _tagTypeCache.Clear();

            var tcp = new TcpClient { NoDelay = true };
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeoutMs);

            await tcp.ConnectAsync(Host, Port, timeoutCts.Token);
            _tcp = tcp;
            _stream = tcp.GetStream();

            // 1. 先尝试 ListIdentity 获取设备型号（非强制，失败不影响注册会话）
            PlcIdentityInfo? identity = null;
            try
            {
                identity = await QueryIdentityInternalAsync(ct);
            }
            catch
            {
                // 某些模拟器或防火墙配置下可能跳过 ListIdentity，继续 RegisterSession
            }

            // 2. RegisterSession (0x0065)
            await RegisterSessionInternalAsync(ct);
            return identity;
        }
        catch
        {
            CloseInternal();
            throw;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _ioLock.WaitAsync();
        try
        {
            if (_stream != null && _sessionHandle != 0)
            {
                try
                {
                    var packet = BuildEncapsulationHeader(CmdUnregisterSession, _sessionHandle, Array.Empty<byte>());
                    using var cts = new CancellationTokenSource(500);
                    await _stream.WriteAsync(packet, cts.Token);
                }
                catch
                {
                    // 忽略断开时的网络错误
                }
            }

            CloseInternal();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<CipReadResult> ReadTagAsync(
        string tagName,
        CipTransportMode mode = CipTransportMode.Auto,
        ushort elementCount = 1,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return new CipReadResult
            {
                Success = false,
                TagName = tagName,
                ErrorMessage = "变量名不能为空"
            };
        }

        await _ioLock.WaitAsync(ct);
        try
        {
            if (!IsConnected)
            {
                return new CipReadResult
                {
                    Success = false,
                    TagName = tagName,
                    ErrorMessage = "尚未连接 PLC"
                };
            }

            if (mode == CipTransportMode.Auto)
            {
                var first = await ReadTagSingleAttemptAsync(tagName.Trim(), _resolvedMode, elementCount, ct);
                if (first.Success)
                {
                    return first;
                }

                // 如果首次失败且属于服务/路径层不支持，自动尝试另一种封装方式
                if (first.GeneralStatus is 0x08 or 0x04 or 0x01 or 0x1E or 0xFF)
                {
                    var altMode = _resolvedMode == CipTransportMode.DirectUcmm
                        ? CipTransportMode.UnconnectedSend52
                        : CipTransportMode.DirectUcmm;
                    var second = await ReadTagSingleAttemptAsync(tagName.Trim(), altMode, elementCount, ct);
                    if (second.Success)
                    {
                        _resolvedMode = altMode;
                        return second;
                    }
                }

                return first;
            }

            return await ReadTagSingleAttemptAsync(tagName.Trim(), mode, elementCount, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            return new CipReadResult
            {
                Success = false,
                TagName = tagName,
                ErrorMessage = $"通信超时或连接中断：{ex.Message}"
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<CipReadResult> ReadTagSingleAttemptAsync(
        string tagName,
        CipTransportMode mode,
        ushort elementCount,
        CancellationToken ct)
    {
        byte[] readTagService = BuildReadTagServicePayload(tagName, elementCount);
        byte[] cipPayload = mode == CipTransportMode.UnconnectedSend52
            ? WrapUnconnectedSend0x52(readTagService, RouteSlot)
            : readTagService;

        byte[] cpfData = BuildSendRRDataPayload(cipPayload);
        byte[] requestPacket = BuildEncapsulationHeader(CmdSendRRData, _sessionHandle, cpfData);

        var (replyCmd, replyStatus, replyData, rawResponse) = await SendAndReceiveEncapAsync(requestPacket, ct);

        string reqHex = ToHex(requestPacket);
        string rspHex = ToHex(rawResponse);
        string modeLabel = mode == CipTransportMode.UnconnectedSend52 ? "0x52路由封装" : "UCMM直连0x4C";

        if (replyCmd != CmdSendRRData)
        {
            return new CipReadResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = 0xFF,
                ErrorMessage = $"收到非预期响应命令 0x{replyCmd:X4}",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        if (replyStatus != 0)
        {
            return new CipReadResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = 0xFF,
                ErrorMessage = $"EtherNet/IP 封装错误 (Status=0x{replyStatus:X8})",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        byte[]? cipReply = ExtractUnconnectedDataItem(replyData);
        if (cipReply == null || cipReply.Length < 4)
        {
            return new CipReadResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = 0xFF,
                ErrorMessage = "响应中未找到有效的 CIP 数据项 (0x00B2)",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        byte replyService = cipReply[0];
        byte generalStatus = cipReply[2];
        byte addStatusWords = cipReply[3];
        int headerLen = 4 + addStatusWords * 2;

        if (generalStatus != 0)
        {
            string extHex = string.Empty;
            if (addStatusWords > 0 && cipReply.Length >= headerLen)
            {
                extHex = $" (扩展码: {ToHex(cipReply.AsSpan(4, addStatusWords * 2))})";
            }

            return new CipReadResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = generalStatus,
                ErrorMessage = $"CIP 错误 0x{generalStatus:X2}{extHex}：{TranslateCipStatus(generalStatus)}",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        if (replyService != 0xCC)
        {
            return new CipReadResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = 0xFF,
                ErrorMessage = $"收到非 ReadTag 响应服务码 0x{replyService:X2} (期望 0xCC)",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        if (cipReply.Length < headerLen + 2)
        {
            return new CipReadResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = 0xFF,
                ErrorMessage = "CIP 响应数据长度不足，缺少数据类型字段",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        ushort dataType = BinaryPrimitives.ReadUInt16LittleEndian(cipReply.AsSpan(headerLen, 2));
        _tagTypeCache[tagName] = dataType;
        var (typeName, formattedValue) = DecodeCipValue(dataType, cipReply.AsSpan(headerLen + 2));

        return new CipReadResult
        {
            Success = true,
            TagName = tagName,
            DataTypeCode = dataType,
            DataTypeName = typeName,
            ValueText = formattedValue,
            RawRequestHex = reqHex,
            RawResponseHex = rspHex,
            TransportUsed = modeLabel
        };
    }

    /// <summary>
    /// 写入 BOOL 标签（如触发按钮 AA）。自动兼容欧姆龙 2 字节与标准 1 字节 BOOL 编码。
    /// </summary>
    public async Task<CipWriteResult> WriteBoolAsync(
        string tagName,
        bool value,
        CipTransportMode mode = CipTransportMode.Auto,
        CancellationToken ct = default)
    {
        byte[] payload = _preferredBoolWriteBytes == 2
            ? new byte[] { (byte)(value ? 1 : 0), 0x00 }
            : new byte[] { (byte)(value ? 1 : 0) };

        var first = await WriteTagRawAsync(tagName, 0x00C1, payload, value ? "TRUE (BOOL)" : "FALSE (BOOL)", mode, ct);
        if (first.Success)
        {
            return first;
        }

        // 若 PLC 提示数据长度不匹配 (0x13 数据不足 / 0x15 数据过多 / 0x09 值无效)，自动切换 1/2 字节重试
        if (first.GeneralStatus is 0x13 or 0x15 or 0x09)
        {
            int altBytes = _preferredBoolWriteBytes == 2 ? 1 : 2;
            byte[] altPayload = altBytes == 2
                ? new byte[] { (byte)(value ? 1 : 0), 0x00 }
                : new byte[] { (byte)(value ? 1 : 0) };
            var second = await WriteTagRawAsync(tagName, 0x00C1, altPayload, value ? "TRUE (BOOL)" : "FALSE (BOOL)", mode, ct);
            if (second.Success)
            {
                _preferredBoolWriteBytes = altBytes;
                return second;
            }
        }

        return first;
    }

    /// <summary>
    /// 写入整数类型标签（如节点号 NODE）。会自动识别目标变量在 PLC 中的实际类型 (UINT/INT/DINT/UDINT/WORD/USINT/SINT)。
    /// </summary>
    public async Task<CipWriteResult> WriteIntegerAutoTypeAsync(
        string tagName,
        long value,
        CipTransportMode mode = CipTransportMode.Auto,
        CancellationToken ct = default)
    {
        string trimmed = tagName.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new CipWriteResult { Success = false, TagName = tagName, ErrorMessage = "变量名不能为空" };
        }

        ushort dataType;
        if (!_tagTypeCache.TryGetValue(trimmed, out dataType))
        {
            var probe = await ReadTagAsync(trimmed, mode, 1, ct);
            if (probe.Success && probe.DataTypeCode != 0)
            {
                dataType = probe.DataTypeCode;
            }
            else
            {
                // 如果首次探测失败但不是网络断线，直接把探测错误透出（例如 0x05 变量未公开）
                if (probe.GeneralStatus is 0x05 or 0x04 or 0x0F)
                {
                    return new CipWriteResult
                    {
                        Success = false,
                        TagName = trimmed,
                        GeneralStatus = probe.GeneralStatus,
                        ErrorMessage = probe.ErrorMessage,
                        RawRequestHex = probe.RawRequestHex,
                        RawResponseHex = probe.RawResponseHex,
                        TransportUsed = probe.TransportUsed
                    };
                }

                // 默认按欧姆龙 EC_CoESDORead.NodeAdr 的标准类型 UINT (0x00C7)
                dataType = 0x00C7;
            }
        }

        var (bytes, typeLabel) = EncodeIntegerPayload(dataType, value);
        return await WriteTagRawAsync(trimmed, dataType, bytes, $"{value} ({typeLabel})", mode, ct);
    }

    public async Task<CipWriteResult> WriteTagRawAsync(
        string tagName,
        ushort dataTypeCode,
        byte[] valueBytes,
        string description,
        CipTransportMode mode = CipTransportMode.Auto,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return new CipWriteResult { Success = false, TagName = tagName, ErrorMessage = "变量名不能为空" };
        }

        await _ioLock.WaitAsync(ct);
        try
        {
            if (!IsConnected)
            {
                return new CipWriteResult { Success = false, TagName = tagName, ErrorMessage = "尚未连接 PLC" };
            }

            if (mode == CipTransportMode.Auto)
            {
                var first = await WriteTagSingleAttemptAsync(tagName.Trim(), dataTypeCode, valueBytes, description, _resolvedMode, ct);
                if (first.Success)
                {
                    return first;
                }

                if (first.GeneralStatus is 0x08 or 0x04 or 0x01 or 0x1E or 0xFF)
                {
                    var altMode = _resolvedMode == CipTransportMode.DirectUcmm
                        ? CipTransportMode.UnconnectedSend52
                        : CipTransportMode.DirectUcmm;
                    var second = await WriteTagSingleAttemptAsync(tagName.Trim(), dataTypeCode, valueBytes, description, altMode, ct);
                    if (second.Success)
                    {
                        _resolvedMode = altMode;
                        return second;
                    }
                }

                return first;
            }

            return await WriteTagSingleAttemptAsync(tagName.Trim(), dataTypeCode, valueBytes, description, mode, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            return new CipWriteResult
            {
                Success = false,
                TagName = tagName,
                ErrorMessage = $"通信超时或连接中断：{ex.Message}"
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<CipWriteResult> WriteTagSingleAttemptAsync(
        string tagName,
        ushort dataTypeCode,
        byte[] valueBytes,
        string description,
        CipTransportMode mode,
        CancellationToken ct)
    {
        byte[] writeTagService = BuildWriteTagServicePayload(tagName, dataTypeCode, valueBytes, elementCount: 1);
        byte[] cipPayload = mode == CipTransportMode.UnconnectedSend52
            ? WrapUnconnectedSend0x52(writeTagService, RouteSlot)
            : writeTagService;

        byte[] cpfData = BuildSendRRDataPayload(cipPayload);
        byte[] requestPacket = BuildEncapsulationHeader(CmdSendRRData, _sessionHandle, cpfData);

        var (replyCmd, replyStatus, replyData, rawResponse) = await SendAndReceiveEncapAsync(requestPacket, ct);

        string reqHex = ToHex(requestPacket);
        string rspHex = ToHex(rawResponse);
        string modeLabel = mode == CipTransportMode.UnconnectedSend52 ? "0x52路由封装" : "UCMM直连0x4D";

        if (replyCmd != CmdSendRRData || replyStatus != 0)
        {
            return new CipWriteResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = 0xFF,
                ErrorMessage = $"EtherNet/IP 写入封装失败 (Cmd=0x{replyCmd:X4}, Status=0x{replyStatus:X8})",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        byte[]? cipReply = ExtractUnconnectedDataItem(replyData);
        if (cipReply == null || cipReply.Length < 4)
        {
            return new CipWriteResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = 0xFF,
                ErrorMessage = "写入响应中未找到有效的 CIP 数据项 (0x00B2)",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        byte replyService = cipReply[0];
        byte generalStatus = cipReply[2];
        byte addStatusWords = cipReply[3];
        int headerLen = 4 + addStatusWords * 2;

        if (generalStatus != 0)
        {
            string extHex = addStatusWords > 0 && cipReply.Length >= headerLen
                ? $" (扩展码: {ToHex(cipReply.AsSpan(4, addStatusWords * 2))})"
                : string.Empty;

            return new CipWriteResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = generalStatus,
                ErrorMessage = $"CIP 写入错误 0x{generalStatus:X2}{extHex}：{TranslateCipStatus(generalStatus)}",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        if (replyService != 0xCD)
        {
            return new CipWriteResult
            {
                Success = false,
                TagName = tagName,
                GeneralStatus = 0xFF,
                ErrorMessage = $"收到非 WriteTag 响应服务码 0x{replyService:X2} (期望 0xCD)",
                RawRequestHex = reqHex,
                RawResponseHex = rspHex,
                TransportUsed = modeLabel
            };
        }

        return new CipWriteResult
        {
            Success = true,
            TagName = tagName,
            WrittenDescription = description,
            RawRequestHex = reqHex,
            RawResponseHex = rspHex,
            TransportUsed = modeLabel
        };
    }

    public static byte[] BuildWriteTagServicePayload(string tagName, ushort dataTypeCode, byte[] valueBytes, ushort elementCount = 1)
    {
        byte[] epath = BuildSymbolicEpath(tagName);
        byte[] msg = new byte[2 + epath.Length + 2 + 2 + valueBytes.Length];
        int offset = 0;
        msg[offset++] = 0x4D; // CIP Write Tag Service
        msg[offset++] = (byte)(epath.Length / 2);
        Buffer.BlockCopy(epath, 0, msg, offset, epath.Length);
        offset += epath.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(offset, 2), dataTypeCode);
        offset += 2;
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(offset, 2), elementCount);
        offset += 2;
        Buffer.BlockCopy(valueBytes, 0, msg, offset, valueBytes.Length);
        return msg;
    }

    private static (byte[] Bytes, string TypeName) EncodeIntegerPayload(ushort typeCode, long value)
    {
        switch (typeCode)
        {
            case 0x00C2: // SINT
                return (new byte[] { unchecked((byte)(sbyte)value) }, "SINT");
            case 0x00C6: // USINT
                return (new byte[] { unchecked((byte)value) }, "USINT");
            case 0x00D1: // BYTE
                return (new byte[] { unchecked((byte)value) }, "BYTE");
            case 0x00C3: // INT
            {
                byte[] b = new byte[2];
                BinaryPrimitives.WriteInt16LittleEndian(b, (short)value);
                return (b, "INT");
            }
            case 0x00D2: // WORD
            {
                byte[] b = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)value);
                return (b, "WORD");
            }
            case 0x00C4: // DINT
            {
                byte[] b = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(b, (int)value);
                return (b, "DINT");
            }
            case 0x00C8: // UDINT
            {
                byte[] b = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)value);
                return (b, "UDINT");
            }
            case 0x00D3: // DWORD
            {
                byte[] b = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)value);
                return (b, "DWORD");
            }
            case 0x00C7: // UINT (默认，EC_CoESDORead.NodeAdr 要求 UINT)
            default:
            {
                byte[] b = new byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)value);
                return (b, "UINT");
            }
        }
    }

    private async Task<PlcIdentityInfo?> QueryIdentityInternalAsync(CancellationToken ct)
    {
        byte[] packet = BuildEncapsulationHeader(CmdListIdentity, 0, Array.Empty<byte>());
        var (replyCmd, replyStatus, replyData, _) = await SendAndReceiveEncapAsync(packet, ct);

        if (replyCmd != CmdListIdentity || replyStatus != 0 || replyData.Length < 4)
        {
            return null;
        }

        return ParseIdentityResponse(replyData);
    }

    private static PlcIdentityInfo? ParseIdentityResponse(byte[] replyData)
    {
        // CPF: ItemCount(2), ItemType(2=0x000C), ItemLen(2), ProtocolVer(2), SocketAddr(16),
        // VendorId(2), DeviceType(2), ProductCode(2), RevMajor(1), RevMinor(1), Status(2), Serial(4), NameLen(1), Name(...)
        int offset = 0;
        ushort itemCount = BinaryPrimitives.ReadUInt16LittleEndian(replyData.AsSpan(offset, 2));
        offset += 2;

        for (int i = 0; i < itemCount && offset + 4 <= replyData.Length; i++)
        {
            ushort typeId = BinaryPrimitives.ReadUInt16LittleEndian(replyData.AsSpan(offset, 2));
            ushort itemLen = BinaryPrimitives.ReadUInt16LittleEndian(replyData.AsSpan(offset + 2, 2));
            offset += 4;

            if (typeId == 0x000C && offset + itemLen <= replyData.Length && itemLen >= 33)
            {
                ReadOnlySpan<byte> item = replyData.AsSpan(offset, itemLen);
                ushort vendorId = BinaryPrimitives.ReadUInt16LittleEndian(item.Slice(18, 2));
                ushort deviceType = BinaryPrimitives.ReadUInt16LittleEndian(item.Slice(20, 2));
                ushort productCode = BinaryPrimitives.ReadUInt16LittleEndian(item.Slice(22, 2));
                byte revMajor = item[24];
                byte revMinor = item[25];
                uint serial = BinaryPrimitives.ReadUInt32LittleEndian(item.Slice(28, 4));
                byte nameLen = item[32];
                string productName = item.Length >= 33 + nameLen
                    ? Encoding.UTF8.GetString(item.Slice(33, nameLen)).TrimEnd('\0')
                    : string.Empty;

                return new PlcIdentityInfo
                {
                    VendorId = vendorId,
                    DeviceType = deviceType,
                    ProductCode = productCode,
                    MajorRevision = revMajor,
                    MinorRevision = revMinor,
                    SerialNumber = serial,
                    ProductName = productName
                };
            }

            offset += itemLen;
        }

        return null;
    }

    private async Task RegisterSessionInternalAsync(CancellationToken ct)
    {
        byte[] regPayload = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(regPayload.AsSpan(0, 2), 1); // Protocol Version = 1
        BinaryPrimitives.WriteUInt16LittleEndian(regPayload.AsSpan(2, 2), 0); // Options Flags = 0

        byte[] packet = BuildEncapsulationHeader(CmdRegisterSession, 0, regPayload);
        var (replyCmd, replyStatus, _, rawResponse) = await SendAndReceiveEncapAsync(packet, ct);

        if (replyCmd != CmdRegisterSession || replyStatus != 0)
        {
            throw new IOException($"RegisterSession 失败 (Cmd=0x{replyCmd:X4}, Status=0x{replyStatus:X8})");
        }

        _sessionHandle = BinaryPrimitives.ReadUInt32LittleEndian(rawResponse.AsSpan(4, 4));
        if (_sessionHandle == 0)
        {
            throw new IOException("PLC 返回的 SessionHandle 为 0");
        }
    }

    private async Task<(ushort Command, uint Status, byte[] Data, byte[] RawPacket)> SendAndReceiveEncapAsync(
        byte[] requestPacket,
        CancellationToken ct)
    {
        if (_stream == null)
        {
            throw new IOException("网络流未打开");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeoutMs);

        await _stream.WriteAsync(requestPacket, timeoutCts.Token);
        await _stream.FlushAsync(timeoutCts.Token);

        byte[] header = new byte[24];
        await ReadExactAsync(_stream, header, timeoutCts.Token);

        ushort cmd = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0, 2));
        ushort length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2, 2));
        uint status = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));

        byte[] data = length > 0 ? new byte[length] : Array.Empty<byte>();
        if (length > 0)
        {
            await ReadExactAsync(_stream, data, timeoutCts.Token);
        }

        byte[] raw = new byte[24 + length];
        Buffer.BlockCopy(header, 0, raw, 0, 24);
        if (length > 0)
        {
            Buffer.BlockCopy(data, 0, raw, 24, length);
        }

        return (cmd, status, data, raw);
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int readTotal = 0;
        while (readTotal < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(readTotal, buffer.Length - readTotal), ct);
            if (n == 0)
            {
                throw new IOException("远端 PLC 已主动关闭连接");
            }

            readTotal += n;
        }
    }

    private byte[] BuildEncapsulationHeader(ushort command, uint sessionHandle, byte[] payload)
    {
        byte[] packet = new byte[24 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(0, 2), command);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4, 4), sessionHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8, 4), 0); // Status
        ulong ctx = ++_contextCounter;
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(12, 8), ctx);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(20, 4), 0); // Options
        if (payload.Length > 0)
        {
            Buffer.BlockCopy(payload, 0, packet, 24, payload.Length);
        }

        return packet;
    }

    private static byte[] BuildSendRRDataPayload(byte[] cipMessage)
    {
        // InterfaceHandle(4=0) + Timeout(2=5) + ItemCount(2=2)
        // Item1: NullAddress(0x0000), Len(0)
        // Item2: UnconnectedData(0x00B2), Len(cipMessage.Length), Data(cipMessage)
        byte[] buf = new byte[16 + cipMessage.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), 5);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8, 2), 0x0000);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(10, 2), 0x0000);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), 0x00B2);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), (ushort)cipMessage.Length);
        Buffer.BlockCopy(cipMessage, 0, buf, 16, cipMessage.Length);
        return buf;
    }

    public static byte[] BuildReadTagServicePayload(string tagName, ushort elementCount = 1)
    {
        byte[] epath = BuildSymbolicEpath(tagName);
        byte[] msg = new byte[2 + epath.Length + 2];
        msg[0] = 0x4C; // CIP Read Tag Service
        msg[1] = (byte)(epath.Length / 2); // Path size in 16-bit words
        Buffer.BlockCopy(epath, 0, msg, 2, epath.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(2 + epath.Length, 2), elementCount);
        return msg;
    }

    /// <summary>
    /// 将标签路径（如 VVV、MyStruct.Field、registers[67]）编码为 CIP ANSI Extended Symbolic EPATH。
    /// </summary>
    public static byte[] BuildSymbolicEpath(string tagName)
    {
        using var ms = new MemoryStream();
        string[] parts = tagName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawPart in parts)
        {
            string part = rawPart.Trim();
            int bracketStart = part.IndexOf('[');
            string symbol = bracketStart >= 0 ? part[..bracketStart] : part;

            if (!string.IsNullOrEmpty(symbol))
            {
                // 欧姆龙 NJ/NX 符号段 (0x91) 使用 UTF-8 编码，支持中文/日文全局变量名
                byte[] nameBytes = Encoding.UTF8.GetBytes(symbol);
                if (nameBytes.Length > 255)
                {
                    throw new ArgumentException($"变量名段过长：{symbol}");
                }

                ms.WriteByte(0x91); // ANSI Extended Symbolic Segment
                ms.WriteByte((byte)nameBytes.Length);
                ms.Write(nameBytes, 0, nameBytes.Length);
                if ((nameBytes.Length & 1) == 1)
                {
                    ms.WriteByte(0x00); // Pad to 16-bit word boundary
                }
            }

            if (bracketStart >= 0)
            {
                int bracketEnd = part.IndexOf(']', bracketStart);
                if (bracketEnd > bracketStart + 1)
                {
                    string idxStr = part[(bracketStart + 1)..bracketEnd].Trim();
                    string[] indices = idxStr.Split(',', StringSplitOptions.RemoveEmptyEntries);
                    foreach (string idxToken in indices)
                    {
                        if (!uint.TryParse(idxToken.Trim(), out uint index))
                        {
                            throw new ArgumentException($"无效的数组下标：{idxToken}");
                        }

                        if (index <= 0xFF)
                        {
                            ms.WriteByte(0x28); // 8-bit Element ID
                            ms.WriteByte((byte)index);
                        }
                        else if (index <= 0xFFFF)
                        {
                            ms.WriteByte(0x29); // 16-bit Element ID
                            ms.WriteByte(0x00);
                            ms.WriteByte((byte)(index & 0xFF));
                            ms.WriteByte((byte)((index >> 8) & 0xFF));
                        }
                        else
                        {
                            ms.WriteByte(0x2A); // 32-bit Element ID
                            ms.WriteByte(0x00);
                            byte[] b = new byte[4];
                            BinaryPrimitives.WriteUInt32LittleEndian(b, index);
                            ms.Write(b, 0, 4);
                        }
                    }
                }
            }
        }

        return ms.ToArray();
    }

    private static byte[] WrapUnconnectedSend0x52(byte[] embeddedCip, byte slot)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x52); // Unconnected Send
        ms.WriteByte(0x02); // Path size: 2 words
        ms.WriteByte(0x20); // Class ID
        ms.WriteByte(0x06); // Connection Manager (0x06)
        ms.WriteByte(0x24); // Instance ID
        ms.WriteByte(0x01); // Instance 1

        // Priority / Time_Tick (0x0A) & Time-out_Ticks (0x0E)
        ms.WriteByte(0x0A);
        ms.WriteByte(0x0E);

        // Embedded Message Request Size (UINT LE)
        Span<byte> lenBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(lenBytes, (ushort)embeddedCip.Length);
        ms.Write(lenBytes);
        ms.Write(embeddedCip, 0, embeddedCip.Length);

        // Pad byte if embedded message length is odd
        if ((embeddedCip.Length & 1) == 1)
        {
            ms.WriteByte(0x00);
        }

        // Route Path Size (1 word = 2 bytes), Reserved (0x00), Port 1 (Backplane), Slot
        ms.WriteByte(0x01);
        ms.WriteByte(0x00);
        ms.WriteByte(0x01);
        ms.WriteByte(slot);

        return ms.ToArray();
    }

    private static byte[]? ExtractUnconnectedDataItem(byte[] sendRRDataPayload)
    {
        if (sendRRDataPayload.Length < 8)
        {
            return null;
        }

        // Skip InterfaceHandle(4) + Timeout(2)
        ushort itemCount = BinaryPrimitives.ReadUInt16LittleEndian(sendRRDataPayload.AsSpan(6, 2));
        int offset = 8;

        for (int i = 0; i < itemCount && offset + 4 <= sendRRDataPayload.Length; i++)
        {
            ushort typeId = BinaryPrimitives.ReadUInt16LittleEndian(sendRRDataPayload.AsSpan(offset, 2));
            ushort itemLen = BinaryPrimitives.ReadUInt16LittleEndian(sendRRDataPayload.AsSpan(offset + 2, 2));
            offset += 4;

            if (offset + itemLen > sendRRDataPayload.Length)
            {
                return null;
            }

            if (typeId == 0x00B2)
            {
                byte[] data = new byte[itemLen];
                Buffer.BlockCopy(sendRRDataPayload, offset, data, 0, itemLen);
                return data;
            }

            offset += itemLen;
        }

        return null;
    }

    public static (string TypeName, string ValueText) DecodeCipValue(ushort typeCode, ReadOnlySpan<byte> payload)
    {
        switch (typeCode)
        {
            case 0x00D0: // CIP STRING (2-byte LE length + UTF-8/ASCII chars)
            {
                if (payload.Length >= 2)
                {
                    ushort strLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(0, 2));
                    int avail = payload.Length - 2;
                    if (strLen <= avail)
                    {
                        string text = Encoding.UTF8.GetString(payload.Slice(2, strLen)).TrimEnd('\0');
                        return ("STRING", text);
                    }
                }

                // 兜底：若某些固件直接返回以 0x00 结尾的字符数组
                int zeroIdx = payload.IndexOf((byte)0);
                var slice = zeroIdx >= 0 ? payload[..zeroIdx] : payload;
                return ("STRING", Encoding.UTF8.GetString(slice));
            }
            case 0x00DA: // SHORT_STRING (1-byte length + chars)
            {
                if (payload.Length >= 1)
                {
                    int strLen = Math.Min(payload[0], payload.Length - 1);
                    return ("SHORT_STRING", Encoding.UTF8.GetString(payload.Slice(1, strLen)).TrimEnd('\0'));
                }
                return ("SHORT_STRING", string.Empty);
            }
            case 0x00C1: // BOOL
                return ("BOOL", payload.Length >= 1 && payload[0] != 0 ? "TRUE" : "FALSE");
            case 0x00C2: // SINT
                return ("SINT", payload.Length >= 1 ? ((sbyte)payload[0]).ToString() : "");
            case 0x00C3: // INT
                return ("INT", payload.Length >= 2 ? BinaryPrimitives.ReadInt16LittleEndian(payload).ToString() : "");
            case 0x00C4: // DINT
                return ("DINT", payload.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(payload).ToString() : "");
            case 0x00C5: // LINT
                return ("LINT", payload.Length >= 8 ? BinaryPrimitives.ReadInt64LittleEndian(payload).ToString() : "");
            case 0x00C6: // USINT
                return ("USINT", payload.Length >= 1 ? payload[0].ToString() : "");
            case 0x00C7: // UINT
                return ("UINT", payload.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(payload).ToString() : "");
            case 0x00C8: // UDINT
                return ("UDINT", payload.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(payload).ToString() : "");
            case 0x00C9: // ULINT
                return ("ULINT", payload.Length >= 8 ? BinaryPrimitives.ReadUInt64LittleEndian(payload).ToString() : "");
            case 0x00CA: // REAL
                return ("REAL", payload.Length >= 4 ? BinaryPrimitives.ReadSingleLittleEndian(payload).ToString("G") : "");
            case 0x00CB: // LREAL
                return ("LREAL", payload.Length >= 8 ? BinaryPrimitives.ReadDoubleLittleEndian(payload).ToString("G") : "");
            case 0x00D1: // BYTE
                return ("BYTE", payload.Length >= 1 ? $"16#{payload[0]:X2}" : "");
            case 0x00D2: // WORD
                return ("WORD", payload.Length >= 2 ? $"16#{BinaryPrimitives.ReadUInt16LittleEndian(payload):X4} ({BinaryPrimitives.ReadUInt16LittleEndian(payload)})" : "");
            case 0x00D3: // DWORD
                return ("DWORD", payload.Length >= 4 ? $"16#{BinaryPrimitives.ReadUInt32LittleEndian(payload):X8}" : "");
            case 0x00D4: // LWORD
                return ("LWORD", payload.Length >= 8 ? $"16#{BinaryPrimitives.ReadUInt64LittleEndian(payload):X16}" : "");
            default:
                return ($"0x{typeCode:X4}", ToHex(payload));
        }
    }

    public static string TranslateCipStatus(byte status) => status switch
    {
        0x01 => "连接失败（请检查路由模式或网络状态）",
        0x04 => "找不到该变量或路径错误！请确认变量已从“内部变量”移到“全局变量”，且“网络公开”设为“仅公开”并已重新下载到 PLC",
        0x05 => "找不到该变量！请确认变量已建在“全局变量”中，且“网络公开”已设为“仅公开/输入/输出”并重新下载到了 PLC",
        0x06 => "返回数据过长（超出单包缓冲，建议缩短字符串或分段读取）",
        0x08 => "PLC 不支持当前服务请求（可尝试切换报文模式）",
        0x09 => "写入的数据类型或数值格式不匹配",
        0x0A => "属性列表错误",
        0x0C => "对象状态冲突",
        0x0E => "变量为只读（请检查是否误勾了常量或网络公开权限）",
        0x0F => "访问权限不足（变量未开放网络公开权限，请设为“仅公开”）",
        0x10 => "设备当前状态不允许执行此读取",
        0x11 => "响应数据过大",
        0x13 => "请求数据不足",
        0x14 => "不支持的属性",
        0x15 => "请求数据过多",
        0x16 => "目标对象不存在",
        0x1E => "嵌入服务执行失败",
        _ => "未知 CIP 错误（可勾选“显示原始报文”查看详细 Hex）"
    };

    private static string ToHex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return string.Empty;
        var sb = new StringBuilder(bytes.Length * 3);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(bytes[i].ToString("X2"));
        }
        return sb.ToString();
    }

    private void CloseInternal()
    {
        _sessionHandle = 0;
        try { _stream?.Dispose(); } catch { }
        try { _tcp?.Close(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _stream = null;
        _tcp = null;
    }

    public void Dispose()
    {
        CloseInternal();
        _ioLock.Dispose();
    }
}
