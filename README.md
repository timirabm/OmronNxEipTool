# OmronNxEipTool — 欧姆龙 NX1P2 EtherCAT 节点设备名称读取工具

一款轻量、免依赖的 Windows 桌面小工具（C# / .NET 8 WinForms），通过欧姆龙 **EtherNet/IP (CIP)** 显式报文直连 **NX1P2** 控制器，实现远程切换 EtherCAT 节点号、触发 `EC_CoESDORead` 读取从站设备名称，并汇总到节点扫描地址表。

## 主要特性

- **原生 EtherNet/IP (CIP) 协议实现**（零第三方收费库、无试用限制）
  - 支持 `ListIdentity (0x0063)` 自动识别 PLC 型号、固件版本与序列号
  - 支持 `SendRRData (0x006F)` 直连 UCMM (`0x4C`/`0x4D`) 与路由封装 (`0x52`) 自动识别
  - **全面支持中文全局变量名**（CIP `0x91` 符号段按 UTF-8 字节编码与偶字节对齐）
  - 写入整数时自动探测目标变量实际类型（`UINT` / `INT` / `WORD` / `DINT` 等），写入 `BOOL` 自动兼容 1/2 字节编码
- **一键查找节点设备名称**
  - 输入目标节点号，点击 **▶ 查找设备名称**（或按回车），自动完成：
    1. 立即清空上一轮结果并提示 `查找设备中...`
    2. `读取名称按钮 = OFF` → 写入 `节点地址` → 置位 `读取名称按钮 = ON`（上升沿触发 `EC_CoESDORead`）
    3. 等待 SDO 完成并读取 `DeviceName`，随后自动复位 `读取名称按钮 = OFF`
    4. 将结果展示在顶部大字号框并记录到 **节点扫描地址表**（双击可复制设备名称）
- **便携单文件部署**
  - 默认 PLC IP 为 `192.168.0.1`，配置自动保存在 `%LOCALAPPDATA%\OmronNxEipTool\config.json`
  - 可打包为全内置单文件 `.exe`，拷贝到未安装 .NET 8 的工控机上即可直接双击运行

## NX1P2 侧配置要求（Sysmac Studio）

在 Sysmac Studio 的 **数据 → 全局变量** 中定义以下 3 个变量，并将 **网络公开（Network Publish）** 均设为 **仅公开（Publish Only）**，同步下载到 PLC：

| 全局变量名 | 数据类型 | 连接位置 |
| :--- | :--- | :--- |
| `节点地址` | `UINT` | `EC_CoESDORead` 的 `NodeAdr` |
| `读取名称按钮` | `BOOL` | `EC_CoESDORead` 的 `Execute` |
| `DeviceName` | `STRING[256]` | `EC_CoESDORead` 的 `ReadDat` |

> SDO 参数对象 `SdoObj` 的 `Index` 设为 `16#1008`（CoE Manufacturer Device Name）。

## 目录结构

```text
OmronNxEipTool/
├── Protocol/OmronEipClient.cs   # 纯 C# 欧姆龙 EtherNet/IP (CIP) 读写客户端
├── Models/AppConfig.cs          # 本地配置持久化 (%LOCALAPPDATA%)
├── MainForm.cs                  # WinForms 桌面界面
├── Program.cs                   # 应用入口
├── app.ico                      # 多分辨率应用图标
├── OmronNxEipTool.csproj        # .NET 8 Windows 工程文件
└── Tests/                       # 本地模拟 NX1P2 服务端与 UTF-8 读写端到端测试
```

## 编译、测试与打包

环境要求：`.NET 8.0 SDK`（Windows x64）

```powershell
# 1. 运行本地模拟 NX1P2 的 CIP 读写与 UTF-8 中文变量测试
dotnet run --project Tests/OmronNxEipTool.Tests.csproj

# 2. 编译桌面程序
dotnet build OmronNxEipTool.csproj -c Release

# 3. 打包为全内置免环境单文件 EXE（无需目标电脑安装 .NET 8）
dotnet publish OmronNxEipTool.csproj -c Release -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none -p:DebugSymbols=false `
  -o publish
```
