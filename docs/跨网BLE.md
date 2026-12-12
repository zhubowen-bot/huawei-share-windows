# 跨网 BLE 发现/直连：逆向结论与剩余工作

更新：2026-12-11。局域网（同 Wi-Fi）收发完整可用；跨网（手机与电脑不同 Wi-Fi、BLE 可达）尚未打通，卡点已定位，见第 4 节。

## 1. 已验证的协议事实（全部有实测字节证据）

### 1.1 动态 AES 与摘要（已逐字节验证）

- `DoDynamicAesEnc`（Nearby.dll 导出）和 `IotAuth::P2PAESEncrypt/Decrypt`、`AESEncryptCFBForLink` 完全逆向，并用官方 DLL 原函数调用做了对照（探针记录见 `dist/ghidra-batch*.txt`）。
- 根密钥：`root[i] = b1[(i+14)%16] ^ b2[(i+11)%16] ^ b3[i]`，其中
  - b1 = hex 解码 `02722AA7E390FB1E68995638F41D5AD7`
  - b2 = hex 解码 `57F6B9D905EF238BA31438BEAD22A248`
  - b3 = `table3.key` 的 Auth3（64 hex 字符）先 hex 解码为 32 原始字节，再按 ASCII hex 再次解码的 16 字节
- 加密：`hmac = HMAC-SHA256(root, nonce[0:nonceLen])`，`key = hmac[0:16]`，`iv = hmac[16:32]`，AES-128-CFB128。
- 设备摘要：nonce = base64 解码全局串 `P8lNNVJgEOyTILz+AHoeVQ==`（16 字节，nonceLen=16），明文 = BT MAC 显示顺序 6 字节。
- P2PLink 的 DataA/DataB 用同一套加密，nonceLen=6（随机数，密文旁带 nonce）。

本机验证：MAC `EC:ED:04:93:C7:8F` → 摘要 `7AC315CC8FB5`，与官方电脑管家空口广播逐字节一致，也与直接调用官方 DLL 的输出一致。

### 1.2 Nearby 发现广播格式（空口抓包）

- AdvA：厂商数据 `0x027D`，11 字节头 `[0E 50 F8][senderType=0][senderBID=0][receiverType=1][receiverBID=1][00 01]` + 可选 TLV1（账号哈希 7 字节）+ TLV0（deviceId 6 字节加密 MAC）。TLV 编码：`(tag<<5)|(len&0x1F)` 后跟值。
- AdvB：FE35 服务数据，`[0F]` + TLV2 nickName + TLV3 btName。
- AdvC：FE35 服务数据，`[1E]` + TLV7（`HMAC-SHA256(pubDER[0:16], pubDER)[0:20]`）。
- 官方发送形态：同一地址的 legacy ADV（AdvA）+ 扫描响应（AdvB）配对，外加独立 ADV（AdvC）。

### 1.3 官方同时发布的其他广播

- SoftBus 连接广播：legacy ADV（flags + UUID16 `[180A, FE35]` + UUID128 `11C8B310-80E4-4276-AFC0-F81590B2177F`）+ 扫描响应（名字段）。
- SoftBus UniBle 广播：ADV 段 EEFD 服务数据（TLV 流，含明文 MAC）+ 扫描响应厂商数据 `0x027D`（名字等）。

## 2. 已实现（仓库内）

- `src/LumiShare.Platform/NearbyBle.cs`：上述全部格式与加解密，摘要与官方逐字节一致。
- `BleShareService`：WinRT 发布 AdvA/AdvB/AdvC（扩展广播单包优先，legacy 轮换兜底），扫描解析手机 AdvA，发布 FE35 + 11C8B310 GATT 服务。
- 目标框架升级到 `net10.0-windows10.0.26100.0`（为 `UseExtendedAdvertisement`）；构建需要 .NET 10 SDK（本机在 `%USERPROFILE%\.dotnet10`，或自行安装）。
- `tools/blescan`：鸿蒙手机 BLE 扫描器小应用（完整源码），用它在手机上抓到了官方与本机广播的原始字节；签名复用了本机已有调试证书配置（`build-profile.json5` 里的 `com.fastgithub.vpn`），仅供开发测试。

## 3. 已实测排除的路径

- UDP/mDNS 跨子网：过不去（已知）。
- 自定义 BLE JSON/FE35 服务数据广播：手机不认（前人结论）。
- WinRT 三个 legacy 发布器：每个拿到不同随机地址（RPA），手机按地址合并失败。
- WinRT 单发布器轮换内容（Stop/Start）：每次内容变化也换 RPA；原地改 Advertisement 不更新空口数据。
- WinRT 扩展广告单包（三段同地址）：手机系统服务未列出本机（疑似只扫 legacy 或要求扫描响应配对）。
- WinRT 设置 ServiceUuids/LocalName：未打包和 MSIX（DeviceCapability `bluetooth`/`bluetooth.genericAttributeProfile`）下 `Start()` 均抛 `ArgumentException`；手动 UUID/名字 AD 段为 `UnauthorizedAccessException`。仅服务数据段（0x16/0x21）与厂商段（0xFF）可用。
- 官方 UniBle 广播原样重放（扩展形式）：未列出（疑似要求 legacy 配对/时效字段）。
- ETW `Microsoft-Windows-BTH-BTHPORT`：只记录事件、不记录 HCI 命令字节，无法抓官方 TX。

## 4. 剩余关键一步：Intel 厂商 HCI（需要管理员权限）

官方 `HiConnectivityService` 走 Intel 厂商命令，本机 AX210：

- `BluetoothFindFirstRadio` 取电台句柄；
- 设备需先启用 **`SeLoadDriverPrivilege`**（官方 `ApplAdjustPrivileges`，`FUN_1400844c0`）；
- `DeviceIoControl(handle, 0x410050, ...)` 发 HCI：opcode `0xFD54`，sub-opcode 1=SetMultiAdvParam（24B）、2=SetMultiAdvData（≤31B）、3=SetMultiAdvScanRsp（≤31B）、5=Enable；包头 9 字节 + 参数 + 4 字节尾（`DAT_140147124` 未读）。
- 本机标准用户令牌没有 `SeLoadDriverPrivilege`（`AdjustTokenPrivileges` 返回 1300、`DeviceIoControl` 返回 1314），必须以管理员身份运行。

后续实现顺序（提权模式下）：

1. HCI 发射官方形态：实例 0 = ADV(AdvA) + RSP(AdvB)；实例 1 = ADV(AdvC)；实例 2 = SoftBus UniBle（ADV EEFD + RSP 027D）；GATT 连接广播由 Windows 栈负责。
2. 手机点选后：P2PRequest/Reverse 广播解析（`DealP2PDataB` 等，Nearby.dll 已定位字符串与状态机）、P2PLink 广播（DataA/DataB，加密参数已确认：nonceLen=6、同一根密钥与 IV 规则）。
3. GOInfo 交换：`SendGOInfo`（ChannelManager 注册信道后经 socket 发送，`FUN_1800787f0`/`FUN_180084850` 已定位），起 Wi-Fi Direct GO 后把 SSID/PSK/MAC/信道发给手机。
4. 直连网卡上复用现有发现与传输（`DiscoveryService` 已枚举全部网卡）。

## 5. 测试资产

- 手机扫描器：`tools/blescan`（构建：DevEco `hvigorw assembleHap --mode module -p product=default -p buildMode=debug`，需 `DEVECO_SDK_HOME`/`JAVA_HOME` 指向 DevEco 的 sdk/jbr；安装后在手机上允许蓝牙与位置权限，结果打到 hilog 标签 `BLESCAN`，用 `hdc shell "hilog -x | grep BLESCAN"` 读取）。
- lib 探针（Temp，未入库）：`nearprobe`（调用官方 Nearby.dll 验证加密）、`ble26100`（WinRT 广播限制测试）。
- 逆向脚本与输出：`tools/ghidra/*.java`、`dist/ghidra-batch*.txt`（含 Nearby.dll、HiConnectivityService.exe、SoftBus.dll 三个工程的反编译）。
- MSIX 测试包：Temp 下 `msixapp`/`HuaweiShare.msix`（清单含 `bluetooth` DeviceCapability），已证明不能解锁 UUID 广播；删除官方电脑管家进程的发布后做过对照测试（官方关闭时面板为空）。
