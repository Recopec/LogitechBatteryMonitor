# LogitechBatteryMonitor

English | [中文](#中文)

A tiny, native Windows system-tray tool that monitors the battery level of wireless Logitech devices (headsets, mice, etc.) over the HID++ protocol — no Logitech G HUB, no background bloat. Single `.exe`, ~45 KB, ~3 MB RAM.

Newer headsets that don't speak HID++ (e.g. the **G PRO X 2 LIGHTSPEED**) are supported through Logitech's vendor-specific *Centurion* protocol — the same channel G HUB uses — so their battery percentage shows up too.

## Screenshots

| Tray tooltip | Connect notification | Right-click menu |
|---|---|---|
| ![Tray tooltip](screenshots/tray-tooltip.jpg) | ![Connect notification](screenshots/notification.jpg) | ![Right-click menu](screenshots/context-menu.jpg) |

## Features

- **System-tray battery monitor** — live battery icon that adapts to the most urgent (lowest, discharging) device.
- **Multi-device** — tracks several Logitech devices at once (e.g. a headset and a mouse) and shows them together in the tray tooltip.
- **First-connect notification** — a balloon pops when a device is detected.
- **Reconnect notification** — a balloon pops when a device comes back after being disconnected (e.g. powered off then on).
- **Low-battery alert** — a balloon warns when a discharging device drops to or below your threshold.
- **Fully-charged notification** — a balloon pops once when a charging device reaches full, so you know you can unplug it. It won't repeat while the device stays on the charger.
- **Charge-state detection** — the icon and tooltip distinguish four states: discharging (🔋), charging (⚡), fully charged (🔌), and charging fault (⚠️). Decoded per-device: voltage-type headsets (`0x1F20`) use the bit-wise status byte g-web documents; percentage-type devices (`0x1004`/`0x1000`) use the status enum (3 = charged); the PRO X 2 Centurion protocol uses `packet[12]` (`0x02` = charging, `0x03` = full, measured on real hardware).
- **Remembered device locations** — the first successful probe of a device's port/channel/feature is persisted to `config.json`; on later runs (and restarts) the battery is read directly from the remembered location, with no re-probing. A sleeping device is still remembered — it reads back automatically once it wakes.
- **Configurable** — low-battery threshold, poll interval, voltage display, and UI language are all adjustable from the tray menu.
- **Launch on startup** *(opt-in, off by default)* — toggle from the tray menu to start with Windows. Uses the per-user registry Run key (no admin rights), and self-heals the path if the executable is moved.
- **Bilingual UI** — English / 中文, follows the system locale by default and can be switched at runtime.
- **Aliases** — give any device a custom display name.
- **Ignore devices** — hide selected devices from the tray battery list (even when one is the only device detected). Ignored devices stay remembered in `config.json`, so you can unhide them later from **Ignore Devices...**.
- **Battery history log** *(opt-in, off by default)* — when enabled, every poll appends a row to `battery_history.csv` (timestamp, name, percent, voltage, charging state) so you can track usage and battery curves over time. Open it in Excel.

## Requirements

- Windows with .NET Framework 4.x (preinstalled on Windows 10/11).
- A Logitech wireless device on a Lightspeed / Unifying / Bolt receiver, or a directly-connected wireless device.

## Tested devices

These have been verified to report battery on real hardware. Other Logitech HID++ devices very likely work too — this is just what's been confirmed.

| Device | Connection | Protocol |
|---|---|---|
| G933 Gaming Wireless Headset | Lightspeed receiver | HID++ `0x1F20` (voltage) |
| G903 LIGHTSPEED Wireless Mouse w/ HERO | Lightspeed receiver | HID++ `0x1001` (voltage) |
| PRO X 2 LIGHTSPEED Headset | Lightspeed receiver | Centurion (vendor-specific) |
| Performance MX | Unifying receiver | HID++ 1.0 (register `0x07`, 4-step level) |

### Charge-state behavior (measured)

Charge state is reported per device and shown as a distinct icon and label:
charging (⚡), full / charging-complete (🔌), discharging (🔋), and charging-fault (⚠️).
How each device signals "full" was confirmed on real hardware:

- **G933 (HID++ `0x1F20`)** — the status byte is bit-encoded (bit0 online, bit1 charging,
  bit2 charging-complete, bit3 fault). A fully-charged headset reports `0x07`, which is
  decoded as **Full** and held steadily while it stays on the charger.
- **PRO X 2 (Centurion)** — the charge byte at `packet[12]` was measured on real hardware
  as `0x00` discharging, `0x02` charging, and `0x03` once full (any other value falls back
  to discharging). Note: the upstream HeadsetControl source labels charging as `0x01`, which
  does **not** match this hardware — Centurion status encoding varies by firmware, so the
  values above are what was actually observed here, not copied from upstream.

Low-battery alerts only fire while genuinely discharging, so a full or charging device
never warns.

## Build

The project is a single source file compiled with the .NET Framework C# compiler that ships with Windows. Double-click **`build.bat`** or run **`build.ps1`** in PowerShell:

```powershell
.\build.ps1
```

This produces `LogitechBatteryMonitor.exe` — ~50 KB, lives entirely in the system tray.

### Release

Push a version tag to trigger GitHub Actions to build and create a GitHub Release automatically:

```bash
git tag v1.5.1
git push origin v1.5.1
```

## Configuration

Settings live in `config.json` next to the executable. It is created automatically on first run. You can edit it by hand or use the tray menu.

```json
{
  "showVoltage": false,
  "lowBatteryThreshold": 8,
  "debugEnabled": false,
  "historyEnabled": false,
  "pollIntervalSec": 60,
  "language": "en",
  "devices": {
    "pid_c539 mi_02 col02": {
      "FeatureId": "0x1001",
      "FeatureIndex": 6,
      "DeviceIndex": 1,
      "FullName": "G903 LIGHTSPEED Wireless Gaming Mouse w/ HERO",
      "Alias": "G903",
      "Ignored": false
    }
  }
}
```

| Field | Meaning |
|---|---|
| `showVoltage` | Show voltage (mV) in the tray tooltip (voltage-type features only). |
| `lowBatteryThreshold` | Low-battery alert level, integer 1–99 (%). |
| `debugEnabled` | Write `battery_debug.log`. Off by default; turn on only to troubleshoot. |
| `historyEnabled` | Write `battery_history.csv` (one row per poll). Off by default. |
| `pollIntervalSec` | Battery poll interval, integer 5–3600 (seconds). |
| `language` | `en` or `zh`. Defaults to the system locale if absent. |
| `voltageTable` | 100 voltage thresholds (mV) in descending order. Overrides the default voltage→percentage lookup table. See [Voltage Mapping Table](#voltage-mapping-table). |
| `devices` | Remembered device locations (port/channel/feature), per-device aliases, and `Ignored` flags. Written automatically. |

The `devices` keys are device cache keys: a short interface tag like `pid_c539 mi_02 col02 node_...` (the `node_` suffix distinguishes identical models on different ports; receiver child devices add ` dev_<channel>`):
- `pid_xxxx` — the USB Product ID (the receiver, for wireless devices).
- `mi_xx` — the USB interface number (the vendor/HID++ interface).
- `colxx` — the HID top-level collection number (the actual control endpoint).

## Voltage Mapping Table

For voltage-type features (`0x1F20` / `0x1001`), raw voltage readings (mV) need to be mapped to a 0–100% percentage. The mapping table is a sorted array of 100 voltage thresholds: `voltage > table[i]` → `(100-i)%`, so `table[0]` = 100% and `table[99]` = 1%.

The default table is calibrated from a **fresh G933 battery** (test 20260701164449) over a full discharge cycle. It's baked into the executable and **automatically written into `config.json`** on first run, so you can always inspect and tweak it.

> [!TIP]
> If you notice the reported percentage doesn't match your device's actual runtime (e.g. it hits 0% but the device keeps running, or the low-battery warning comes too early), you can calibrate your own table.

### Self-calibration

1. Enable **Battery History Log** from the tray menu (or set `"historyEnabled": true`).
2. Fully charge your device, then use it normally until it shuts off.
3. Open the generated `battery_history.csv` — it contains time-series voltage readings.
4. Divide the recorded duration into 100 equal time slices and note the voltage at each slice boundary.
5. Put those 100 voltage values (descending) into `config.json` as `voltageTable`:

```json
"voltageTable": [
  4100, 4070, 4059, 4050, 4043, 4034, 4025, 4018, 4008, 4001,
  ...
  ...
  3452, 3444, 3434, 3430, 3423, 3410, 3400, 3387, 3361, 3320
],
```

> [!WARNING]
> The table must have **exactly 100** entries, be strictly descending (each value < the previous), start at ≥4100, and end at ≤3320. Otherwise it is ignored and the default table is used.

### Calibration scripts

The `tests/scripts/` directory contains Python tools for generating and validating the default voltage table from raw CSV test data. There is also a headset battery endurance test tool (link TBD) for recording your own discharge curves.

Usage instructions are in each script's header — or just ask an AI to explain them.

## Debugging

If a device isn't detected, enable **Debug Log** from the tray menu (or set `"debugEnabled": true`). A `battery_debug.log` is written next to the executable, accumulating across runs (auto-trimmed past ~2 MB). Each enumeration is logged as a tree, one interface per line, with round-trip latency for each probe.

## Battery History

Enable **Battery History Log** from the tray menu (or set `"historyEnabled": true`). Off by default. When on, every poll appends one row per device to `battery_history.csv` next to the executable, so you can chart usage time against battery level over days. The file is UTF-8 with a BOM (opens cleanly in Excel) and accumulates indefinitely (not trimmed).

```csv
timestamp,name,percent,voltage_mV,status
2026-06-30 08:01:12,G903,90,3900,Discharging
```

| Column | Meaning |
|---|---|
| `timestamp` | Local time of the sample (`yyyy-MM-dd HH:mm:ss`). |
| `name` | Display name (alias if set, else model name). |
| `percent` | Battery percentage (0–100). |
| `voltage_mV` | Voltage in mV for voltage-type features; `0` for percentage-type devices. |
| `status` | `Charging`, `Discharging`, `Full` (charging complete), or `ChargingFault`. |

## Acknowledgements

This tool stands on the shoulders of the **[g-web](https://github.com/yume-chan/g-web)** project, whose WebHID implementation reverse-engineered and validated the Logitech HID++ battery protocol — the feature codes (`0x1F20` / `0x1004` / `0x1001` / `0x1000`), the voltage→percentage mapping, the device-name (`0x0005`) and device-info (`0x0003`) features, and the receiver child-device model. This native port would not exist without that groundwork. Thank you, g-web.

The **G PRO X 2 LIGHTSPEED** support — Logitech's vendor-specific *Centurion* protocol (battery request/response frame layout, report ID `0x51`) — was derived from the open-source **[HeadsetControl](https://github.com/Sapd/HeadsetControl)** project (GPL-2.0). Thank you, HeadsetControl.

## Changelog

### v1.6.0 — 2026-12-15
- **G502 X PLUS / LIGHTSPEED receiver support** — HID++ short-report endpoints and receiver child-slot discovery; per-device node IDs keep identical models on different ports separate, and legacy probe-cache keys migrate automatically.
- **HID++ 1.0 battery support** — older Unifying mice (e.g. Performance MX) read battery from register `0x07` (four-level estimate), with device-name lookup and charging status.
- **Ignore devices** — hide selected devices from the tray battery list (even when one is the only device detected) via **Ignore Devices...**; state persists in `config.json` (`Ignored`) and can be restored anytime.
- Merged PR #1 and PR #4, with fixes for battery-history CSV state tokens, tooltip voltage, receiver multi-child probing, short-report/2.0 detection fallback, and probe-cache migration.

### v1.5.1 — 2026-07-03
- **Custom voltage table notification** — a balloon pops once when a custom `voltageTable` from `config.json` is loaded, so you know your override is active.
- Fixed JSON formatting bug in `voltageTable` output (missing commas between rows).
- `build.bat` / `build.ps1` added for one-click compilation.

### v1.5.0 — 2026-07-03
- **Voltage mapping table in `config.json`** — the voltage→percentage lookup table is now included in the default config so you can inspect and adjust it. The table (100 thresholds) is validated on load: must be strictly descending, start ≥4100, end ≤3320. Invalid tables are silently ignored and the built-in default is used.
- Default voltage table recalibrated from fresh G933 battery discharge data (test 20260701164449).
- `scripts/` directory added to `.gitignore`.

### v1.4.0 — 2026-07-01
- **Full-charge notification** — a balloon pops once when a device finishes charging (transitions from charging to full); it does not repeat while the device sits full.
- Default low-battery threshold lowered from 20% to 8%.
- Debug log renamed from `battery_debug.txt` to `battery_debug.log`.

### v1.3.0 — 2026-07-01
- **Charge-state detection** — the icon and tooltip now distinguish four states: discharging (🔋), charging (⚡), fully charged (🔌), and charging fault (⚠️), decoded per device and confirmed on real hardware.
- **Launch on startup** — opt-in toggle from the tray menu, via the per-user registry Run key, self-healing the path if the executable moves.
- Fixed a tray-icon GDI handle leak on no-device polls; removed legacy alias migration and voltage-table code.

### v1.1.0 — 2026-06-30
- **G PRO X 2 LIGHTSPEED support** — battery via Logitech's vendor-specific *Centurion* protocol.
- Disconnect/reconnect debounce to filter wake-up glitches; voltage-table recalibration; slimmer battery-history CSV.

### v1.0.0 — 2026-06-30
- Initial release — system-tray battery monitor for wireless Logitech devices over HID++, multi-device, low-battery alerts, aliases, configurable threshold and poll interval, bilingual UI.

## License

Licensed under the **GNU General Public License v2.0** (GPL-2.0). See [LICENSE](./LICENSE).

This project is a derivative work of [g-web](https://github.com/yume-chan/g-web), which is GPL-2.0 licensed; as required by the GPL's copyleft terms, this port is released under the same license. You are free to use, study, modify, and redistribute it, including commercially, provided derivative works remain under GPL-2.0 and the source is made available.

---

<a name="中文"></a>
# LogitechBatteryMonitor（中文）

[English](#logitechbatterymonitor) | 中文

一个极轻量的 Windows 原生系统托盘小工具，通过 HID++ 协议监控罗技无线设备（耳机、鼠标等）的电量——不需要 Logitech G HUB，不在后台堆资源。单个 `.exe`，约 45 KB，内存占用约 3 MB。

对于不走 HID++ 的较新耳机（如 **G PRO X 2 LIGHTSPEED**），通过罗技私有的 *Centurion* 协议读取——也就是 G HUB 用的同一条通道——所以它们的电量百分比同样能显示。

## 功能

- **托盘电量监控** —— 动态电池图标，自适应展示当前最吃紧（电量最低、放电中）的那台设备。
- **多设备** —— 同时跟踪多台罗技设备（如耳机 + 鼠标），在托盘悬浮提示里并列展示。
- **首次连接通知** —— 检测到设备时弹出气泡。
- **重连通知** —— 设备断开后重新连上（如关机再开机）时弹出气泡。
- **低电量预警** —— 放电设备电量跌到阈值及以下时弹气泡提醒。
- **充满通知** —— 充电中的设备充满时弹一次气泡，提示可以拔下充电线；只要还在充电器上就不重复弹。
- **充放电识别** —— 图标与提示会区分四种状态：放电中（🔋）、充电中（⚡）、已充满（🔌）、充电异常（⚠️）。
- **记住设备位置** —— 首次成功探测到的端口 / 通道 / 特征会持久化到 `config.json`；之后（含重启）直接按记录的位置读电量，不再重复探测。设备休眠也会记着——唤醒后自动读上。
- **可配置** —— 低电量阈值、轮询间隔、电压显示、界面语言，都能在托盘菜单里调。
- **开机启动** —— 托盘菜单一键开关。通过当前用户的注册表 `Run` 项实现（无需管理员权限）；exe 被移动后下次启动会自动校正路径。
- **电量历史记录** —— 可选开关（默认关闭）。开启后每次轮询把各设备的时间、电量%、电压、充放电状态追加到 `battery_history.csv`，便于长期统计使用与续航。
- **双语界面** —— 中文 / English，默认跟随系统区域，可在运行时切换。
- **别名** —— 给任意设备起一个自定义显示名。
- **忽略设备** —— 可从托盘电量列表中隐藏选定设备（即使它是当前唯一检测到的设备）；被忽略的设备仍保留在 `config.json` 中，之后可通过菜单里的**忽略设备...**重新显示。

## 运行要求

- Windows，带 .NET Framework 4.x（Win10/11 自带）。
- 一台通过 Lightspeed / 优联(Unifying) / Bolt 接收器连接的罗技无线设备，或直连的无线设备。

## 已验证设备

下列设备在实机上测试通过，确认能读到电量。其它走相同协议（HID++ 或 Centurion）的罗技设备大概率也能用，但未经实测。

| 设备 | 类型 | 协议 |
|---|---|---|
| Logitech G933 | 无线耳机 | HID++ `0x1F20`（电压型） |
| Logitech G903 LIGHTSPEED | 无线鼠标 | HID++ `0x1001`（电压型） |
| Logitech G PRO X 2 LIGHTSPEED | 无线耳机 | Centurion（厂商私有，仅百分比） |
| Performance MX | 无线鼠标 | HID++ 1.0（寄存器 `0x07`，四档电量） |

欢迎反馈你测试过的设备，以扩充此列表。

### 充电状态行为（实测）

充电状态按设备各自上报，并以独立的图标与文案展示：充电中（⚡）、已充满 / 充电完成（🔌）、放电中（🔋）、充电异常（⚠️）。各设备如何表达「充满」均经实机确认：

- **G933（HID++ `0x1F20`）** —— 状态字节是按位编码（bit0 在线、bit1 充电、bit2 充电完成、bit3 故障）。充满时上报 `0x07`，解析为 **充满**，且只要还在充电器上就稳定保持。
- **PRO X 2（Centurion）** —— 充电字节 `packet[12]` 全部实测确认：放电中 `0x00`、充电中 `0x02`、充满 `0x03`（其余未知值兜底按放电）。注意：上游 HeadsetControl 源码把充电标为 `0x01`，与本机**不符**——Centurion 状态字节编码因固件而异，上面的值是本机实测所得，并非照搬上游。

低电量预警只在确实放电时触发，所以充满或充电中的设备不会误报。

## 编译

本项目是单个源文件，用 Windows 自带的 .NET Framework C# 编译器编译。双击 **`build.bat`** 或在 PowerShell 中运行：

```powershell
.\build.ps1
```

生成 `LogitechBatteryMonitor.exe`，约 50 KB，程序完全驻留在系统托盘。

### 发布版本

推送版本标签即可触发 GitHub Actions 自动构建并创建 Release：

```bash
git tag v1.5.1
git push origin v1.5.1
```

## 配置

配置保存在 exe 同目录的 `config.json`，首次运行自动生成。可手动编辑，也可通过托盘菜单修改。

```json
{
  "showVoltage": false,
  "lowBatteryThreshold": 8,
  "debugEnabled": false,
  "historyEnabled": false,
  "pollIntervalSec": 60,
  "language": "zh",
  "devices": {
    "pid_c539 mi_02 col02": {
      "FeatureId": "0x1001",
      "FeatureIndex": 6,
      "DeviceIndex": 1,
      "FullName": "G903 LIGHTSPEED Wireless Gaming Mouse w/ HERO",
      "Alias": "G903",
      "Ignored": false
    }
  }
}
```

| 字段 | 含义 |
|---|---|
| `showVoltage` | 托盘提示里显示电压 (mV)（仅电压型特征有数据）。 |
| `lowBatteryThreshold` | 低电量报警阈值，整数 1–99（%）。 |
| `debugEnabled` | 是否写 `battery_debug.log`。默认关闭，排障时再开。 |
| `historyEnabled` | 是否写 `battery_history.csv`（每轮采样一行）。默认关闭。 |
| `pollIntervalSec` | 电量轮询间隔，整数 5–3600（秒）。 |
| `language` | `zh` 或 `en`。缺省时跟随系统区域。 |
| `voltageTable` | 100 个电压阈值（mV，降序），覆盖默认的电压→百分比映射表。详见[电压映射表](#电压映射表)。 |
| `devices` | 记住的设备位置（端口/通道/特征）、每台设备的别名与 `Ignored` 忽略标记。自动写入。 |

`devices` 的键是设备缓存键：简短接口标识如 `pid_c539 mi_02 col02 node_...`（`node_` 后缀区分不同端口上的同型号设备；接收器子设备再追加 ` dev_<通道>`）：
- `pid_xxxx` —— USB 产品 ID（无线设备指的是接收器）。
- `mi_xx` —— USB 接口号（厂商私有 / HID++ 接口）。
- `colxx` —— HID 顶层集合号（真正的控制端点）。

## 电压映射表

对于电压型特征（`0x1F20` / `0x1001`），原始电压读数（mV）需要映射到 0–100% 的电量百分比。映射表是一个 100 个电压阈值的数组：`voltage > table[i]` → `(100-i)%`，即 `table[0]` = 100%，`table[99]` = 1%。

默认映射表基于 **G933 新电池**（测试 20260701164449）的完整放电循环标定。它内置于可执行文件中，并会在**首次运行时自动写入 `config.json`**，方便你随时查看和调整。

> [!TIP]
> 如果你发现显示的电量与设备的实际续航不匹配（如显示器已经 0% 但设备还能用，或低电警告来得太早），可以自己校准映射表。

### 自行校准

1. 在托盘菜单开启**电量历史记录**（或设 `"historyEnabled": true`）。
2. 将设备充满电，正常使用到自动关机。
3. 打开生成的 `battery_history.csv`，里面包含完整的电压时间序列。
4. 将记录的总时长均匀分成 100 段，记下每段分界点的电压值。
5. 将 100 个电压值（降序）写入 `config.json` 的 `voltageTable` 字段：

```json
"voltageTable": [
  4100, 4070, 4059, 4050, 4043, 4034, 4025, 4018, 4008, 4001,
  ...
  ...
  3452, 3444, 3434, 3430, 3423, 3410, 3400, 3387, 3361, 3320
],
```

> [!WARNING]
> 映射表必须**恰好 100 个**值、严格降序（后一个值 < 前一个）、首值 ≥4100、末值 ≤3320。否则会被忽略，回退使用默认表。

### 校准脚本

`tests/scripts/` 目录包含用于从原始 CSV 测试数据生成和验证默认电压表的 Python 工具。还有一个耳机续航测试工具（链接待补充），用于记录你自己的放电曲线。

使用方法见各脚本头部注释——或者直接问 AI。

## 排障

设备识别不出来时，在托盘菜单开启 **调试日志**（或设 `"debugEnabled": true`）。exe 同目录会写出 `battery_debug.log`，跨启动累积（超过约 2 MB 自动截断）。每轮枚举以树状记录，一个接口一行，并标出每次探测的往返延迟。

## 电量历史

在托盘菜单开启 **电量历史记录**（或设 `"historyEnabled": true`），程序会把每轮采样追加到 exe 同目录的 `battery_history.csv`。默认关闭。每台已连接设备每轮一行：

```csv
timestamp,name,percent,voltage_mV,status
2026-06-30 08:01:12,G933,90,3900,Discharging
```

| 列 | 含义 |
|---|---|
| `timestamp` | 采样时刻 `YYYY-MM-DD HH:mm:ss`。 |
| `name` | 显示名（别名，无别名则型号名）。 |
| `percent` | 电量百分比 0–100。 |
| `voltage_mV` | 电压（mV）；百分比型设备为 0。 |
| `status` | `Charging` 或 `Discharging`。 |

文件以 UTF-8 BOM 写入，Excel 可直接打开且中文不乱码。它会一直累积（不自动截断），便于长期记录使用时间与电量曲线。

## 致谢

本工具站在 **[g-web](https://github.com/yume-chan/g-web)** 项目的肩膀上。正是它的 WebHID 实现逆向并验证了罗技 HID++ 电量协议——特征码（`0x1F20` / `0x1004` / `0x1001` / `0x1000`）、电压→百分比映射表、设备名（`0x0005`）与设备信息（`0x0003`）特征、以及接收器子设备模型。没有那份前期工作，就没有这个原生移植版。感谢 g-web。

**G PRO X 2 LIGHTSPEED** 的支持——罗技私有的 *Centurion* 协议（电量请求/响应帧格式、报告 ID `0x51`）——复刻自开源项目 **[HeadsetControl](https://github.com/Sapd/HeadsetControl)**（GPL-2.0）。感谢 HeadsetControl。

## 更新日志

### v1.6.0 — 2026-12-15
- **G502 X PLUS / LIGHTSPEED 接收器支持** —— 支持 HID++ 短报告端点与接收器子设备槽位探测；设备缓存加入按实例区分的 `node_` 标识，不同端口上的同型号设备不再冲突，旧配置键自动迁移。
- **HID++ 1.0 电量支持** —— 老款优联鼠标（如 Performance MX）通过寄存器 `0x07` 读取四档电量估算，并支持型号名查询与充电状态识别。
- **忽略设备** —— 通过托盘菜单的**忽略设备...**从电量列表中隐藏选定设备（即使它是唯一检测到的设备）；忽略状态保存在 `config.json` 的 `Ignored` 字段中，可随时恢复显示。
- 合并 PR #1 与 PR #4，并修复电量历史 CSV 状态标记、托盘提示电压显示、接收器多子设备探测、短报告与 HID++ 2.0 探测回退以及旧缓存键迁移等问题。

### v1.5.1 — 2026-07-03
- **自定义电压表通知** —— 加载 `config.json` 中的自定义 `voltageTable` 时弹一次气泡提示，让你知道自定义设置已生效。
- 修复 `voltageTable` JSON 格式错误（换行时缺少逗号）。
- 新增 `build.bat` / `build.ps1` 一键编译脚本。

### v1.5.0 — 2026-07-03
- **电压映射表加入 config.json** —— 电压→电量百分比映射表现在会写入默认配置，方便查看和调整。共 100 个阈值，加载时校验：必须严格降序、首值 ≥4100、末值 ≤3320。无效则静默使用内置默认表。
- 默认电压表重新基于 G933 新电池放电数据（测试 20260701164449）标定。
- `scripts/` 目录加入 `.gitignore`。

### v1.4.0 — 2026-07-01
- **充满提醒** —— 设备充电完成（从充电中跳变为已充满）时弹一次气泡；满电停留期间不重复弹。
- 默认低电量阈值由 20% 下调为 8%。
- 调试日志文件由 `battery_debug.txt` 改名为 `battery_debug.log`。

### v1.3.0 — 2026-07-01
- **充电状态识别** —— 图标与提示区分四态：放电中（🔋）、充电中（⚡）、已充满（🔌）、充电异常（⚠️），按设备各自解析并经实机确认。
- **开机启动** —— 托盘菜单可选开关，通过当前用户注册表 `Run` 项实现，exe 移动后自动校正路径。
- 修复无设备轮询时的托盘图标 GDI 句柄泄漏；移除遗留的别名迁移与旧电压表代码。

### v1.1.0 — 2026-06-30
- **G PRO X 2 LIGHTSPEED 支持** —— 通过罗技私有 *Centurion* 协议读电量。
- 断连/重连去抖，滤掉唤醒瞬间的脏读；重新标定电压表；精简电量历史 CSV。

### v1.0.0 — 2026-06-30
- 首个版本 —— 通过 HID++ 监控罗技无线设备电量的系统托盘工具，支持多设备、低电量预警、别名、可配置阈值与轮询间隔、中英双语。

## 许可

本项目以 **GNU General Public License v2.0 (GPL-2.0)** 发布。

之所以选 GPL v2，是因为本工具的 HID++ 电量协议实现衍生自 **[g-web](https://github.com/yume-chan/g-web)** 项目，而后者采用 GPL v2 许可。按 GPL 的 copyleft 要求，衍生作品须沿用相同许可，因此本项目同样为 GPL v2。

这意味着你可以自由使用、修改、分发本程序（包括商业用途），但分发衍生版本时必须同样以 GPL v2 开源并保留版权声明。完整条款见同目录的 `LICENSE` 文件，或 <https://www.gnu.org/licenses/old-licenses/gpl-2.0.html>。

Copyright (C) 2026 LogitechBatteryMonitor contributors.

本工具非罗技官方产品，Logitech、G933、G903 等为其各自所有者的商标。使用风险自负。
