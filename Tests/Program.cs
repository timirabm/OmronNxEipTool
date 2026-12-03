using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OmronNxEipTool.Protocol;

var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;

var plcState = new MockNx1p2State();
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var serverTask = RunMockNx1p2ServerAsync(listener, plcState, cts.Token);

try
{
    using var client = new OmronEipClient { TimeoutMs = 3000 };
    var id = await client.ConnectAsync("127.0.0.1", port, cts.Token);
    Assert(id != null && id.ProductName == "NX1P2-9024DT", "ListIdentity mismatch");
    Console.WriteLine($"[PASS] ListIdentity: {id!.Summary}");

    // 验证 UTF-8 中文变量名（节点地址 / 读取名称按钮）+ DeviceName 全流程
    var expected = new Dictionary<int, string>
    {
        [2] = "FNI ECT-500-105-S",
        [9] = "FNI ECT-508-105-M",
        [99] = "FNI ECT-106-002-K54",
        [100] = "FNI ECT-116-002-K54"
    };

    foreach (var (nodeNum, expectedName) in expected)
    {
        var wOff = await client.WriteBoolAsync("读取名称按钮", false, CipTransportMode.Auto, cts.Token);
        Assert(wOff.Success, $"Write 读取名称按钮=FALSE failed: {wOff.ErrorMessage}");

        var wNode = await client.WriteIntegerAutoTypeAsync("节点地址", nodeNum, CipTransportMode.Auto, cts.Token);
        Assert(wNode.Success, $"Write 节点地址={nodeNum} failed: {wNode.ErrorMessage}");

        var wOn = await client.WriteBoolAsync("读取名称按钮", true, CipTransportMode.Auto, cts.Token);
        Assert(wOn.Success, $"Write 读取名称按钮=TRUE failed: {wOn.ErrorMessage}");

        var rName = await client.ReadTagAsync("DeviceName", CipTransportMode.Auto, 1, cts.Token);
        Assert(rName.Success && rName.ValueText == expectedName,
            $"Node {nodeNum}: expected '{expectedName}', got '{rName.ValueText}' ({rName.ErrorMessage})");

        Console.WriteLine($"[PASS] 中文变量 UTF-8 通信：节点地址={nodeNum,3} + 读取名称按钮上升沿 => DeviceName = \"{rName.ValueText}\"");
    }

    await client.DisconnectAsync();
    Console.WriteLine("[PASS] All Chinese UTF-8 tag tests passed!");
}
finally
{
    cts.Cancel();
    listener.Stop();
    try { await serverTask; } catch { }
}

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception($"ASSERTION FAILED: {msg}");
}

static async Task RunMockNx1p2ServerAsync(TcpListener listener, MockNx1p2State state, CancellationToken ct)
{
    using var client = await listener.AcceptTcpClientAsync(ct);
    using var stream = client.GetStream();

    while (!ct.IsCancellationRequested)
    {
        byte[] hdr = new byte[24];
        int read = 0;
        while (read < 24)
        {
            int n = await stream.ReadAsync(hdr.AsMemory(read, 24 - read), ct);
            if (n == 0) return;
            read += n;
        }

        ushort cmd = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(0, 2));
        ushort len = BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(2, 2));
        uint session = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
        byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
        int pRead = 0;
        while (pRead < len)
        {
            int n = await stream.ReadAsync(payload.AsMemory(pRead, len - pRead), ct);
            if (n == 0) return;
            pRead += n;
        }

        if (cmd == 0x0063)
        {
            byte[] nameBytes = Encoding.ASCII.GetBytes("NX1P2-9024DT");
            byte[] itemData = new byte[33 + nameBytes.Length + 1];
            BinaryPrimitives.WriteUInt16LittleEndian(itemData.AsSpan(0, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(itemData.AsSpan(18, 2), 0x002F);
            BinaryPrimitives.WriteUInt16LittleEndian(itemData.AsSpan(20, 2), 0x000E);
            BinaryPrimitives.WriteUInt16LittleEndian(itemData.AsSpan(22, 2), 0x0681);
            itemData[24] = 1;
            itemData[25] = 45;
            BinaryPrimitives.WriteUInt32LittleEndian(itemData.AsSpan(28, 4), 0x01234567);
            itemData[32] = (byte)nameBytes.Length;
            Buffer.BlockCopy(nameBytes, 0, itemData, 33, nameBytes.Length);

            byte[] cpf = new byte[6 + itemData.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(cpf.AsSpan(0, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(cpf.AsSpan(2, 2), 0x000C);
            BinaryPrimitives.WriteUInt16LittleEndian(cpf.AsSpan(4, 2), (ushort)itemData.Length);
            Buffer.BlockCopy(itemData, 0, cpf, 6, itemData.Length);
            await WriteEncapAsync(stream, 0x0063, 0, cpf, ct);
        }
        else if (cmd == 0x0065)
        {
            await WriteEncapAsync(stream, 0x0065, 0x11223344, payload, ct);
        }
        else if (cmd == 0x0066)
        {
            return;
        }
        else if (cmd == 0x006F)
        {
            byte[] cpf = BuildMockSendRRDataReply(payload, state);
            await WriteEncapAsync(stream, 0x006F, session, cpf, ct);
        }
    }
}

static byte[] BuildMockSendRRDataReply(byte[] payload, MockNx1p2State state)
{
    ushort cipLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(14, 2));
    ReadOnlySpan<byte> cipReq = payload.AsSpan(16, cipLen);

    if (cipReq[0] == 0x52)
    {
        int pathBytes = cipReq[1] * 2;
        int msgSizeOffset = 2 + pathBytes + 2;
        ushort embeddedLen = BinaryPrimitives.ReadUInt16LittleEndian(cipReq.Slice(msgSizeOffset, 2));
        cipReq = cipReq.Slice(msgSizeOffset + 2, embeddedLen);
    }

    byte service = cipReq[0];
    int reqPathBytes = cipReq[1] * 2;
    string parsedTag = ParseEpathUtf8(cipReq.Slice(2, reqPathBytes));
    byte[] cipReply;

    if (service == 0x4C)
    {
        if (parsedTag == "DeviceName")
        {
            byte[] text = Encoding.UTF8.GetBytes(state.DeviceName);
            cipReply = new byte[8 + text.Length];
            cipReply[0] = 0xCC;
            BinaryPrimitives.WriteUInt16LittleEndian(cipReply.AsSpan(4, 2), 0x00D0);
            BinaryPrimitives.WriteUInt16LittleEndian(cipReply.AsSpan(6, 2), (ushort)text.Length);
            Buffer.BlockCopy(text, 0, cipReply, 8, text.Length);
        }
        else if (parsedTag == "节点地址")
        {
            cipReply = new byte[8];
            cipReply[0] = 0xCC;
            BinaryPrimitives.WriteUInt16LittleEndian(cipReply.AsSpan(4, 2), 0x00C7);
            BinaryPrimitives.WriteUInt16LittleEndian(cipReply.AsSpan(6, 2), state.Node);
        }
        else if (parsedTag == "读取名称按钮")
        {
            cipReply = new byte[7];
            cipReply[0] = 0xCC;
            BinaryPrimitives.WriteUInt16LittleEndian(cipReply.AsSpan(4, 2), 0x00C1);
            cipReply[6] = (byte)(state.Trigger ? 1 : 0);
        }
        else
        {
            cipReply = new byte[] { 0xCC, 0x00, 0x04, 0x00 };
        }
    }
    else if (service == 0x4D)
    {
        int bodyOffset = 2 + reqPathBytes;
        ushort dataType = BinaryPrimitives.ReadUInt16LittleEndian(cipReq.Slice(bodyOffset, 2));
        ReadOnlySpan<byte> valBytes = cipReq.Slice(bodyOffset + 4);

        if (parsedTag == "节点地址" && dataType == 0x00C7 && valBytes.Length == 2)
        {
            state.Node = BinaryPrimitives.ReadUInt16LittleEndian(valBytes);
            cipReply = new byte[] { 0xCD, 0x00, 0x00, 0x00 };
        }
        else if (parsedTag == "读取名称按钮" && dataType == 0x00C1 && valBytes.Length >= 1)
        {
            bool newVal = valBytes[0] != 0;
            if (!state.Trigger && newVal)
            {
                state.DeviceName = state.Node switch
                {
                    2 => "FNI ECT-500-105-S",
                    9 => "FNI ECT-508-105-M",
                    99 => "FNI ECT-106-002-K54",
                    100 => "FNI ECT-116-002-K54",
                    _ => ""
                };
            }
            state.Trigger = newVal;
            cipReply = new byte[] { 0xCD, 0x00, 0x00, 0x00 };
        }
        else
        {
            cipReply = new byte[] { 0xCD, 0x00, 0x04, 0x00 };
        }
    }
    else
    {
        cipReply = new byte[] { (byte)(service | 0x80), 0x00, 0x08, 0x00 };
    }

    byte[] cpf = new byte[16 + cipReply.Length];
    BinaryPrimitives.WriteUInt16LittleEndian(cpf.AsSpan(6, 2), 2);
    BinaryPrimitives.WriteUInt16LittleEndian(cpf.AsSpan(12, 2), 0x00B2);
    BinaryPrimitives.WriteUInt16LittleEndian(cpf.AsSpan(14, 2), (ushort)cipReply.Length);
    Buffer.BlockCopy(cipReply, 0, cpf, 16, cipReply.Length);
    return cpf;
}

static string ParseEpathUtf8(ReadOnlySpan<byte> path)
{
    var sb = new StringBuilder();
    int i = 0;
    while (i < path.Length)
    {
        byte seg = path[i++];
        if (seg == 0x91)
        {
            byte len = path[i++];
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(path.Slice(i, len)));
            i += len + (len & 1);
        }
    }
    return sb.ToString();
}

static async Task WriteEncapAsync(NetworkStream stream, ushort cmd, uint session, byte[] payload, CancellationToken ct)
{
    byte[] pkt = new byte[24 + payload.Length];
    BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(0, 2), cmd);
    BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(2, 2), (ushort)payload.Length);
    BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(4, 4), session);
    if (payload.Length > 0)
        Buffer.BlockCopy(payload, 0, pkt, 24, payload.Length);
    await stream.WriteAsync(pkt, ct);
}

sealed class MockNx1p2State
{
    public ushort Node { get; set; } = 2;
    public bool Trigger { get; set; } = false;
    public string DeviceName { get; set; } = "";
}
