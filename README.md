<div align="center">

<img src="https://readme-typing-svg.demolab.com?font=Microsoft%20YaHei&weight=600&size=26&duration=3500&pause=1200&color=1D1D1F&center=true&vCenter=true&width=760&height=70&lines=%E5%8D%8E%E4%B8%BA%E5%88%86%E4%BA%AB%20%C2%B7%20Windows%20%E7%AB%AF%E7%AC%AC%E4%B8%89%E6%96%B9%E5%AE%9E%E7%8E%B0%3B%E4%B8%8D%E8%A3%85%E7%94%B5%E8%84%91%E7%AE%A1%E5%AE%B6%EF%BC%8C%E4%B9%9F%E8%83%BD%E5%92%8C%E5%8D%8E%E4%B8%BA%E8%AE%BE%E5%A4%87%E4%BA%92%E4%BC%A0%E6%96%87%E4%BB%B6%3BUDP%20CoAP%20%E5%8F%91%E7%8E%B0%20%C2%B7%20BLE%20%E8%BE%85%E5%8A%A9%20%C2%B7%20DFile%20%E4%BC%A0%E8%BE%93%3B%E4%B8%8D%E7%99%BB%E5%BD%95%20%C2%B7%20%E4%B8%8D%E4%B8%8A%E4%BC%A0%20%C2%B7%20%E8%BA%AB%E4%BB%BD%E5%AF%86%E9%92%A5%E5%8F%AA%E5%AD%98%E6%9C%AC%E6%9C%BA" alt="华为分享 · Windows 端第三方实现" />

<p>
  <img src="https://img.shields.io/github/license/zhubowen-bot/huawei-share-windows?style=flat-square" alt="License" />
  <img src="https://img.shields.io/badge/version-1.0.0-1D1D1F?style=flat-square" alt="Version" />
  <img src="https://img.shields.io/badge/platform-Windows%2010%201809%2B%20x64-0078D4?style=flat-square" alt="Platform" />
  <img src="https://img.shields.io/badge/.NET%20SDK-10-512BD4?style=flat-square" alt=".NET SDK" />
</p>

<p>
  <img src="https://img.shields.io/github/stars/zhubowen-bot/huawei-share-windows?style=flat-square" alt="Stars" />
  <img src="https://img.shields.io/github/issues/zhubowen-bot/huawei-share-windows?style=flat-square" alt="Issues" />
  <img src="https://img.shields.io/github/last-commit/zhubowen-bot/huawei-share-windows?style=flat-square" alt="Last Commit" />
</p>

<p>Windows 端的华为分享（Huawei Share）第三方互操作实现。<br/>自己实现发现、认证、预览通道、文件通道与多条传输链路，不依赖华为电脑管家。</p>

</div>

> **第三方互操作性实现，与华为公司无隶属、赞助或合作关系。**「华为分享」「HarmonyOS」「华为」是其各自权利人的商标，此处仅用于说明兼容对象。使用前请阅读[责任说明](#责任说明)。

## 目录

- [简介](#简介)
- [功能特性](#功能特性)
- [快速开始](#快速开始)
- [安装](#安装)
- [使用方法](#使用方法)
- [工作原理](#工作原理)
- [协议摘要](#协议摘要)
- [安全与隐私](#安全与隐私)
- [兼容性](#兼容性)
- [已知限制](#已知限制)
- [构建与测试](#构建与测试)
- [目录结构](#目录结构)
- [剩余工作](#剩余工作)
- [责任说明](#责任说明)
- [许可](#许可)
- [致谢](#致谢)

## 简介

华为分享在 Windows 上的官方形态是「华为电脑管家」里的一个功能：必须安装整套管家、登录华为账号，并且分享窗口只在一段时间内保持可见。本项目用 .NET + WPF 独立实现了这套协议，让电脑不装电脑管家也能和华为手机、平板双向收发文件。

**它是什么**

- 一套完整的协议实现：UDP CoAP 设备发现、BLE 辅助发现、RSA + AES-GCM 会话认证、预览通道、nStackX DFile 文件通道。
- 一个常驻托盘的桌面程序：雷达式设备列表、待发送区、接收确认弹窗、传输进度与历史、设置页。
- 一条命令行工具：发现、发送、常驻接收、BLE 与 Wi-Fi Direct 测试、本机回环压测。

**它不是什么**

- 不是官方产品，也不冒充官方电脑管家。
- 不伪造华为云账号设备证书，不绕过 HiChain 同账号认证。
- 不登录、不上传、不经过任何云端；全部流量只在局域网内。

## 功能特性

### 发现与连接

| 能力 | 说明 |
| --- | --- |
| 局域网发现 | UDP 5684，CoAP-like 头 + Option 11 `device_discover` + JSON；按每块网卡定向广播并叠加 `255.255.255.255`，周期 900 ms |
| 应答节奏 | 收到查询立即单播应答（按源 IP 限流 2 s）；无设备时 1.5 s 轮询，有设备时降到 10 s；90 s 无响应淘汰 |
| 多网卡 | 枚举全部 IPv4 网卡并按「直连 > USB > 以太网 > Wi-Fi > 虚拟」评分，网卡变化时自动重建发送 socket |
| BLE 辅助发现 | `FE35` 服务数据广播（AdvA / AdvB / AdvC）+ 厂商段 `0x027D`；GATT `FE35` 服务（`2A00` 读写、`2A01` 通知）；SoftBus `11C8B310`（`2B00`/`2B01`）默认不发布，以免触发 HiChain 账号认证 |
| 持久身份 | RSA-2048 密钥对保存在本机，手机记住电脑后不必每次重新配对 |
| 单实例 | 互斥量 + 命名管道：右键「发送到华为分享」时把参数转发给已在运行的实例 |

### 传输

| 能力 | 说明 |
| --- | --- |
| 双向 | 电脑 → 手机、手机 → 电脑 |
| 多文件与文件夹 | 递归收集，目录深度 ≤ 32，单次 ≤ 4096 个文件；超过 100 个文件按 100 个一批拆分事务 |
| 同名避让 | 接收端生成 `name (i).ext`（序号 < 10000，超出则用 GUID），**绝不覆盖**已有文件 |
| 三通道分离 | 控制、预览、文件各自独立 TCP，大文件不会阻塞握手 |
| 分块传输 | DFile 单块 ≤ 65485 字节，单帧 ≤ 65535 字节 |
| 落盘安全 | 先写 `xxx.huaweishare.part`，校验字节数后原子改名；路径净化（丢弃 `..`、非法字符转 `_`、保留设备名加前缀、截断 120 字符） |
| 性能 | 256 KB 批量写、1 MB 文件缓冲、`NoDelay`、4 MB socket 缓冲、TCP keepalive |
| 进度同步 | 接收端每秒通过字节通道回 `dfileRecvPercent#xx`，手机端进度条同步 |

### 接收与设置

- **接收确认弹窗**：「保存」「另存为…」「取消」三个按钮，30 秒不操作自动取消；超时按拒绝处理。
- **默认接收目录**：`%USERPROFILE%\Downloads\华为分享`，可在设置里修改。
- **自动保存**：默认关闭。开启后任何设备发来的文件直接落盘，不再询问（注意：该开关不区分设备是否可信）。
- **其他设置项**：显示名称（手机端看到的电脑名）、开机自启动、蓝牙辅助发现、防火墙规则修复、诊断日志入口。

### 界面与系统集成

- **WPF 浅色界面**：首页（雷达式「附近设备」+ 待发送区，支持拖入）、传输（实时进度与历史记录）、设置、关于，共四页。
- **托盘常驻**：7 项菜单与气泡通知；关闭主窗口只是收进托盘，后台继续广播与接收。
- **资源管理器右键**：经典动词（文件、文件夹、空白处各一条「发送到华为分享」）+「发送到」子菜单快捷方式，Windows 11 紧凑菜单也能直接用。
- **开机自启**：写入 `HKCU\...\Run`，以 `--minimized` 静默进入托盘。
- **安装程序**：Inno Setup 6 打包，默认安装到 `C:\Program Files\HuaweiShare`，自动写入防火墙规则（程序级入/出站 + TCP/UDP 5684）；卸载时清理规则与右键菜单，不删除已接收的文件。
- **命令行**：`identity` / `official` / `discover` / `send` / `serve` / `ble` / `direct` / `loopback`。

## 快速开始

1. 手机与电脑连同一个 Wi-Fi。
2. 手机打开「华为分享」，可见性设为「所有人可见」，保持亮屏并停留在分享页。
3. 电脑托盘出现图标后，在主界面「附近设备」里看到手机即可双向传输。

## 安装

安装包体积约 79 MB，**不随仓库分发**，请从 [Releases](https://github.com/zhubowen-bot/huawei-share-windows/releases) 页面下载 `HuaweiShare-Setup-1.0.0.exe`。若暂无发布版本，可按[构建与测试](#构建与测试)自行生成。

安装向导会请求管理员权限，用于写入防火墙规则和右键菜单。可选任务：创建桌面快捷方式、开机自动启动、添加资源管理器右键「发送到华为分享」。

系统要求：Windows 10 1809（10.0.17763）及以上，x64。程序本体以普通用户权限运行，只有修复防火墙规则时才会提权。

## 使用方法

完整说明见 [docs/使用说明.md](docs/使用说明.md)。

### 电脑 → 手机

- 把文件或文件夹拖入窗口，或点「添加文件 / 添加文件夹」，先放进「待发送」区。
- 在设备列表里点目标手机右侧的「发送」。
- 待发送区为空时点「发送」，会先弹出文件选择框。
- 资源管理器右键「发送到华为分享」等价于把选中项加入待发送区。

### 手机 → 电脑

在手机分享面板选择电脑名称，电脑弹出接收确认：「保存」到默认目录、「另存为…」为本次单独选位置、「取消」拒绝。30 秒不操作自动取消。

### 命令行

```powershell
LumiShare.Cli identity              # 本机身份、指纹、网卡评分
LumiShare.Cli discover --seconds 10 # 扫描附近华为设备
LumiShare.Cli send --to 192.168.3.3 D:\photos   # 发送文件或文件夹
LumiShare.Cli serve --dest D:\recv   # 常驻接收；加 --auto 免确认
LumiShare.Cli loopback --mb 64       # 本机收发回环并比对字节
```

`send` 不带端口时先发现 8 秒以取得对端端口；`official` 只读本机电脑管家的配对记录，用于诊断。

## 工作原理

```mermaid
flowchart LR
    subgraph PC["Windows 电脑"]
        UI["WPF 界面<br/>首页 / 传输 / 设置 / 关于"]
        TRAY["托盘常驻"]
        CLI["LumiShare.Cli"]
        CORE["LumiShare.Core<br/>发现 · 会话 · 传输"]
        PLAT["LumiShare.Platform<br/>BLE · Wi-Fi Direct"]
    end
    subgraph PHONE["华为手机 / 平板"]
        ISHARE["华为分享<br/>ohos.InterConnection.iShare"]
    end
    UI --> CORE
    TRAY --> CORE
    CLI --> CORE
    CORE --> PLAT
    CORE <-->|"UDP 5684 发现<br/>TCP 5684 控制"| ISHARE
    CORE <-->|"临时端口<br/>预览通道 / DFile 文件通道"| ISHARE
    PLAT <-->|"BLE FE35 与厂商段 0x027D<br/>GATT 2A00 · 2A01"| ISHARE
```

协议层不绑定某一种物理链路，所有链路最终都收敛成「一个可达的 IPv4 地址 + 一个 TCP 端口」：

| 链路 | 实现 | 用途 |
| --- | --- | --- |
| Wi-Fi 局域网 | UDP 广播/单播 + TCP | 默认，性能最好 |
| 以太网 | 同上 | 台式机 |
| USB 共享网络 | 手机 tethering 产生的新网卡，自动枚举 | 没有 Wi-Fi 时 |
| 手机移动热点 | 电脑加入热点 | 没有路由器时 |
| Wi-Fi Direct | `WiFiDirectAdvertisementPublisher` 自治 GO | 路由器 AP 隔离 |
| Windows 移动热点 | `NetworkOperatorTetheringManager` | Wi-Fi Direct 不可用时回退 |
| BLE | `BluetoothLEAdvertisementPublisher` + GATT Server | 发现、唤醒、端点交换 |

一次手机 → 电脑的接收流程：

```mermaid
sequenceDiagram
    autonumber
    participant P as 华为手机
    participant D as 发现服务 UDP 5684
    participant R as 接收端 TCP 5684
    participant U as 接收确认弹窗
    P->>D: CoAP device_discover 广播
    D-->>P: 单播应答 设备名 端口 指纹
    P->>R: module 8 开场 CODE 4
    R-->>P: module 8 ACK
    P->>R: module 9 公钥与挑战 RSA-OAEP
    R-->>P: AES-256-GCM 应答 会话密钥
    P->>R: Offer 文件数与总大小
    R->>U: 弹出确认 30 秒倒计时
    U-->>R: 保存 / 另存为 / 取消
    R-->>P: user_confirm 或 user_reject
    P->>R: P2P 协商 预览与文件通道端口
    P->>R: DFile SETTINGS 与清单 LIST
    P->>R: DATA 分块 每块不超过 65485 字节
    R-->>P: DONE 与 DONE_ACK
```

## 协议摘要

完整细节见 [docs/架构与协议.md](docs/架构与协议.md)。

### 端口

| 端口 | 协议 | 职责 |
| --- | --- | --- |
| 5684 | UDP | CoAP-like 设备发现（广播 + 单播应答） |
| 5684 | TCP | 控制通道与手机发起的接收会话；被占用时自动回退随机端口 |
| 临时端口 | TCP | 预览通道与文件通道，端口经 P2P JSON 协商 |

### 帧格式

外层 24 字节小端头：

```
magic 0xBABEFACE | module u32 | seq u64 | flags u32 | len u32 | payload
```

| module | 用途 |
| --- | --- |
| 8 | 开场与认证（`CODE:4`，`PKG_NAME` 为 `ohos.InterConnection.iShare`） |
| 9 | 加密信封与控制帧（能力、公钥、挑战、Offer） |
| 21 | 通道帧（META、P2P 请求、文件通道请求） |
| 1 | HiChain 账号帧（只识别并记录，不参与认证） |

文件通道为 8 字节头的 DFile 帧：

```
kind u8 | flags u8 | session u16 BE | transaction u16 BE | size u16 BE
```

`kind`：1 LIST、2 ACK/REQ、4 DATA、6 DONE、7 DONE_ACK、8 SETTINGS、9 RST、11 CONGEST、13 BACKPRESSURE。

### 身份与加密

- **身份**：RSA-2048（SPKI DER）。身份 ID = `HMAC-SHA256(pubDER[0:16], pubDER)[0:6]` 的 12 位大写十六进制；指纹 = `SHA-256(SPKI)`；`nodeId` 为 64 位小写十六进制，其前缀是协议中观察到的 20 字节常量，只影响不透明 ID，不参与认证。
- **密钥协商**：挑战帧 = `nonce16 + tempKey32`，用对端 RSA-OAEP（SHA-256；`secure_version & 1` 时 MGF1 用 SHA-1）加密；应答 = `AES-256-GCM(tempKey, nonce, sessionKey32)`，会话密钥由对方新生成。
- **信封加密**：GCM nonce 16 字节（BouncyCastle 实现）；通道帧、字节帧与 DFile 使用 12 字节 nonce。
- **文件通道**：AES-128-GCM（key = `fileKey[0:16]`）或 ChaCha20-Poly1305（key = `fileKey[0:32]`），AAD 为 64 个 `A`，按能力位 1/2/4 协商。
- **本地信任**：按对端 RSA 公钥指纹（而非可伪造的名称或 IP）记录在 `trusted.json`。

## 安全与隐私

**不联网、不上传**：对 `src/**/*.cs` 全量检索 `HttpClient`、`WebClient`、`WebRequest`、外部 `http(s)://` 地址与任何遥测/统计调用，**命中数为零**；代码中唯一的 `Uri` 是本地 `pack://` 资源。所有 socket 只在局域网内工作——接收端丢弃非私有 IPv4 来源，发送端校验对端给出的 P2P 地址必须属于私有网段。程序启动的外部进程只有 `netsh`（防火墙修复）和 `explorer.exe`（打开接收目录）。

**数据全部留在本机**，位于 `%LOCALAPPDATA%\HuaweiShare\`：

| 文件 | 内容 | 保护方式 |
| --- | --- | --- |
| `identity.pem` | RSA-2048 私钥 | **明文 PEM**，仅靠文件 ACL 限制到当前用户，未使用 DPAPI |
| `trusted.json` | 已信任设备的指纹、名称、IP、时间 | 明文 JSON |
| `settings.json` | 显示名称、接收目录、开关项 | 明文 JSON |
| `history.json` | 传输历史，最多保留 500 条 | 明文 JSON |
| `logs\huaweishare-yyyyMMdd.log` | 诊断日志 | 明文文本；开启 BLE 扫描时会把收到的广播原始字节写入日志 |

请据此自行保护该目录：能读取当前用户文件的程序也能读到身份私钥。删除 `identity.pem` 会让手机把电脑当成一台新设备。

**明确不做的事**：不伪造华为云账号设备证书，不绕过 HiChain 同账号认证，不冒充官方电脑管家。手机侧若走「同账号免确认」，需要华为服务器签发的设备证书，第三方无法完成；本实现改用本机 RSA 身份加首次手动确认来达到等价的日常体验。

**关于官方配对信息**：命令行 `official` 子命令只读取 `HKCU\Software\Huawei\PCManager\HiShare` 下已存在的配对记录（手机名、设备号、蓝牙名、机型、接收路径、账号昵称，以及是否存在官方密钥），**不解密** DPAPI 保护的私钥，也不涉及任何证书签发；图形界面不使用这段代码。

## 兼容性

已实测的环境与结论：

| 项目 | 状态 |
| --- | --- |
| 电脑 → 手机（真机） | 已跑通：nova 14 Ultra，HarmonyOS，「所有人可见」模式 |
| 手机 → 电脑（真机） | 握手、接受、DFile SETTINGS 均已到达；同账号 HiChain 认证受华为证书限制，需手机端走标准 iShare 会话 |
| BLE 广播与 GATT | 在 Intel AX210 上启动成功 |
| Wi-Fi Direct | Windows 自治 GO 启动成功，可生成 SSID 与 PSK |
| 本机回环 | 自动化测试覆盖完整发送 → 接收链路并逐字节比对 |

未覆盖：全部 HarmonyOS / EMUI 版本、全部 Wi-Fi 与蓝牙芯片、iPhone / iPad、数小时大文件压测。

## 已知限制

- **不支持断点续传**。华为分享协议本身不提供；序号必须连续，中断后重新发送会生成新文件，不覆盖原文件。传输中断时 `.huaweishare.part` 残留，当前没有自动清理。
- **跨网络未打通**。手机与电脑不在同一 Wi-Fi 时无法发现；BLE 侧已定位卡点（需要管理员权限与 `SeLoadDriverPrivilege` 才能发 Intel 厂商 HCI 命令），详见 [docs/跨网BLE.md](docs/跨网BLE.md)。
- **Wi-Fi Direct 只做了本机侧**。能起自治 GO 或回退到 Windows 移动热点（SSID `HUAWEI-Share-XXXX` + 12 位随机密码 + 二维码），但尚未实现与手机交换 GOInfo，广播中的 SSID/PSK 字段恒为空。
- **多文件通道未实现**。设置项 `FileChannels` 存在但未被读取，文件通道恒为 1 条 TCP 连接。
- **信任不会自动接收**。`trusted.json` 会记录设备指纹与名称（用于解析设备名），但自动接受当前被硬编码关闭，每次接收仍会弹窗，除非打开「自动保存」；界面也不展示信任设备列表。
- **仅浅色主题**。`Theme`、`Language`、`MinimizeToTray`、`AlwaysDiscoverable`、`PreferDirectLink`、`EnableDirectLink` 等设置项已定义但从未被读取。
- **实验性 Shell 扩展已搁置**。`src/LumiShare.ShellExt` 不在解决方案中，请勿注册或安装：其 `GetState` 的 `fOkToBeSlow` 若按默认 2 字节布尔编组会错位原生调用方栈，导致资源管理器在探测该动词时崩溃。正式的右键入口是经典动词 +「发送到」快捷方式。
- **文档可能滞后于代码**。例如 `docs/架构与协议.md` 写的临时文件后缀是 `.华为分享.part`，代码实际为 `.huaweishare.part`；文档描述的 `retAuthInfo` 拒绝帧与多通道开关在当前代码中都不存在。以源码为准。

## 构建与测试

需要 .NET 10 SDK（`LumiShare.App`、`LumiShare.Platform`、`LumiShare.Cli` 目标 `net10.0-windows10.0.26100.0`；`LumiShare.Core` 与测试项目为 `net8.0`）。

```powershell
dotnet build LumiShare.sln
dotnet test tests/LumiShare.Tests
dotnet publish src/LumiShare.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/publish
```

安装包用 Inno Setup 6 编译：

```powershell
ISCC.exe installer\LumiShare.iss
```

依赖：`BouncyCastle.Cryptography` 2.7.0、`Microsoft.Win32.Registry` 5.0.0；测试使用 xunit 2.5.3、`Microsoft.NET.Test.Sdk` 17.8.0、coverlet 6.0.0。

**测试覆盖**：`LoopbackTests` 走完整的 `ShareSender` → `ShareReceiver` 链路（127.0.0.1），覆盖 5 MB + 123 字节的大文件、空文件、嵌套文件夹 `相册/子目录/photo.jpg`，并断言字节一致；`SendCommandLineTests` 覆盖命令行引号规则。测试项目只引用 `LumiShare.Core`，不覆盖 Platform、App 与 Cli。

## 目录结构

```
src/
  LumiShare.Core/        协议与传输核心（net8.0）
    Network/             CoAP 发现、网卡枚举与评分
    Protocol/            帧编解码、RSA / AES-GCM / ChaCha20
    Transfer/            会话握手、发送、接收、TCP 通道
    Configuration/       设置、信任、传输历史、官方配对只读
  LumiShare.Platform/    BLE 广播与 GATT、Wi-Fi Direct / 移动热点
  LumiShare.App/         WPF 界面、托盘、开机自启、接收弹窗
  LumiShare.Cli/         命令行工具
  LumiShare.ShellExt/    已搁置的实验代码（不在解决方案中）
tests/LumiShare.Tests/   回环与命令行测试
installer/LumiShare.iss  Inno Setup 安装脚本
docs/                    使用说明、架构与协议、跨网 BLE 逆向笔记
assets/icons/phosphor/   界面图标
assets/official/         华为分享官方图标资源（见该目录 NOTICE.md）
```

## 剩余工作

以下来自 [docs/跨网BLE.md](docs/跨网BLE.md) 记录的实现顺序，属于已定位卡点后的计划，尚未完成：

1. 以管理员权限发送 Intel 厂商 HCI 命令（opcode `0xFD54`），按官方形态同时发布三组广播：实例 0 为 AdvA + 扫描响应 AdvB，实例 1 为 AdvC，实例 2 为 SoftBus UniBle。
2. 解析手机点选后的 P2PRequest / Reverse 广播与 P2PLink 广播（加密参数已确认：nonce 长度 6、同一根密钥与 IV 规则）。
3. 实现 GOInfo 交换：起 Wi-Fi Direct GO 后把 SSID / PSK / MAC / 信道发给手机。
4. 在直连网卡上复用现有的发现与传输（`DiscoveryService` 已枚举全部网卡）。

## 责任说明

**性质**。本项目是第三方互操作性实现，与华为公司及其关联公司没有隶属、赞助、授权或合作关系，不是官方产品，也不提供任何官方支持。

**商标**。「华为分享」「HarmonyOS」「华为」以及相关标识是其各自权利人的商标与名称，在本项目中仅用于说明兼容对象，不表示任何背书。

**官方素材的使用限制**。`assets/official/` 与 `src/LumiShare.App/Assets/` 中的图标是华为分享的官方图标资源（其中 `src/LumiShare.App/Assets/HuaweiShare.png` 与官方 `xxxhdpi/Application Icons.png` 字节完全相同）。这些文件**仅供研究学习与互操作开发参考，禁止再分发、禁止商用、禁止用于冒充官方产品**；仓库根目录的 MIT 许可**不适用于**这些文件。详见 [assets/official/NOTICE.md](assets/official/NOTICE.md)。

**协议与逆向**。协议细节来自公开资料、真机抓包，以及对官方客户端的静态分析；本仓库不包含任何官方二进制或反编译产物。不同司法辖区对互操作实现与逆向分析的法律规定不同，是否可以使用本项目由使用者自行评估并承担相应责任。

**数据与风险**。程序不联网、不上传，但身份私钥以明文保存在本机，日志会记录诊断信息（含 BLE 广播原始字节）。传输中断、文件损坏、数据丢失的风险由使用者自行承担，重要文件请自行备份。

**无担保**。本项目按「现状」提供，不附带任何明示或暗示的担保，包括但不限于适销性、特定用途适用性与非侵权的担保。详见 [LICENSE](LICENSE)。

**使用边界**。不得将本项目用于冒充官方客户端、绕过设备认证、规避服务条款或任何违法用途。使用者需自行遵守所在地区的法律法规以及相关服务提供方的条款。

## 许可

本项目源码以 [MIT 许可](LICENSE) 发布，Copyright (c) 2026 Guncat。官方图标资源除外，见[责任说明](#责任说明)。

## 致谢

- [BouncyCastle.Cryptography](https://www.bouncycastle.org/) —— RSA-OAEP、AES-GCM、ChaCha20-Poly1305 实现。
- [Phosphor Icons](https://phosphoricons.com/) —— 界面图标（`assets/icons/phosphor/`）。
- 协议研究过程中参考了以下公开项目公开的协议事实与抓包结论：[anDrop](https://github.com/TakeruF/androp)（GPL-3.0）、[CatShare](https://github.com/kmod-midori/CatShare)（MIT）、[HiShare](https://github.com/SoulLinkIly/HiShare)（PolyForm Noncommercial）。这些项目的许可各自独立，本仓库不包含其源码。
