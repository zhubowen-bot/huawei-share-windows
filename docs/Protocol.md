# 华为分享 架构与协议

## 1. 目标与边界

华为分享 是一个独立的 Windows 端华为分享互操作实现。目标不是调用官方电脑管家，而是自己完成：

1. 发现电脑/手机
2. 建立可信会话（RSA-2048 + AES-GCM）
3. 协商预览通道与文件通道
4. 用 nStackX DFile 语义传文件
5. 在多种 IP 链路上运行（Wi-Fi/以太网/USB 共享/热点/Wi-Fi Direct）
6. 在 UI 层提供托盘常驻、右键菜单、安装程序

明确不做：伪造华为云账号设备证书、绕过 HiChain 同账号认证、冒充官方电脑管家。

## 2. 对官方电脑管家的逆向观察

分析对象为 `C:\Program Files\Huawei\PCManager`（版本 14.0.7.310）中的：

| 组件 | 观察到的职责 |
| --- | --- |
| `HiConnectivityService.exe` | BLE HCI 广播（Intel/Qualcomm/Realtek 厂商扩展）、WinRT GATT Client/Server、Wi-Fi Direct、SoftAP、GO/SAP 信道选择、共享链路计数 |
| `Nearby.dll` | Nearby 广播/GATT（FE35、2A00/2A01）、P2P 协商、账号信息变化、蓝牙名字/昵称 |
| `SoftBus.dll` | DSoftBus 组网、`SoftBus::AuthManager`、`TrustAuthCommon`、UniBle 广播、HiChain 代理、频道/会话 |
| `HichainProxy.dll` | 设备认证组、`ProcessHichainAuthData`、`AuthDevice`、信任设备数据库（`C:/ProgramData/Hichain/hcgroup.dat`） |
| `nstackx_dfile.dll` | DFile 多通道、设置帧、清单、DATA/ACK/DONE、拥塞/背压 |
| `hw_particle` / `HwTransferStation.exe` | SuperHub/拖拽 UI，不是协议核心 |
| `HwShareMenu9.DLL` | 资源管理器右键菜单 COM 扩展 |

静态字符串与注册表确认了：

- 发现：CoAP `/device_discover`、UDP 5684
- BLE：`FE35` 服务 + 厂商 ID `0x027D`；SoftBus 服务 `11C8B310-80E4-4276-AFC0-F81590B2177F`，特征 `2B00/2B01`
- 认证：`AUTH_START_STATE`、`TECmd`、`TEData`、`TEDeviceId`、`accountHash`、`retAuthInfo`、`IS_NEED_PACK_CERT`
- 官方身份：`HKCU\Software\Huawei\PCManager\HiShare` 下的 `HwShareRSAPublicKey/PrivateKey`，DPAPI 保护；本机因 master key 缺失无法解密（说明该记录来自另一台/另一用户配置）
- 官方配对记录：`PairPhone2\SendToPhoneDevName`、`SendPhoneDeviceId`
- 传输：`nstackx_dfile.dll` 的 SETTINGS、LIST/REQ/DATA/DONE、多通道 `DFileClientMp`、`DFileSocketRecvMP`
- 官方网络栈支持 Wi-Fi Direct 与 SoftAP：`WiFiDirectAdvertisementPublisher`、`WiFiDirectConnectionListener`、`WlanOpenHandle`、GO/SAP 信道选择、5G/2.4G 共存

### 2.1 手机侧的同账号认证

真机（nova 14 Ultra / HarmonyOS）在“所有人可见”下，向本机 TCP 端口发送：

```json
{"AUTH_START_STATE":1,"AuthModule":0,"TECmd":"getAuthInfo",
 "TEData":"...","TEDeviceId":"...","accountHash":"...",
 "IS_NEED_PACK_CERT":true,"authVersion":3,"exchangeIdType":0,...}
```

这是 HiChain 的**账号相关 AsyAuth** 流程。它要求 PC 返回华为服务器签发的 P-256 设备令牌/证书链，并用华为根信任校验。第三方没有该证书，无法完成。华为分享 的处理：

- 记录并识别该帧
- 回复明确的 `retAuthInfo` 拒绝（`third_party_no_account_cert`）
- 继续等待同一连接上的标准 iShare 开场（`CODE:4`）

在手机端使用“所有人可见”并完成一次电脑→手机发送后，手机会把本机当成普通互操作设备，走标准 iShare 会话。若手机缓存了官方电脑管家的旧身份，可能持续重试认证；此时在手机取消发送、关闭再打开华为分享，并选择新的电脑名即可。

## 3. 传输矩阵

华为分享 的协议层不绑定某一种物理链路。所有链路最终都变成一个可达的 IPv4 地址 + TCP 端口：

| 链路 | 实现 | 用途 |
| --- | --- | --- |
| Wi-Fi LAN | UDP 广播/单播 + TCP | 默认，性能最好 |
| 以太网 | 同上 | 台式机 |
| USB 共享网络 | 手机 USB tethering 产生的新网卡，自动枚举 | 无 Wi-Fi 时 |
| 移动热点 | 手机开热点，电脑加入 | 无路由器时 |
| Wi-Fi Direct | `WiFiDirectAdvertisementPublisher` 自治 GO | 路由器 AP 隔离/无路由器 |
| Windows 移动热点 | `NetworkOperatorTetheringManager` | Wi-Fi Direct 不可用时 |
| BLE | `BluetoothLEAdvertisementPublisher` + GATT Server | 发现、唤醒、端点交换 |

发现服务会枚举所有可用 IPv4 网卡，按“直连 > USB > 以太网 > Wi-Fi > 虚拟”评分，向每个子网定向广播，并在网卡变化时自动重建发送 socket。

## 4. 发现协议

### 4.1 UDP CoAP

- 端口：UDP 5684
- 广播：每个网卡的定向广播 + `255.255.255.255`
- 消息：CoAP-like 头 + Option 11 `device_discover` + `0xFF` + JSON
- 查询模式：`0x50 0x02` + message id + Option 3 (local IP) + Option 11
- 应答模式：`0x42 0x02` + token + Option 11 + Option 12 (content-format 50) + JSON
- JSON 字段：`deviceId`（内部是 `{"UDID":"..."}` 字符串）、`devicename`、`type=12`、`mode`、`deviceHash`、`serviceData="port:<tcpPort>,"`、`extendServiceData`、`wlanIp`、`capabilityBitmap:[455]`、`bType:5`、`seqNo`
- `capabilityBitmap & 256` 表示“愿意接收”
- 收到 CON 消息回 `0x60 0x00 + messageId`
- 广播周期 900ms；无设备时 1.5s 发一次 `coapUri` 查询，有设备时 10s
- 单播应答按源 IP 限流 2s

### 4.2 BLE

- 广播：`FE35` service data（`0x35 0xFE` + 版本/类型/端口/身份摘要）+ manufacturer `0x027D`
- GATT：`FE35` 服务，`2A00` 读写、`2A01` 通知；SoftBus 服务 `11C8B310` 的 `2B00/2B01` 保留但默认不发布（避免触发 HiChain 账号认证）
- GATT 读返回 JSON：`{v,name,id,ip,port,type,ssid,psk,fp}`，可用于本实现之间的端点交换
- BLE 广播使用 legacy 预算，控制在 31 字节内；不支持扩展广播的网卡也不会报错

## 5. 会话协议

### 5.1 帧

外层 24 字节小端：

```
magic 0xBABEFACE | module u32 | seq u64 | flags u32 | len u32 | payload
```

module 8：开场/认证；module 9：信封/加密控制；module 21：通道帧；module 1：HiChain 账号帧。

### 5.2 开场

```json
{"CODE":4,"DEVICE_ID":"<12 hex>","PEER_NETWORK_ID":"<12 hex>",
 "PKG_NAME":"ohos.InterConnection.iShare",
 "SRC_BUS_NAME":"IShareEcologyAuthSession",
 "DST_BUS_NAME":"IShareEcologyAuthSession",
 "REQ_ID":"0","API_VERSION":2,"MTU_SIZE":39968,"ROUTE_TYPE":2}
```

对方回 `module 8 flags 1` 的 ACK，`ROUTE_TYPE` 0=Harmony，2=Apple/平板。

### 5.3 身份

RSA-2048，SPKI DER。身份 ID：

```
HMAC-SHA256(pubDER[0:16], pubDER)[0:6]  → 12 位大写十六进制
deviceHash = 同摘要 [0:8] → 16 ASCII 字节
nodeId = HMAC-SHA256(pubDER[0:16], "anDrop META_NODE_ID\0" + pubDER) → 64 位小写十六进制
```

`nodeId` 前缀是协议观察到的 20 字节常量，只影响不透明 ID，不参与认证。

### 5.4 能力/公钥/挑战

- 能力帧：module 9，信封 header `81 E5 80 80`（1,101,0,0），TLV2 内放 `1:"1"`, `2:"1.0.0"`, `3:"10.0"`, `4:"AMD64"`（Harmony）；Apple 形态为 `1:""`, `5:"TRUE"`, `6:"ENABLE"`
- 公钥帧：TLV6{TLV1: pubDER}
- 挑战帧：信封 mode 3，TLV6{TLV3: nonce16 + tempKey32}，用对方 RSA-OAEP(SHA-256, MGF1-SHA256) 加密；若 `secure_version & 1` 则 MGF1-SHA1
- 对方回 TLV6{TLV4: AES-256-GCM(tempKey, nonce, sessionKey32)}；会话密钥是对方新生成的 32 字节
- 信封 GCM 使用 **16 字节 nonce**（BouncyCastle 实现）；文件通道 GCM 使用 12 字节 nonce

### 5.5 Offer

TLV7 字段：

```
1 sendType  2 displayName  3 count  4 total  5 folders
6 count    7 extension histogram  16 appleFlag
```

纯图片/视频 sendType=0，文档=3，文件夹=4。

### 5.6 接受后的辅助握手

- 加密控制帧 TLV4：网络信息（回复 TLV5）
- 加密控制帧 TLV10：逻辑地址
- 通道帧 `0xFFFF0002 sub5`：META_INFO，JSON `{DEVICE_NAME,DEVICE_TYPE_ID,META_NODE_ID,FLAG}`
- 通道帧 `0xFFFF0008 sub5`：`META_DEVICE_INFO_ACK\0`
- 通道帧 `0xFFFF0004 sub16 flags0`：P2P 请求 `{"CODE":3,"P2P_IP":...,"P2P_PORT":...,"PROTOCOL_TYPE":4}`；对方回 flags1 的端口
- 通道帧 `0xFFFF0004 sub17 flags0`：文件通道请求（CODE 1538，含 base64 SESSION_KEY）；对方回 flags1 的 `MY_IP/P2P_PORT`

META 的 seq 必须镜像对方的 META_INFO seq；P2P 请求应在收到 META_ACK 后发送。华为分享 同时保留 1.5s 兜底。

### 5.7 预览通道

字节通道独立 TCP，帧：

```
magic 0xBABEFACE | seq u32 | reserved u32 | size u32 | nonce12 | AES-256-GCM(byteKey, plain)
```

plain 是一个 mode 2 信封，用 sessionKey 加密，内容 TLV8{11: 文件名 `|` 列表, 12: 缩略图, 13: 时间 JSON}。接收方回控制命令 `previewOK`。

### 5.8 文件通道（DFile）

8 字节头：

```
kind u8 | flags u8 | session u16 BE | transaction u16 BE | size u16 BE
```

kind：1 LIST、2 ACK/REQ、4 DATA、6 DONE、7 DONE_ACK、8 SETTINGS、9 RST、11 CONGEST、13 BACKPRESSURE。

- SETTINGS：发送端 100/103 字节，接收端 100 字节
- 控制块：`stamp8 + packet`，AES-128-GCM（key = fileKey[0:16]，AAD 64 个 `A`），尾部 12 字节 nonce
- 清单：count u16 + `[id u16][size u64][nameLen u16][name]`
- 数据：`fileId u16 + seq u32`（明文）+ 加密的 `fileId+seq+trans+content` + nonce12；chunk 最大 65485，帧最大 65535
- 接收方收到清单后回 kind2（携带 IDs，等同请求），发送方逐文件发送；接收方回 kind6 DONE，发送方回 kind7 ACK
- 空文件在清单阶段创建
- >100 文件按 100 个一批，transaction 递增

## 6. 多通道与性能

- 控制、预览、文件各自独立 TCP，避免大文件阻塞握手
- 文件写入 256KB 批量、1MB FileStream 缓冲、`SequentialScan`
- socket `NoDelay`、4MB 收发缓冲、TCP keepalive
- 接收端每 1s 通过字节通道回 `dfileRecvPercent#xx`，手机进度条同步
- 发现 900ms 周期、立即单播应答、网卡变化自动重扫
- 文件通道支持多连接架构；默认单文件通道以最大化手机兼容性，可在设置中开启 2 路

## 7. 可靠性

- 连接前失败自动重试 2 次（2s/4s）
- 已发字节后不重试，避免手机端重复文件
- 接收文件先写 `.华为分享.part`，校验长度/序号后原子改名
- 发送端 30s 写超时、接收端 25s 空闲判定、90s 数据通道兜底
- 会话结束保留 800ms 给 DONE_ACK 突发，避免 ConnectionReset
- 单实例互斥 + 托盘常驻；网卡/VPN/虚拟网卡自动过滤或降权
- 防火墙程序级规则覆盖所有端口，安装程序与一键修复都会写入

## 8. 与 HiShare 的差异

本项目以公开协议事实和真机抓包为参考，但没有复制其代码。差异：

- 传输抽象层：多网卡评分、BLE、Wi-Fi Direct/SoftAP，而不是单一路径
- 账号认证帧显式识别与拒绝，便于诊断
- WPF 液态玻璃 UI、托盘、右键菜单、安装程序
- 本地信任按公钥指纹，自动接收可配置
- 读写分离通道、取消/进度/历史/诊断日志

## 9. 证据与限制

- 真机 PC→手机：已跑通（nova 14 Ultra，HarmonyOS，Everyone 模式）
- 真机 手机→PC：握手/接受/DFile SETTINGS 已到达；同账号 HiChain 认证受华为证书限制，需要手机端走标准 iShare 会话
- BLE：FE35 广播/GATT 在 Intel AX210 上启动成功
- Wi-Fi Direct：Windows 自治 GO 启动成功（SSID/PSK 可生成）
- 未覆盖：所有 HarmonyOS 版本、所有 Wi-Fi 芯片、iPhone/iPad、数小时大文件压测、断点续传
