# 交接文档：移植 G PRO X 2 电量检测修复

> 给接手的 AI / 开发者：本文档让你把一个**已经诊断清楚、已在实验环境验证通过**的修复，移植进成品 `LogitechBatteryMonitor.cs`。根因明确，改动范围小（约 2 处），但有一个必须想清楚的数据流设计点。请先完整读一遍再动手。

---

## 0. 一句话结论

G PRO X 2 LIGHTSPEED（以及任何 HID++ 端点 `outputReportByteLength != 20` 的新罗技设备）读不到电量，是因为成品代码**收发 HID++ 报文时把缓冲区长度硬编码成 20 字节**。Windows HID 驱动要求写/读缓冲必须**严格等于该端点的 `outputReportByteLength` / `inputReportByteLength`**，否则 `WriteFile` 直接报 `err=87 (ERROR_INVALID_PARAMETER)`，设备永远无响应。

修复 = **按端点的真实报告长度补零收发**（外加放宽 UsagePage 白名单）。

---

## 1. 诊断是怎么得出的（证据链，别重新猜）

我在实验目录（旧位置 `g-web/apps/logitech-battery-monitor-lab/Diag.cs`，一个独立控制台诊断工具）里逐步排查，证据如下：

### 1.1 G PRO X 2 的接口构成
设备 `PRO X 2 LIGHTSPEED`（USB PID `0af7`）有 3 个 HID 接口：

| 接口 | UsagePage | Usage | inLen / outLen | 结论 |
|---|---|---|---|---|
| `pid_0af7 mi_03 col01` | `0x000C` | `0x1` | 8 / 0 | 普通消费控制，非 HID++ |
| **`pid_0af7 mi_03 col02`** | **`0xFF13`** | `0x1` | **62 / 62** | **HID++ 控制端点（电量在这里）** |
| `pid_0af7 mi_03 col03` | `0xFFA0` | `0x1` | 64 / 64 | 另一厂商端点 |

### 1.2 两个独立的 bug（按发现顺序）

**Bug A — UsagePage 白名单太窄。**
成品只认 `usagePage == 0xFF00 || == 0xFF43`。PRO X 2 的控制端点是 `0xFF13`，直接被判“非控制端点”跳过，**连探测都进不去**。g-web 在浏览器里同样按 `0xFF00` 过滤，所以它也读不到——这就是“g-web 也无能为力”的原因。

**Bug B — 报告长度硬编码 20（这才是核心）。**
放宽白名单后，`0xFF13` 端点能进探测了，但 `WriteFile` 报错：
- 第一次实验：`err=1 (ERROR_INVALID_FUNCTION)`
- 看清 caps 后发现 `outLen=62`，把缓冲补到 62 字节再发 → **通道 255 立刻 8ms 连通**，特征表完整 dump 出来。

对照实验确认：成品能正常读的 G933，用的 `0xFF43` 端点恰好 `outLen=20`，所以硬编码 20 一直“碰巧能用”；而 G933 自己的 `0xFF00` 端点 `outLen=64`，发 20 字节同样失败（日志里那些 `0xFF00 col04` 全 `err=1` 就是它）。**20 字节从来不是通用值，只是 G933/G903 的控制端点恰好是 20。**

### 1.3 PRO X 2 读出来的原始数据（修复后实测）
```
特征总数: 9
  idx 0 -> 0x0000 Root
  idx 1 -> 0x0001 FeatureSet
  idx 2 -> 0x0003 DeviceInfo
  idx 3 -> 0x0005 DeviceName
  idx 4 -> 0x1000 Battery v0     func0: 11 01 04 00 32 00 03 ...  → 0x32=50%
  idx 5 -> 0x1f20 ADC Measurement func0: 11 01 05 00 10 25 03 ...  → 0x1025=4133mV
  idx 6 -> 0x8070 RGB
  ...
```
PRO X 2 同时支持 `0x1F20`（电压）和 `0x1000`（百分比）。按成品现有探测优先级 `0x1F20 → 0x1004 → 0x1001 → 0x1000`，它会**命中 0x1F20**，走 `MapVoltageToSoc`，和 G933 同一条路径——所以一旦报告长度修对，**不需要动电量解析逻辑**，开箱即读。

---

## 2. 要改的成品文件

只改一个文件：`LogitechBatteryMonitor.cs`（与本文档同目录）。

`HIDP_CAPS` 结构体已经包含 `inputReportByteLength` / `outputReportByteLength` 两个字段（约第 94–95 行），**无需新增 P/Invoke**，数据已经能拿到，只是目前没被用上。

---

## 3. 设计难点：报告长度如何传到收发处（务必先想清楚）

这是唯一需要动脑的地方，不是简单替换常量。

`SendHidpp(...)`（约第 942 / 950 行，两个重载）是所有收发的唯一出口，但它**当前只拿到 `handle`，不知道这个端点的报告长度**。报告长度来自 `HidP_GetCaps`，目前只在 `ProbeAndGetDeviceInfo` 里取了一次就丢掉了。

调用 `SendHidpp` 的有两条路径，都要能拿到长度：
1. **探测期**：`ProbeAndGetDeviceInfo` → `CheckProtocolVersion` / `QueryFeatureIndex` / `GetDeviceNameViaHidpp` → `SendHidpp`
2. **轮询期**：`TryReadDeviceBattery`（约第 417 行）→ `SendHidpp`。注意它是**独立重新 `CreateFile` 打开设备**的，和探测期不共享 handle。

**推荐方案（最小侵入、最稳）**：在打开 handle 后立即用 `HidP_GetCaps` 取出 `outputReportByteLength` / `inputReportByteLength`，作为参数（或一对 out 变量）一路传进 `SendHidpp`。`SendHidpp` 里：
- 写缓冲 `new byte[outLen]`（outLen<=0 时回退 20），HID++ 报文仍写在 `[0..19]`，其余补零；
- `WriteFile(handle, req, (uint)outLen, ...)`，判断 `written == outLen`；
- 读缓冲 `new byte[inLen]`（同样回退 20），`ReadFile` 后**只取前 20 字节**做解析（HID++ 应答本体就是前 20 字节，后面是 padding）。

**两处都要改 caps 获取**：
- `ProbeAndGetDeviceInfo`：已经在调 `HidP_GetCaps`（约第 648 行），把 `outputReportByteLength` / `inputReportByteLength` 顺手存下来，传给后续所有 `SendHidpp`。
- `TryReadDeviceBattery`：目前**没取 caps**，需要补一次 `HidD_GetPreparsedData` + `HidP_GetCaps`（记得 `HidD_FreePreparsedData`），拿到长度再传给 `SendHidpp`。

> 备选方案：把每个设备的 `outLen/inLen` 持久化进 `probeCache`/`config.json` 的设备条目（探测期写入，轮询期直接读），这样 `TryReadDeviceBattery` 不必每轮重新取 caps。更优雅，但改动面更大、涉及配置版本兼容。**首版建议用上面的“每次取 caps”方案**，简单可靠；如果想做持久化方案，记得处理旧 config 里没有该字段的回退（缺省回退 20，或回退到“重新探测一次”）。

**不要漏的坑**：
- `SendHidpp` 有两个重载（带/不带 `out rttMs`），改签名要同步两个。
- `rttMs = -1` 目前被 `CheckProtocolVersion` 用来区分“写失败（结构性跳过）”vs“读超时（空槽位）”（见 `PROBE_WRITE_FAILED` / `PROBE_NO_RESPONSE` 三态返回）。改写缓冲长度后，这个语义要保持：写失败仍要能传出去。
- 仍保留 20 字节回退（`outLen<=0` 时），避免某些端点 caps 返回 0 导致 `new byte[0]`。

---

## 4. Bug A 的修法（UsagePage 白名单）

`ProbeAndGetDeviceInfo` 约第 650 行：
```csharp
// 改前
bool isControlEndpoint = caps.usagePage == 0xFF00 || caps.usagePage == 0xFF43;
// 改后：罗技 HID++ 控制端点都落在厂商自定义页段 0xFF00–0xFFFF
bool isControlEndpoint = caps.usagePage >= 0xFF00 && caps.usagePage <= 0xFFFF;
```

**已知副作用（可接受，但要心里有数）**：放宽后，像 `0xFFA0`、以及那些 `Usage=0x1` 但其实不响应 HID++ 的厂商端点，会多走一轮“7 通道测活”才被排除，拖慢**冷启动**探测。因为有持久化设备缓存（`probeCache`），只有第一次慢，之后直接走缓存。可接受。

---

## 5. 验证步骤（必须全做）

编译命令（Windows 自带 csc；注意 Git Bash 下 `/r:` 会被路径转换，用 cmd 或加 `MSYS_NO_PATHCONV=1`）：
```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /out:LogitechBatteryMonitor.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll LogitechBatteryMonitor.cs
```

重新编译前先杀进程（Git Bash 用双斜杠避免路径转换）：
```
taskkill //F //IM LogitechBatteryMonitor.exe
```

验证清单（开 `debugEnabled` 看 `battery_debug.txt`）：
1. **PRO X 2 能识别**：日志出现 `接口 [pid_0af7 mi_03 col02]` → 通道连通 → 命中 `0x1F20` → 录入。托盘能看到它的电量。
2. **不能砸坏现有设备**：G933（耳机，`0xFF43`/outLen=20）、G903（鼠标，`0x1001`）必须仍正常识别、正常读数。这是回归测试重点——因为改的是所有设备共用的 `SendHidpp`。
3. **缓存往返**：重启后 PRO X 2 仍能从 `config.json` 的 `devices` 段直接读、不重新探测（若你选了持久化 outLen 的备选方案，重点验证旧 config 的兼容回退）。
4. **休眠唤醒**：PRO X 2 关机/休眠时不报错、唤醒后能自动读上。

实测参考值（修复后）：PRO X 2 走 `0x1F20`，电压约 4133mV，`MapVoltageToSoc` 映射后约 96%。

---

## 6. 实验工具在哪

诊断控制台工具 `Diag.cs` 在**旧位置** `D:\Proj\g-web\apps\logitech-battery-monitor-lab\`（没随项目迁移）。如果你需要重新 dump 某个设备的完整特征表 / 报告长度，直接编译运行它——它会把所有罗技接口、每个端点的 `inLen/outLen`、完整特征表、疑似电量特征的原始字节全部打印并写入 `diag_output.txt`。它就是本次定位根因的工具，已包含“按 outLen 补零”和“WriteFile 失败回退 SetOutputReport”的实验代码，可作为移植参考。

---

## 7. 不要做的事

- **不要动 `MapVoltageToSoc` 那张电压表**：它来自 GPL 项目 g-web，本项目已据此采用 GPL v2（见 LICENSE / README）。PRO X 2 走的就是这张表，且工作正常，无需改。
- **不要把报告长度仍当 20 处理后“再想办法”**：根因就是长度，绕不过去。
- **不要只改 UsagePage 不改报告长度**：那样 PRO X 2 能进探测但仍 `err=87`，等于没修。两个 bug 必须一起修。
