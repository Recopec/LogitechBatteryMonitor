using System;
using System.Drawing;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;
using Microsoft.Win32;
using System.Reflection;

// 程序集元数据：让生成的 exe 在「属性 → 详细信息」里显示产品名、描述、版本，而非空白与 0.0.0.0。
// 版本号唯一真相源：只有下面这一条 AssemblyVersion。发版时只改这一行，
// exe 的文件版本会由编译器自动用它兜底填充，运行时的 APP_VERSION 也从它读取。
[assembly: AssemblyTitle("LogitechBatteryMonitor")]
[assembly: AssemblyProduct("LogitechBatteryMonitor")]
[assembly: AssemblyDescription("Lightweight system-tray battery monitor for wireless Logitech devices")]
[assembly: AssemblyCompany("LogitechBatteryMonitor contributors")]
[assembly: AssemblyCopyright("Copyright (C) 2026, GPL-2.0")]
[assembly: AssemblyVersion("1.6.0.0")]

namespace LogitechBatteryMonitor
{
    class Program : ApplicationContext
    {
        // 应用版本号。唯一真相源是上面的 [assembly: AssemblyVersion]——这里在运行时读取它，
        // 格式化成「主.次.修订」三段 (丢掉第四段 revision)。发版只改 AssemblyVersion 那一行，此处自动跟随。
        static readonly string APP_VERSION = GetAppVersion();

        static string GetAppVersion()
        {
            try
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                return v == null ? "?" : v.Major + "." + v.Minor + "." + v.Build;
            }
            catch
            {
                return "?";
            }
        }

        // ==========================================
        // --- Win32 P/Invoke 声明 ---
        // ==========================================
        [DllImport("hid.dll", SetLastError = true)]
        static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, ref uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll", SetLastError = true)]
        static extern int HidP_GetCaps(IntPtr preparsedData, ref HIDP_CAPS caps);

        [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool HidD_GetProductString(IntPtr hidDeviceObject, [Out] System.Text.StringBuilder buffer, uint bufferLength);

        // 经 IOCTL 通道收发 report (区别于 WriteFile/ReadFile 走的 read/write 管道)。
        // 某些罗技厂商端点 (如 PRO X 2 的 0xFF13) 拒绝 WriteFile (err=1/87)，但接受 HidD_SetOutputReport。
        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_SetOutputReport(IntPtr hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetInputReport(IntPtr hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

        // 用于释放 bmp.GetHicon() 创建的非托管 HICON 句柄。Icon.FromHandle 不拥有该句柄，
        // 不手动销毁会导致每次刷新图标泄漏一个 GDI 句柄 (常驻程序累积可耗尽句柄)。
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);

        const uint DIGCF_PRESENT = 0x00000002;
        const uint DIGCF_DEVICEINTERFACE = 0x00000010;

        const uint GENERIC_READ = 0x80000000;
        const uint GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 0x00000001;
        const uint FILE_SHARE_WRITE = 0x00000002;
        const uint OPEN_EXISTING = 3;

        // 通道测活超时 (ms)。用于 CheckProtocolVersion 对候选通道 {0xFF,1..6} 的探测。
        // 取值权衡：设备活跃时响应是毫秒级，但无线鼠标休眠后首次唤醒回包可能要数百毫秒，
        // 超时过短 (如 250) 会误杀刚唤醒的设备导致找不到；空槽位则会等满此超时才放弃。
        // 800ms 是经验证能可靠覆盖唤醒延迟的值，可靠性优先于扫描速度。
        const int PROBE_TIMEOUT_MS = 1200;

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid interfaceClassGuid;
            public uint flags;
            public IntPtr reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort usage;
            public ushort usagePage;
            public ushort inputReportByteLength;
            public ushort outputReportByteLength;
            public ushort featureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] reserved;
        }

        // ==========================================
        // --- 嵌套数据结构与成员变量 ---
        // ==========================================
        // 充电状态四态。依据 g-web 对 0x1F20 状态字节的按位解析：
        //   bit0(0x01)=在线/放电 bit1(0x02)=充电中 bit2(0x04)=充电完成 bit3(0x08)=充电故障
        // 旧的布尔 IsCharging 无法区分“充电中”与“已充满”——满电时状态字节为 0x07，bit1 仍为 1，
        // 会被误判为一直充电。改用枚举干净表达多态。
        enum ChargeState
        {
            Discharging,     // 放电中
            Charging,        // 充电中
            Full,            // 充电完成 (已充满)
            ChargingFault,   // 充电故障/异常
        }

        class LogiDevice
        {
            public string DevicePath;
            public int FeatureId;     // 电池特征码 (0x1F20 / 0x1004 / 0x1001 / 0x1000)
            public int FeatureIndex;  // 电池特征在该设备特征表中的索引
            public string FullName;   // 设备完整型号名 (HID++ 0x0005 原始返回)
            public string DeviceName; // 实际显示名 = 用户别名 ?? 完整名
            public string Tag;        // 设备缓存键；单设备=接口短标签，多设备接收器=接口短标签 + 通道后缀
            public int Soc;           // 电量百分比 (0-100)
            public int Voltage;       // 电压 (mV)，仅 0x1F20 / 0x1001 电压型特征有效，其余为 0
            public ChargeState Charge; // 充电状态四态 (放电/充电中/已充满/充电故障)
            public bool Disconnected;  // 经去抖确认的断连状态：true=设备已关机/离线(dongle 仍回包但电压为失效残留值如 5mV)
            public bool WasDisconnected; // 上一轮经确认的断连状态，用于检测“断连→恢复”跳变并弹重连提示
            public bool RawDisconnected; // 本轮原始读数是否判为断连(未去抖)。供 PollBatteryStatus 做连续确认
            public int DisconnectStreak; // 连续判为断连的轮次数。达到阈值才确认 Disconnected，滤掉唤醒瞬间单帧脏读
            public bool LowBatteryNotified;
            public bool InitialNotified;
            public bool WasCharging;    // 上一轮是否处于充电中(Charging)。用于检测“充电中→已充满”跳变弹一次充满提醒
            public bool FullNotified;   // 本次充满提醒是否已弹过，防止满电停留时每轮重复弹窗；离开满电态时复位
            public int FailCount;
            public int DeviceIndex;   // HID++ 设备通道索引 (直连 0xFF，接收器子设备 1..6)

            // 本帧读数是否不可采信：已确认断连 (Disconnected) 或本帧原始脏读 (RawDisconnected，
            // 电压低于物理下限，如唤醒瞬间的 257mV)。展示/通知/历史统一引用此属性，
            // 既挡住确认断连，也挡住单帧脏读 (含设备硬消失后唤醒首帧，此时无上一轮 good 值可沿用)。
            public bool Offline { get { return Disconnected || RawDisconnected; } }

            // 充电状态便利属性，减少消费点改动：
            //   IsCharging   —— 是否正在充电 (充电中或满电涓流，能量正流入)。满电(Full)归为充电语义。
            //   IsDischarging —— 是否在放电 (电量会下降)。仅放电警报、图标"最吃紧设备"选择用此判断。
            // 充电故障(ChargingFault)既不算充电也不算放电，两个属性都为 false (异常态，单独处理)。
            public bool IsCharging { get { return Charge == ChargeState.Charging || Charge == ChargeState.Full; } }
            public bool IsDischarging { get { return Charge == ChargeState.Discharging; } }
        }

        private NotifyIcon trayIcon;
        private System.Threading.Timer monitorTimer;
        private Control uiControl;
        private List<LogiDevice> activeDevices = new List<LogiDevice>();

        // 电压合理性下限 (mV)：锂电池放电到 3.3V 即强制关机，物理上不可能更低还在报数。
        // 低于此阈值的电压读数判定为设备已关机/离线 (dongle 仍回包但电压为失效残留值，如 5mV)，
        // 标记 Disconnected，文案显示 "Disconnected"，不参与低电量警报、托盘图标与历史记录。
        private const int VoltageOfflineFloorMv = 3000;

        // Centurion 协议哨兵特征码。PRO X 2 LIGHTSPEED (PID 0x0af7) 等较新罗技耳机不走 HID++，
        // 而是用 Logitech 私有 Centurion 协议读电量：端点 usagePage 0xFFA0、报告 ID 0x51、64 字节帧。
        // 这是 G HUB 实际使用的通道。协议依据开源项目 HeadsetControl (GPL-2.0) 复刻。
        // 用一个不与任何真实 HID++ 特征码冲突的哨兵值标记此类设备，使其复用现有的探测/缓存/轮询机制，
        // 同时在 TryReadDeviceBattery 与 ProbeAndGetDeviceInfo 里分流到 Centurion 收发路径。
        private const int FEATURE_CENTURION = 0xCE17;

        // HID++ 1.0 哨兵特征码。较老的优联 (Unifying) 鼠标 (如 Performance MX、M705、M510 等) 不支持 HID++ 2.0 特征，
        // 电量通过接收器的短报告端点 (usagePage 0xFF00 / usage 0x01 / 报告 ID 0x10, 7 字节) 读寄存器 0x07。
        // 寄存器 0x07 的编码依据开源项目 Solaar：data[0] 为 1/3/5/7 四档电量，data[1] 为充电状态。
        // 同样用哨兵值复用探测/缓存/轮询机制；DeviceIndex 记录接收器槽位 (1..6)。
        private const int FEATURE_HIDPP10 = 0xCE10;
        private const int HIDPP10_REG_BATTERY_STATUS = 0x07;
        private const int CENTURION_FRAME = 64;       // Centurion 帧固定 64 字节
        private const byte CENTURION_REPORT_ID = 0x51; // 端点声明的输出/输入报告 ID
        private const int HIDPP_SHORT_REPORT_LEN = 7;
        private const int HIDPP_LONG_REPORT_LEN = 20;
        private const byte HIDPP_SHORT_REPORT_ID = 0x10;
        private const byte HIDPP_LONG_REPORT_ID = 0x11;
        private const byte HIDPP_SOFTWARE_ID = 0x0B;

        // 断连去抖：原始读数判为断连需连续确认这么多轮才真正置 Disconnected，
        // 滤掉无线设备 (如 G903) 唤醒瞬间单帧电压脏读 (≈0) 造成的“假断连→误报 0% 低电量”。
        private const int DisconnectConfirmRounds = 2;

        // 用户配置：是否在托盘浮窗中显示电压 (mV)。仅电压型特征 0x1F20/0x1001 有数据，持久化到 config.json
        private bool showVoltage = false;
        private MenuItem showVoltageMenuItem;

        // 用户配置：低电量警报阈值 (百分比)，电量 <= 此值且放电时触发气泡警报。持久化到 config.json
        private int lowBatteryThreshold = 8;
        private MenuItem thresholdMenuItem;

        // 用户配置：是否写出 battery_debug.log 调试日志。release 默认关闭，排障时再开。持久化到 config.json
        // static：因为 LogDebug 是静态方法、且在 LoadConfig 之前就会被 Main 调用，需要尽早确定
        private static bool debugEnabled = false;
        private MenuItem debugMenuItem;

        // 用户配置：电量轮询间隔 (秒)，合法区间 5..3600，默认 60。持久化到 config.json
        private int pollIntervalSec = 60;
        private MenuItem pollIntervalMenuItem;

        // 用户配置：是否记录电量历史到 battery_history.csv。默认关闭，按需开启。持久化到 config.json
        // 每次采样追加一行：时间、设备显示名、型号名、电量%、电压mV、充电状态。
        private bool historyEnabled = false;
        private MenuItem historyMenuItem;

        // 当前正在探测的接口短标识 (如 "pid_c539 mi_02 col02")，供底层收发日志标注归属。
        // 探测在单线程内顺序执行，用实例字段贯穿即可，免去给每个协议方法都加参数。
        private string probeTag = "";

        // 当前 handle 端点的 HID 报告长度 (字节)，由 caps 决定。Windows HID 驱动要求写/读缓冲
        // 必须严格等于端点的 output/inputReportByteLength，否则 WriteFile 报 err=87 直接失败。
        // 不同设备不同：G933 控制端点=20，PRO X 2 (0xFF13)=62。探测/轮询两条路径打开 handle、
        // 取 caps 后写入这对字段，SendHidpp 据此分配缓冲。同 probeTag，收发是单线程顺序执行，
        // 用实例字段贯穿即可。默认 20 作为回退 (caps 取不到或返回 0 时)。
        private int curOutReportLen = 20;
        private int curInReportLen = 20;

        // 从已打开的 handle 取报告长度写入 curOut/InReportLen；取不到则回退 20。
        private void SetReportLengthsFromHandle(IntPtr handle)
        {
            curOutReportLen = 20;
            curInReportLen = 20;
            IntPtr preparsed;
            if (!HidD_GetPreparsedData(handle, out preparsed)) return;
            try
            {
                HIDP_CAPS caps = new HIDP_CAPS();
                if (HidP_GetCaps(preparsed, ref caps) >= 0)
                {
                    if (caps.outputReportByteLength > 0) curOutReportLen = caps.outputReportByteLength;
                    if (caps.inputReportByteLength > 0) curInReportLen = caps.inputReportByteLength;
                }
            }
            finally
            {
                HidD_FreePreparsedData(preparsed);
            }
        }

        private bool SupportsHidppShortReport()
        {
            return curOutReportLen >= HIDPP_SHORT_REPORT_LEN && curInReportLen >= HIDPP_SHORT_REPORT_LEN;
        }

        private bool SupportsHidppLongReport()
        {
            return curOutReportLen >= HIDPP_LONG_REPORT_LEN && curInReportLen >= HIDPP_LONG_REPORT_LEN;
        }

        private string DescribeHidppReportSupport()
        {
            if (SupportsHidppLongReport())
            {
                return "支持 HID++ long report 0x11 / 20 bytes";
            }
            if (SupportsHidppShortReport())
            {
                return "仅支持 HID++ short report 0x10 / 7 bytes";
            }
            return "不支持 HID++ short 0x10 / 7 bytes 或 long 0x11 / 20 bytes";
        }

        // 探测结果缓存：设备路径 -> 已探明的通道/特征/型号名。
        // 探测 (通道测活 + 特征发现 + 读型号名) 很昂贵 (鼠标唤醒可达数百 ms、空槽位要等满超时)，
        // 而这些信息一旦确定就不会变。**持久化到 config.json 的 devices 段**：首轮探明后写盘，
        // 启动时加载回来。之后 (含重启) 直接按记录的端口/通道读电量，永不再探测——
        // 即便设备休眠读不到，端口仍是对的，唤醒后自然就读上了。
        // (JavaScriptSerializer 需公有属性才能序列化)
        public class ProbeInfo
        {
            public string FullName { get; set; }   // 设备完整型号名 (HID++ 0x0005 原始返回)
            public string Alias { get; set; }      // 用户自定义别名；为空则显示用 FullName
            public bool Ignored { get; set; }      // 用户忽略/隐藏该设备；保留缓存以便恢复
            public string FeatureId { get; set; }  // 十六进制字符串如 "0x1001"，便于手动查看
            public int FeatureIndex { get; set; }
            public int DeviceIndex { get; set; }
        }
        private Dictionary<string, ProbeInfo> probeCache = new Dictionary<string, ProbeInfo>(StringComparer.OrdinalIgnoreCase);
        private const string ProbeCacheChildSuffix = " dev_";
        private const string ProbeTagNodeSuffix = " node_";
        private Dictionary<string, HashSet<int>> receiverChildSlotHints = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

        // 结构性永久跳过集。这些接口因描述符决定 (打不开/非控制端点/不收长报告)
        // 永远不可能是有效设备，首轮判定后记入，以后枚举直接跳过，连 CreateFile 都不做。
        // 与 probeCache 一样，设备拔出 (路径从枚举消失) 时清除，以防同口插入新设备时被误跳。
        private HashSet<string> skipPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ==========================================
        // --- 多语言 (i18n) ---
        // ==========================================
        // 界面语言："zh" 或 "en"。默认跟随系统区域 (中文系统 zh，其余 en)，config.json 的 language 字段可覆盖。
        // 只在内存里建中英两份翻译表，零外部依赖，契合单文件编译。
        private string language = "zh";
        private MenuItem languageMenuItem;

        // 开机自启菜单项。Checked 状态实时读注册表 (HKCU Run 键)，不持久化到 config.json，
        // 避免 config 与注册表两边状态不一致——注册表本身就是唯一真相源。
        private MenuItem autoStartMenuItem;

        // 翻译表：键 -> (zh, en)。面向用户的 UI 文案统一走 L(key) 取当前语言文本。
        // 调试日志 (LogDebug) 不翻译，仍用中文。
        private static readonly Dictionary<string, string[]> TRANS = new Dictionary<string, string[]>
        {
            // 菜单项
            { "menu_check_now",   new[] { "立即检测", "Check Now" } },
            { "menu_set_alias",   new[] { "设置别名", "Set Alias" } },
            { "menu_ignore_devices", new[] { "忽略设备...", "Ignore Devices..." } },
            { "menu_threshold",   new[] { "低电量阈值 ({0}%)", "Low Battery Threshold ({0}%)" } },
            { "menu_interval",    new[] { "轮询间隔 ({0}s)", "Poll Interval ({0}s)" } },
            { "menu_show_voltage",new[] { "显示电压", "Show Voltage" } },
            { "menu_debug_log",   new[] { "调试日志", "Debug Log" } },
            { "menu_history",     new[] { "电量历史记录", "Battery History Log" } },
            { "menu_autostart",   new[] { "开机启动", "Start with Windows" } },
            { "menu_language",    new[] { "语言: 中文", "Language: English" } },
            { "menu_about",       new[] { "关于", "About" } },
            { "menu_exit",        new[] { "退出", "Exit" } },
            // 托盘悬浮文字
            { "tray_searching",   new[] { "罗技电量监控: 正在寻找罗技设备...", "Logi BatMon: searching for devices..." } },
            { "tray_no_device",   new[] { "罗技电量监控: 未连接设备", "Logi BatMon: no device connected" } },
            // 通知气泡
            { "bal_connected_title", new[] { "设备已连接", "Device Connected" } },
            { "bal_connected_body",  new[] { "成功连上您的 {0}！\n当前电量: {1}% [{2}]", "Connected to {0}!\nBattery: {1}% [{2}]" } },
            { "bal_reconnected_title", new[] { "设备已重新连接", "Device Reconnected" } },
            { "bal_reconnected_body",  new[] { "{0} 已恢复连接。\n当前电量: {1}% [{2}]", "{0} is back online.\nBattery: {1}% [{2}]" } },
            { "bal_low_title",       new[] { "{0} 低电量警报", "{0} Low Battery" } },
            { "bal_low_body",        new[] { "电量已跌至 {0}%！\n请及时接入充电器，以防关机。", "Battery dropped to {0}%!\nPlease charge soon to avoid shutdown." } },
            { "bal_full_title",      new[] { "{0} 已充满", "{0} Fully Charged" } },
            { "bal_full_body",       new[] { "{0} 已充满电，可以拔下充电线了。", "{0} is fully charged. You can unplug it now." } },
            { "bal_custom_table_title", new[] { "电压映射表已自定义", "Custom Voltage Table Loaded" } },
            { "bal_custom_table_body",  new[] { "已加载您自定义的电压映射表。\n如需恢复默认，删除 config.json 中的 voltageTable 字段即可。", "Your custom voltage mapping table is active.\nRemove the voltageTable field from config.json to restore defaults." } },
            { "status_charging",     new[] { "充电中 (⚡)", "Charging (⚡)" } },
            { "status_discharging",  new[] { "放电中 (🔋)", "Discharging (🔋)" } },
            { "status_full",         new[] { "已充满 (🔌)", "Fully Charged (🔌)" } },
            { "status_fault",        new[] { "充电异常 (⚠)", "Charging Fault (⚠)" } },
            { "status_disconnected", new[] { "已断开", "Disconnected" } },
            // 别名对话框
            { "alias_none_title", new[] { "设置别名", "Set Alias" } },
            { "alias_none_body",  new[] { "当前没有已连接的罗技设备。\n请先确保设备已连接并被检测到。", "No Logitech device connected.\nPlease make sure a device is connected and detected first." } },
            { "alias_prompt",     new[] { "设备型号: {0}\n\n请输入别名 (留空则恢复使用完整型号名):", "Device: {0}\n\nEnter an alias (leave blank to restore the full model name):" } },
            // 忽略设备对话框
            { "ignore_title",     new[] { "忽略设备", "Ignore Devices" } },
            { "ignore_prompt",    new[] { "勾选要隐藏的设备（不显示在托盘电量列表中，仍保留探测缓存）：", "Check devices to hide (they will not appear in the tray battery list; their cache entry is kept):" } },
            { "ignore_none_body", new[] { "尚未发现任何罗技设备。\n请先连接设备并等待一次检测。", "No Logitech devices discovered yet.\nConnect a device and wait for one scan." } },
            // 阈值对话框
            { "threshold_title",  new[] { "设置低电量阈值", "Set Low Battery Threshold" } },
            { "threshold_prompt", new[] { "请输入低电量警报阈值 (1-99 的整数百分比):\n当设备电量 <= 此值且处于放电状态时，弹出气泡警报。", "Enter the low battery alert threshold (integer 1-99 %):\nA balloon alert pops when a device is discharging at or below this level." } },
            { "threshold_invalid",new[] { "请输入 1 到 99 之间的整数。", "Please enter an integer between 1 and 99." } },
            // 轮询间隔对话框
            { "interval_title",   new[] { "设置轮询间隔", "Set Poll Interval" } },
            { "interval_prompt",  new[] { "请输入电量轮询间隔 (5-3600 的整数秒):\n间隔越短越实时，越长越省电。默认 60 秒。", "Enter the battery poll interval (integer 5-3600 seconds):\nShorter is more responsive, longer saves power. Default 60s." } },
            { "interval_invalid", new[] { "请输入 5 到 3600 之间的整数 (秒)。", "Please enter an integer between 5 and 3600 (seconds)." } },
            // 通用按钮
            { "btn_ok",     new[] { "确定", "OK" } },
            { "btn_cancel", new[] { "取消", "Cancel" } },
            // 关于
            { "about_title", new[] { "关于", "About" } },
            { "about_body",  new[] {
                "LogitechBatteryMonitor v{0}\n\n- 体积：~45 KB 原生编译\n- 协议：罗技 HID++ 2.0 与 Centurion (PRO X 2 等)\n- 功能：纯后台运行、动态电池图标、连接/重连弹窗、低电量提醒、开机启动\n- 多设备、别名、可配置阈值与轮询间隔、中英双语\n\n协议实现参考开源项目 g-web 与 HeadsetControl，特此致谢。",
                "LogitechBatteryMonitor v{0}\n\n- Size: ~45 KB native build\n- Protocol: Logitech HID++ 2.0 and Centurion (PRO X 2, etc.)\n- Features: background service, dynamic battery icon, connect/reconnect popup, low-battery alert, launch on startup\n- Multi-device, aliases, configurable threshold & poll interval, EN/中文\n\nProtocol implementation derived from the open-source g-web and HeadsetControl projects. Many thanks." } },
        };

        // 取当前语言的文案；支持 string.Format 占位符。键缺失时回退键名本身，便于发现遗漏。
        private string L(string key, params object[] args)
        {
            string[] pair;
            string s = TRANS.TryGetValue(key, out pair) ? pair[language == "en" ? 1 : 0] : key;
            return (args != null && args.Length > 0) ? string.Format(s, args) : s;
        }

        [STAThread]
        static void Main()
        {
            try
            {
                // 在任何 LogDebug 之前先轻量读取 config.json 里的 debugEnabled 开关。
                // 否则启动横幅会在开关被加载前就尝试写盘。
                PeekDebugFlag();
                LogDebug("=== 应用程序启动 ===");
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new Program());
            }
            catch (Exception ex)
            {
                LogDebug("应用程序在 Main 发生崩溃: " + ex.ToString());
            }
        }

        public Program()
        {
            // 实例化隐藏控件并强制创建窗口句柄，作为跨线程 UI 派发器 (供后台线程 BeginInvoke 回 UI 线程)
            uiControl = new Control();
            IntPtr forceHandle = uiControl.Handle;

            // 默认语言跟随系统区域：中文系统用 zh，其余 en。config.json 的 language 字段可覆盖。
            language = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? "zh" : "en";

            // 启动即加载统一配置文件 (别名表 + 界面设置)
            LoadConfig();

            // 若开机启动已开启，用当前 exe 路径刷新注册表值，使其在 exe 被移动后自愈
            RefreshAutoStartPathIfEnabled();

            // 1. 初始化系统托盘
            trayIcon = new NotifyIcon()
            {
                Icon = CreateStaticIcon(Color.Gray), // 默认置灰未连接图标
                Text = L("tray_searching"),
                ContextMenu = BuildContextMenu(),
                Visible = true
            };

            trayIcon.DoubleClick += (s, e) => OnForceCheck(s, e);

            // 2. 启动检测定时器：首次延迟 1 秒快速探测，之后按用户配置的间隔轮询
            monitorTimer = new System.Threading.Timer(OnPollTimer, null, 1000, pollIntervalSec * 1000);
        }

        private void OnPollTimer(object state)
        {
            if (uiControl == null || !uiControl.IsHandleCreated) return;
            
            // 用 BeginInvoke 把轮询派回 UI 线程执行，保证线程安全
            uiControl.BeginInvoke(new Action(() =>
            {
                try
                {
                    PollBatteryStatus();
                }
                catch (Exception ex)
                {
                    LogDebug("轮询电量时发生异常: " + ex.ToString());
                }
            }));
        }

        private void PollBatteryStatus()
        {
            LogDebug("--- 开始轮询设备电量 ---");

            // 1. 扫描当前连接的所有支持协议的罗技设备
            List<LogiDevice> scannedDevices = FindAllLogitechHidppDevices();

            // 2. 对比状态，同步与合并设备会话
            List<LogiDevice> nextActiveDevices = new List<LogiDevice>();

            foreach (var scan in scannedDevices)
            {
                // 寻找之前是否已经存在此设备
                LogiDevice existing = activeDevices.Find(d => !string.IsNullOrEmpty(d.Tag) && d.Tag.Equals(scan.Tag, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    existing = activeDevices.Find(d => d.DevicePath.Equals(scan.DevicePath, StringComparison.OrdinalIgnoreCase) && d.DeviceIndex == scan.DeviceIndex);
                }
                if (existing != null)
                {
                    scan.InitialNotified = existing.InitialNotified;
                    scan.LowBatteryNotified = existing.LowBatteryNotified;
                    scan.FailCount = existing.FailCount;
                    // 充电态跨轮延续：上一轮是否在充电、充满提醒是否已弹，都从 existing 继承，
                    // 否则每轮 new 的 scan 都把它们重置，导致“充电中→充满”跳变检测不到、或满电时每轮重复弹。
                    scan.WasCharging = existing.WasCharging;
                    scan.FullNotified = existing.FullNotified;
                    // 断连状态需跨轮延续：上一轮确认的断连状态、连续断连计数、以及“曾断连”标志
                    // 都从 existing 继承。WasDisconnected 必须继承——否则每轮 new 的 scan 都把它重置为
                    // false，导致“断连→恢复”跳变在恢复那一轮检测不到，重连提示不弹 (关机→开机场景)。
                    scan.Disconnected = existing.Disconnected;
                    scan.DisconnectStreak = existing.DisconnectStreak;
                    scan.WasDisconnected = existing.WasDisconnected;
                }

                // 读写采样
                if (TryReadDeviceBattery(scan))
                {
                    scan.FailCount = 0;

                    // 断连去抖：单帧原始判断 RawDisconnected 不直接采信，连续达到阈值才确认为 Disconnected。
                    // 这样可滤掉无线鼠标 (如 G903) 从休眠唤醒时第一帧电压脏读 (≈0mV) 造成的假断连，
                    // 避免误报“0% 低电量”和“断开→重连”闪烁。恢复正常读数则立即清零、解除断连。
                    if (scan.RawDisconnected)
                    {
                        // 本帧原始判为断连 (电压低于物理下限的失效读数)。连续达到阈值才确认 Disconnected。
                        // 单帧脏读 (尚未确认) 期间不必沿用上一帧好值：展示/通知/历史均按 Offline
                        // (=Disconnected || RawDisconnected) 拦截，脏读帧只会短暂显示“已断开🔌”，下一帧
                        // 有效读数即恢复。代价是唤醒瞬间托盘可能闪一下断连，换来逻辑简单、不依赖 existing。
                        scan.DisconnectStreak++;
                        scan.Disconnected = scan.DisconnectStreak >= DisconnectConfirmRounds;
                    }
                    else
                    {
                        scan.DisconnectStreak = 0;
                        scan.Disconnected = false;
                    }

                    nextActiveDevices.Add(scan);
                }
                else
                {
                    // 读写失败时提供连续 2 次缓冲，防止无线网卡断连等瞬间抖动导致托盘闪烁
                    if (existing != null)
                    {
                        existing.FailCount++;
                        if (existing.FailCount <= 2)
                        {
                            LogDebug("  -> [" + existing.DeviceName + "] 采样失败，启用抖动防抖保留一次.");
                            nextActiveDevices.Add(existing);
                        }
                    }
                }
            }

            activeDevices = nextActiveDevices;

            // 3. 若开启电量历史，把本轮成功采样的设备各追加一行到 CSV
            if (historyEnabled)
            {
                AppendBatteryHistory(nextActiveDevices);
            }

            // 4. 处理通知派发与托盘 UI 刷新
            ProcessNotificationsAndUI();
        }

        // 电量历史文件路径 (与 exe 同目录)
        private static string HistoryFilePath
        {
            get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "battery_history.csv"); }
        }

        // 当前电量历史 CSV 的表头 (列格式)。改列时改这里，旧文件会被自动归档迁移。
        private const string HistoryCsvHeader = "timestamp,name,percent,voltage_mV,status";

        // 把本轮采样追加到 battery_history.csv。每台设备一行：
        // 时间, 显示名, 电量%, 电压mV, 状态(Charging/Discharging)。
        // 文件不存在时先写 UTF-8 BOM + 表头 (BOM 让 Excel 正确识别中文)。仅 historyEnabled 时调用。
        private void AppendBatteryHistory(List<LogiDevice> devices)
        {
            if (devices == null || devices.Count == 0) return;
            try
            {
                string path = HistoryFilePath;

                // 表头兼容：若已存在的 CSV 首行与当前列格式不一致 (旧版本写的、列数不同)，
                // 直接追加会造成列错位。把旧文件改名归档 (battery_history.<时间戳>.old.csv)，
                // 随后按新格式重建，避免新旧列混在同一文件里。
                if (System.IO.File.Exists(path) && !HistoryHeaderMatches(path))
                {
                    string archive = System.IO.Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory,
                        "battery_history." + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".old.csv");
                    try
                    {
                        System.IO.File.Move(path, archive);
                        LogDebug("电量历史表头已变更，旧文件归档为 " + System.IO.Path.GetFileName(archive));
                    }
                    catch (Exception mex)
                    {
                        // 归档失败 (如旧文件被占用)：不强行追加错位数据，本轮跳过写历史
                        LogDebug("旧电量历史归档失败，本轮跳过写入: " + mex.Message);
                        return;
                    }
                }

                bool isNew = !System.IO.File.Exists(path);
                var sb = new System.Text.StringBuilder();
                if (isNew)
                {
                    sb.Append(HistoryCsvHeader).Append("\r\n");
                }
                string now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                foreach (var dev in devices)
                {
                    if (dev.Offline) continue; // 断连/本帧脏读的失效 0%/电压不写入历史，避免污染标定曲线
                    sb.Append(now).Append(',')
                      .Append(CsvField(dev.DeviceName)).Append(',')
                      .Append(dev.Soc).Append(',')
                      .Append(dev.Voltage).Append(',')
                      .Append(ChargeCsvToken(dev.Charge))
                      .Append("\r\n");
                }
                if (isNew)
                {
                    // 带 BOM 写入，确保 Excel 按 UTF-8 解析中文显示名/型号名
                    System.IO.File.WriteAllText(path, sb.ToString(), new System.Text.UTF8Encoding(true));
                }
                else
                {
                    System.IO.File.AppendAllText(path, sb.ToString(), new System.Text.UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                LogDebug("写入电量历史失败: " + ex.Message);
            }
        }

        // 读取已存在 CSV 的首行，判断是否与当前表头一致 (忽略可能的 UTF-8 BOM 与首尾空白)。
        // 读失败时保守返回 true (不触发归档，避免误删用户数据)。
        private static bool HistoryHeaderMatches(string path)
        {
            try
            {
                string first;
                using (var sr = new System.IO.StreamReader(path, System.Text.Encoding.UTF8, true))
                {
                    first = sr.ReadLine();
                }
                if (first == null) return true; // 空文件，按新文件处理即可，不归档
                first = first.TrimStart('﻿').Trim();
                return string.Equals(first, HistoryCsvHeader, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true; // 读不出来就不归档，保守起见
            }
        }

        // CSV 字段转义：含逗号/引号/换行时用双引号包裹，内部引号翻倍
        private static string CsvField(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOf(',') >= 0 || s.IndexOf('"') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0)
            {
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            }
            return s;
        }

        private bool TryReadDeviceBattery(LogiDevice dev)
        {
            IntPtr handle = CreateFile(dev.DevicePath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle == new IntPtr(-1))
            {
                return false;
            }

            // 轮询期独立打开 handle，和探测期不共享，必须自己取一次报告长度。
            // 否则会沿用上一台设备的长度，给本设备发错长度的缓冲 → WriteFile err=87 读不到。
            SetReportLengthsFromHandle(handle);

            try
            {
                // Centurion 设备 (PRO X 2 等)：走私有 0x51/64字节协议，不走 HID++
                if (dev.FeatureId == FEATURE_CENTURION)
                {
                    return ReadCenturionBattery(handle, dev);
                }

                // HID++ 1.0 老款优联鼠标：走接收器短报告端点读寄存器 0x07
                if (dev.FeatureId == FEATURE_HIDPP10)
                {
                    return ReadHidpp10Battery(handle, dev);
                }

                // 1004 协议读电量用 Function 0x01，其余特征用 Function 0x00 (SendHidpp 内部会 <<4)
                int func = dev.FeatureId == 0x1004 ? 0x01 : 0x00;
                byte[] response = SendHidpp(handle, dev.DeviceIndex, dev.FeatureIndex, func, 1500, true);
                if (response == null || IsHidppErrorResponse(response))
                {
                    if (!TryRefreshBatteryFeatureMapping(handle, dev))
                    {
                        return false;
                    }

                    func = dev.FeatureId == 0x1004 ? 0x01 : 0x00;
                    response = SendHidpp(handle, dev.DeviceIndex, dev.FeatureIndex, func, 1500, true);
                    if (response == null || IsHidppErrorResponse(response))
                    {
                        return false;
                    }
                }

                if (dev.FeatureId == 0x1F20)
                {
                    int voltage = (response[4] << 8) | response[5];
                    byte status = response[6];
                    dev.Voltage = voltage;
                    // 0x1F20 状态字节按位解析 (依据 g-web BatteryStatus1f20)：
                    //   bit3(0x08)=充电故障 bit2(0x04)=充电完成 bit1(0x02)=充电中 bit0(0x01)=放电
                    // 按特异性从高到低判断：故障 > 完成 > 充电 > 放电。满电时字节为 0x07，
                    // bit1 仍为 1，故必须先判 bit2 才能区分“已充满”与“充电中”。
                    if ((status & 0x08) != 0) dev.Charge = ChargeState.ChargingFault;
                    else if ((status & 0x04) != 0) dev.Charge = ChargeState.Full;
                    else if ((status & 0x02) != 0) dev.Charge = ChargeState.Charging;
                    else dev.Charge = ChargeState.Discharging;
                    dev.RawDisconnected = voltage < VoltageOfflineFloorMv; // 本帧原始判断；去抖确认在 PollBatteryStatus
                    dev.Soc = dev.RawDisconnected ? 0 : MapVoltageToSoc(voltage);
                }
                else if (dev.FeatureId == 0x1001)
                {
                    // BatteryVoltage：param0/param1 为电压(mV, 大端)，param2 为充电标志位
                    int voltage = (response[4] << 8) | response[5];
                    byte status = response[6];
                    dev.Voltage = voltage;
                    // 0x1001 (BatteryVoltage)：bit7 表示充电中 (与 Solaar 一致)。g-web 的
                    // BatteryStatus1001 未定义“充电完成”位，故此特征只区分充电/放电两态。
                    dev.Charge = (status & 0x80) != 0 ? ChargeState.Charging : ChargeState.Discharging;
                    dev.RawDisconnected = voltage < VoltageOfflineFloorMv; // 本帧原始判断；去抖确认在 PollBatteryStatus
                    dev.Soc = dev.RawDisconnected ? 0 : MapVoltageToSoc(voltage);
                }
                else if (dev.FeatureId == 0x1004)
                {
                    dev.Voltage = 0; // 百分比型特征无电压数据
                    dev.RawDisconnected = false; // 百分比型特征无电压失效问题
                    dev.Soc = response[4];
                    if (dev.Soc == 0)
                    {
                        byte level = response[5];
                        if (level == 8) dev.Soc = 100;
                        else if (level == 4) dev.Soc = 50;
                        else if (level == 2) dev.Soc = 15;
                        else dev.Soc = 5;
                    }
                    byte status = response[6];
                    // 0x1004：g-web BatteryStatus1000 — 0=放电 1=充电 2=快满 3=已充满。
                    // status==3 (Charged) 视为已充满，1/2 为充电中，其余放电。
                    dev.Charge = MapStatus1000(status);
                }
                else if (dev.FeatureId == 0x1000)
                {
                    dev.Voltage = 0; // 百分比型特征无电压数据
                    dev.RawDisconnected = false; // 百分比型特征无电压失效问题
                    dev.Soc = response[4];
                    byte status = response[6];
                    // 0x1000：同 BatteryStatus1000 语义，复用映射 (3=已充满，1/2=充电中，其余放电)
                    dev.Charge = MapStatus1000(status);
                }

                return true;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        private bool TryRefreshBatteryFeatureMapping(IntPtr handle, LogiDevice dev)
        {
            if (dev == null) return false;

            int[] batteryFeatures = new int[] { 0x1F20, 0x1004, 0x1001, 0x1000 };
            foreach (int fid in batteryFeatures)
            {
                int idx = QueryFeatureIndex(handle, dev.DeviceIndex, fid);
                if (idx <= 0)
                {
                    continue;
                }

                if (fid == dev.FeatureId && idx == dev.FeatureIndex)
                {
                    return false;
                }

                LogDebug("  -> [" + dev.DeviceName + "] 缓存特征失效，刷新为 0x" + fid.ToString("X") + " (索引 0x" + idx.ToString("X") + ")");
                dev.FeatureId = fid;
                dev.FeatureIndex = idx;

                ProbeInfo cached;
                if (!string.IsNullOrEmpty(dev.Tag) && probeCache.TryGetValue(dev.Tag, out cached) && cached != null)
                {
                    cached.FeatureId = FeatureIdToHex(fid);
                    cached.FeatureIndex = idx;
                    SaveConfig();
                }

                return true;
            }

            return false;
        }

        private List<LogiDevice> FindAllLogitechHidppDevices()
        {
            List<LogiDevice> list = new List<LogiDevice>();
            // 本轮枚举到的所有罗技接口短标签，用于结束后淘汰已拔出接口的 skipPaths 条目
            var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDeviceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);
            LogDebug("开始枚举系统中的 HID 设备...");

            IntPtr deviceInfoSet = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (deviceInfoSet == new IntPtr(-1))
            {
                LogDebug("SetupDiGetClassDevs 失败，错误码: " + Marshal.GetLastWin32Error());
                return list;
            }

            try
            {
                SP_DEVICE_INTERFACE_DATA interfaceData = new SP_DEVICE_INTERFACE_DATA();
                interfaceData.cbSize = (uint)Marshal.SizeOf(interfaceData);

                uint memberIndex = 0;
                while (SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref hidGuid, memberIndex++, ref interfaceData))
                {
                    uint requiredSize = 0;
                    SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref interfaceData, IntPtr.Zero, 0, ref requiredSize, IntPtr.Zero);

                    if (requiredSize == 0) continue;

                    IntPtr detailDataBuffer = Marshal.AllocHGlobal((int)requiredSize);
                    try
                    {
                        int cbSizeVal = IntPtr.Size == 8 ? 8 : (Marshal.SystemDefaultCharSize == 2 ? 6 : 5);
                        Marshal.WriteInt32(detailDataBuffer, cbSizeVal);

                        if (SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref interfaceData, detailDataBuffer, requiredSize, ref requiredSize, IntPtr.Zero))
                        {
                            IntPtr pDevicePath = new IntPtr(detailDataBuffer.ToInt64() + 4);
                            string path = Marshal.PtrToStringAuto(pDevicePath);

                            // 只处理罗技设备 (VID 0x046d)
                            if (path.IndexOf("vid_046d", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                if (!seenPaths.Add(path))
                                {
                                    continue; // 重复路径，静默忽略
                                }

                                // probeCache / skipPaths 均以短标签 (如 "pid_c539 mi_02 col02") 为键，
                                // 而非完整路径——既让 config 可读，又避免路径里的 & 被序列化转义成 &
                                string tag = ShortTagFromPath(path);
                                seenTags.Add(tag);

                                // 结构性跳过的接口 (非控制端点/打不开/不收长报告)：永久跳过，连 CreateFile 都免了
                                if (skipPaths.Contains(tag))
                                {
                                    continue;
                                }

                                // 已成功探明的设备：先复用记住的通道/特征。
                                // 旧版配置键没有 node_ 后缀，先迁移到当前带 node_ 的键，保证休眠设备/别名不丢。
                                MigrateLegacyProbeCacheEntry(tag);
                                // 若这是接收器子设备端点 (同一接口下可能挂多个 child)，复用后仍继续探测缺失的通道。
                                var cachedEntries = GetProbeCacheEntriesForTag(tag);
                                bool mayHaveMoreChildren = false;
                                if (cachedEntries.Count > 0)
                                {
                                    foreach (var cachedEntry in cachedEntries)
                                    {
                                        ProbeInfo cached = cachedEntry.Value;
                                        if (cached == null) continue;
                                        if (cached.Ignored)
                                        {
                                            seenDeviceKeys.Add(cachedEntry.Key);
                                            continue; // 被忽略的设备不加入本轮扫描
                                        }
                                        if (seenDeviceKeys.Add(cachedEntry.Key))
                                        {
                                            list.Add(new LogiDevice()
                                            {
                                                DevicePath = path,
                                                Tag = cachedEntry.Key,
                                                FeatureId = ParseFeatureId(cached.FeatureId),
                                                FeatureIndex = cached.FeatureIndex,
                                                DeviceIndex = cached.DeviceIndex,
                                                FullName = cached.FullName,
                                                DeviceName = DisplayNameOf(cached)
                                            });
                                        }
                                        if (cached.DeviceIndex != 0xFF) mayHaveMoreChildren = true;
                                    }
                                    if (!mayHaveMoreChildren)
                                    {
                                        continue;
                                    }
                                }

                                probeTag = tag;
                                LogDebug("接口 [" + probeTag + "]");
                                var knownDeviceIndices = new HashSet<int>();
                                foreach (var cachedEntry in cachedEntries)
                                {
                                    if (cachedEntry.Value != null) knownDeviceIndices.Add(cachedEntry.Value.DeviceIndex);
                                }

                                bool cacheChanged = false;
                                while (true)
                                {
                                    int featureId = 0;
                                    int featureIndex = 0;
                                    int deviceIndex = 0xFF;
                                    string deviceName = null;
                                    int probeResult = ProbeAndGetDeviceInfo(path, knownDeviceIndices, out featureId, out featureIndex, out deviceIndex, out deviceName);

                                    if (probeResult == PROBE_SKIP)
                                    {
                                        // 结构性不可用，记入永久跳过集，以后不再探测此接口；
                                        // 本轮若已发现设备则不永久跳过，避免后续连缓存都读不到
                                        if (cachedEntries.Count == 0 && !cacheChanged) skipPaths.Add(tag);
                                        break;
                                    }
                                    if (probeResult != PROBE_SUCCESS)
                                    {
                                        break;
                                    }

                                    ProbeInfo info = new ProbeInfo()
                                    {
                                        FeatureId = FeatureIdToHex(featureId),
                                        FeatureIndex = featureIndex,
                                        DeviceIndex = deviceIndex,
                                        FullName = deviceName
                                    };
                                    string cacheKey = MakeProbeCacheKey(tag, deviceIndex, cachedEntries.Count == 0 && deviceIndex == 0xFF);
                                    if (!seenDeviceKeys.Add(cacheKey))
                                    {
                                        break; // 探测返回已存在设备（非新子设备），避免死循环
                                    }
                                    probeCache[cacheKey] = info;
                                    cacheChanged = true;
                                    knownDeviceIndices.Add(deviceIndex);

                                    list.Add(new LogiDevice()
                                    {
                                        DevicePath = path,
                                        Tag = cacheKey,
                                        FeatureId = featureId,
                                        FeatureIndex = featureIndex,
                                        DeviceIndex = deviceIndex,
                                        FullName = deviceName,
                                        DeviceName = DisplayNameOf(info)
                                    });
                                    LogDebug("  √ 录入并记住位置 [" + DisplayNameOf(info) + "] 通道=" + deviceIndex + " 特征=0x" + featureId.ToString("X") + " (索引 0x" + featureIndex.ToString("X") + ")");

                                    if (deviceIndex == 0xFF)
                                    {
                                        break; // 直连/单设备端点至多 1 个设备
                                    }
                                }

                                if (cacheChanged)
                                {
                                    // 首次探明即持久化到 config.json，重启后直接按此读电量
                                    SaveConfig();
                                }
                                // PROBE_NO_BATTERY：控制端点连通但无电池 (如鼠标休眠假连通)，不缓存、不跳过，下轮重探
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailDataBuffer);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(deviceInfoSet);
            }

            // skipPaths 是会话级的结构性跳过集：本轮没枚举到的路径清掉，
            // 这样同一物理口下次插入新设备时会重新探测，不被旧条目误跳。
            // 注意：probeCache 是持久记忆，不在此淘汰——设备关机/休眠导致路径暂时消失时，
            // 仍要保留记住的端口位置，待其回来直接读电量。
            skipPaths.RemoveWhere(t => !seenTags.Contains(t));

            LogDebug("本次枚举结束，共成功识别到 " + list.Count + " 个有效罗技外设.");
            return list;
        }

        private int ProbeAndGetDeviceInfo(string path, HashSet<int> knownDeviceIndices, out int featureId, out int featureIndex, out int deviceIndex, out string deviceName)
        {
            featureId = 0;
            featureIndex = 0;
            deviceIndex = 0xFF;
            deviceName = "罗技设备";
            bool writeFailedStructural = false; // 当前请求所需报告格式不可用 标记，作用域需覆盖到方法末尾的 return
            int probeUsagePage = 0;             // 本端点的 HID usage page，供 Centurion 端点 (0xFFA0) 判定

            // 尝试以共享读写打开设备
            IntPtr handle = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle == new IntPtr(-1))
            {
                LogDebug("  跳过：无法打开 (错误码 " + Marshal.GetLastWin32Error() + "，多为被独占或键盘接口)");
                return PROBE_SKIP; // 打不开是结构性的 (键盘独占等)，永久跳过
            }

            try
            {
                // 1. 验证 Usage Page (必须是罗技专用的控制页面端点)
                IntPtr preparsedData;
                if (HidD_GetPreparsedData(handle, out preparsedData))
                {
                    HIDP_CAPS caps = new HIDP_CAPS();
                    if (HidP_GetCaps(preparsedData, ref caps) >= 0)
                    {
                        // 罗技 HID++ 控制端点都落在厂商自定义页段 0xFF00–0xFFFF。
                        // 旧代码只认 0xFF00/0xFF43，会漏掉 PRO X 2 的 0xFF13 控制端点。
                        bool isControlEndpoint = caps.usagePage >= 0xFF00 && caps.usagePage <= 0xFFFF;
                        // 报告长度因端点而异 (G933=20、PRO X 2=62)。收发缓冲必须严格等长，
                        // 否则 WriteFile 报 err=87。这里探测期取出，供本轮所有 SendHidpp 使用。
                        curOutReportLen = caps.outputReportByteLength > 0 ? caps.outputReportByteLength : 20;
                        curInReportLen = caps.inputReportByteLength > 0 ? caps.inputReportByteLength : 20;
                        LogDebug("  UsagePage=0x" + caps.usagePage.ToString("X") + " Usage=0x" + caps.usage.ToString("X")
                            + " outLen=" + curOutReportLen + " inLen=" + curInReportLen
                            + (isControlEndpoint ? " (HID++ 控制端点, " + DescribeHidppReportSupport() + ")" : " → 跳过：非控制端点"));
                        if (!isControlEndpoint)
                        {
                            HidD_FreePreparsedData(preparsedData);
                            return PROBE_SKIP; // 非控制端点由描述符决定，永久跳过
                        }
                        probeUsagePage = caps.usagePage;
                    }
                    else
                    {
                        LogDebug("  跳过：HidP_GetCaps 失败");
                        HidD_FreePreparsedData(preparsedData);
                        return PROBE_SKIP;
                    }
                    HidD_FreePreparsedData(preparsedData);
                }
                else
                {
                    LogDebug("  跳过：HidD_GetPreparsedData 失败");
                    return PROBE_SKIP;
                }

                // 1.4 HID++ 1.0 短报告端点 (outLen=7)：长报告 (0x11) 在此永远写失败，
                //     老款优联鼠标的寄存器读写与错误应答只走这个端点，单独探测。
                if (probeUsagePage == 0xFF00 && curOutReportLen == HIDPP_SHORT_REPORT_LEN && curInReportLen == HIDPP_SHORT_REPORT_LEN)
                {
                    int h10 = ProbeHidpp10(handle, path, knownDeviceIndices, out featureId, out featureIndex, out deviceIndex, out deviceName);
                    if (h10 == PROBE_SUCCESS)
                    {
                        return PROBE_SUCCESS;
                    }
                    // 未发现 HID++ 1.0 设备：继续走 HID++ 2.0 短报告路径，
                    // 避免把仅支持短报告的 2.0 设备误判为永久跳过。
                }

                // 1.5 Centurion 端点优先：PRO X 2 等设备的电量走私有 Centurion 协议 (usagePage 0xFFA0,
                //     报告 ID 0x51, 64B)，不走 HID++。在此端点上先试 Centurion 裸包电量读，成功则直接
                //     标记为哨兵特征 FEATURE_CENTURION 录入；不成功 (如该 0xFFA0 不是电量端点) 再走 HID++。
                if (probeUsagePage == 0xFFA0)
                {
                    LogiDevice probe = new LogiDevice();
                    if (ReadCenturionBattery(handle, probe))
                    {
                        featureId = FEATURE_CENTURION;
                        featureIndex = 1;       // 哨兵：>0 以满足缓存录入条件，Centurion 不用真实索引
                        deviceIndex = 0xFF;
                        LogDebug("  Centurion 端点电量读取成功 (电量 " + probe.Soc + "%"
                            + (probe.Disconnected ? "，当前关机/未连接" : "") + ") → 按 Centurion 设备录入");

                        System.Text.StringBuilder cn = new System.Text.StringBuilder(256);
                        if (HidD_GetProductString(handle, cn, 512))
                        {
                            string nm = cn.ToString().Trim();
                            if (!string.IsNullOrEmpty(nm)) deviceName = nm;
                        }
                        return PROBE_SUCCESS;
                    }
                    LogDebug("  Centurion 端点电量读取未成功，回退尝试 HID++");
                }

                // 2. 遍历可能的设备通道：优先按 receiver 短端点发现到的子通道顺序探测，再补齐 0..6 兜底。
                List<int> candidateChannels = BuildCandidateChannels(path);
                for (int ci = 0; ci < candidateChannels.Count; ci++)
                {
                    int channel = candidateChannels[ci];
                    int rtt;
                    int probe = CheckProtocolVersion(handle, channel, out rtt);

                    if (probe == PROBE_WRITE_FAILED)
                    {
                        // 当前请求所需报告格式在此端点上不可用，换通道也必然一样。
                        // 这是端点描述符决定的结构性属性，永不改变 → 标记为可永久跳过
                        LogDebug("  通道 " + channel + " 写入失败 → 当前端点不支持本次 HID++ 请求所需的报告格式，跳过该接口");
                        writeFailedStructural = true;
                        break;
                    }
                    if (probe == PROBE_NO_RESPONSE)
                    {
                        LogDebug("  通道 " + channel + " 无响应 (" + rtt + "ms，空槽位)");
                        continue;
                    }

                    LogDebug("  通道 " + channel + " 连通 (" + rtt + "ms) → 探测电池特征码");
                    deviceIndex = channel;

                    if (knownDeviceIndices != null && knownDeviceIndices.Contains(channel))
                    {
                        continue;
                    }

                    // 3. 在已确认连通的通道上，按优先级探测已知电池特征码：
                    //    0x1F20 (耳机电压) -> 0x1004 (UnifiedBattery 百分比) -> 0x1001 (鼠标电压) -> 0x1000 (旧版百分比)
                    int[] batteryFeatures = new int[] { 0x1F20, 0x1004, 0x1001, 0x1000 };
                    foreach (int fid in batteryFeatures)
                    {
                        int idx = QueryFeatureIndex(handle, channel, fid);
                        if (idx > 0)
                        {
                            featureId = fid;
                            featureIndex = idx;
                            LogDebug("    特征 0x" + fid.ToString("X") + " 支持 (索引 0x" + featureIndex.ToString("X") + ")");
                            break;
                        }
                        LogDebug("    特征 0x" + fid.ToString("X") + " 不支持");
                    }
                    if (featureId == 0)
                    {
                        LogDebug("    所有电池特征码均不支持");
                        if (channel == 0xFF)
                        {
                            if (curOutReportLen == HIDPP_SHORT_REPORT_LEN && curInReportLen == HIDPP_SHORT_REPORT_LEN)
                            {
                                DiscoverReceiverChildSlots(handle, path);
                            }
                            LogDebug("    通道 255 仅证明接收器根通道连通；继续探测子通道 0..6");
                            continue;
                        }
                    }
                    break; // 通道已连通，无需再试其它通道
                }

                if (featureId > 0 && featureIndex > 0)
                {
                    // 优先通过 HID++ 特征 0x0005 (DeviceName) 向设备本身查询真实型号名。
                    // 接收器场景下 HidD_GetProductString 只会返回接收器自己的 "USB Receiver"，
                    // 必须按 HID++ 协议问子设备本体才能拿到鼠标真名 (如 "G502 LIGHTSPEED")。
                    string hidppName = GetDeviceNameViaHidpp(handle, deviceIndex);
                    if (!string.IsNullOrEmpty(hidppName))
                    {
                        deviceName = hidppName.Trim(); // 默认保留完整型号名
                    }
                    else
                    {
                        // 回退方案：直连设备 (如耳机 0xFF) 的 USB 产品名通常就是真名
                        System.Text.StringBuilder sb = new System.Text.StringBuilder(256);
                        if (HidD_GetProductString(handle, sb, 512))
                        {
                            LogDebug("    型号名回退用 USB 产品名 (设备不支持 0x0005)");
                            deviceName = sb.ToString().Trim();
                        }
                    }
                    return PROBE_SUCCESS;
                }
            }
            catch (Exception ex)
            {
                LogDebug("  探测异常: " + ex.Message);
            }
            finally
            {
                CloseHandle(handle);
            }

            // 走到这里：端点能打开、是控制端点，但没读到电池。
            // 若是写失败 (结构性，端点不收长报告) → 可永久跳过；
            // 否则是控制端点连通但当前无电池数据 (如鼠标休眠的假连通) → 需后续重试，不缓存
            return writeFailedStructural ? PROBE_SKIP : PROBE_NO_BATTERY;
        }

        // ==========================================
        // --- HID++ 1.0 (老款优联鼠标) ---
        // ==========================================
        // 读一个 HID++ 1.0 短寄存器：发 10 <idx> 81 <reg> 00 00 00，应答为 10 <idx> 81 <reg> d0 d1 d2，
        // 错误应答为 10 <idx> 8F 81 <reg> <errcode> 00 (errcode 0x09 = 槽位设备当前未连接/休眠)。
        // 返回 1=成功 (data 为 7 字节应答)，2=错误应答 (errCode 有效)，0=超时无应答，-1=写失败。
        private int Hidpp10ReadRegister(IntPtr handle, int deviceIndex, int reg, int timeoutMs, out byte[] data, out int errCode)
        {
            data = null;
            errCode = 0;
            byte[] req = new byte[] { 0x10, (byte)deviceIndex, 0x81, (byte)reg, 0x00, 0x00, 0x00 };
            uint written;
            if (!WriteFile(handle, req, (uint)req.Length, out written, IntPtr.Zero) || written != req.Length)
            {
                if (!HidD_SetOutputReport(handle, req, (uint)req.Length)) return -1;
            }

            bool[] done = new bool[] { false }; // 本次调用专属标志，避免旧计时线程误取消后续调用的 IO
            ThreadPool.QueueUserWorkItem((state) =>
            {
                Thread.Sleep(timeoutMs);
                if (!done[0]) CancelIoEx(handle, IntPtr.Zero);
            });

            try
            {
                while (true)
                {
                    byte[] buf = new byte[7];
                    uint read;
                    if (!ReadFile(handle, buf, (uint)buf.Length, out read, IntPtr.Zero) || read < 7) return 0;
                    if (buf[0] != 0x10 || buf[1] != deviceIndex) continue; // 其它槽位/通知，忽略
                    if (buf[2] == 0x81 && buf[3] == reg) { data = buf; return 1; }
                    if (buf[2] == 0x8F && buf[3] == 0x81 && buf[4] == reg) { errCode = buf[5]; return 2; }
                }
            }
            finally
            {
                done[0] = true;
            }
        }

        // 探测短报告端点上的 HID++ 1.0 设备：逐槽位 (1..6) 读电量寄存器 0x07，
        // 第一个正常应答的槽位即为目标设备。
        private int ProbeHidpp10(IntPtr handle, string path, HashSet<int> knownDeviceIndices, out int featureId, out int featureIndex, out int deviceIndex, out string deviceName)
        {
            featureId = 0;
            featureIndex = 0;
            deviceIndex = 0xFF;
            deviceName = "罗技设备";
            bool sawOfflineSlot = false;
            int slotTimeout = (knownDeviceIndices != null && knownDeviceIndices.Count > 0) ? 400 : PROBE_TIMEOUT_MS;

            for (int slot = 1; slot <= 6; slot++)
            {
                if (knownDeviceIndices != null && knownDeviceIndices.Contains(slot))
                {
                    continue; // 已缓存槽位，跳过
                }
                byte[] data;
                int err;
                int r = Hidpp10ReadRegister(handle, slot, HIDPP10_REG_BATTERY_STATUS, slotTimeout, out data, out err);
                if (r == -1)
                {
                    LogDebug("  HID++ 1.0 短报告写入失败 → 跳过该接口");
                    return PROBE_SKIP;
                }
                if (r == 1)
                {
                    if (SupportsHidpp20Protocol(handle, slot))
                    {
                        LogDebug("  HID++ 1.0 槽位 " + slot + " 同时支持 HID++ 2.0，交由 2.0 路径处理");
                        continue;
                    }
                    LogDebug("  HID++ 1.0 槽位 " + slot + " 电量寄存器 0x07 应答 " + BitConverter.ToString(data));
                    featureId = FEATURE_HIDPP10;
                    featureIndex = 1; // 哨兵：>0 以满足缓存录入条件
                    deviceIndex = slot;
                    string name = GetHidpp10Name(handle, path, slot);
                    if (!string.IsNullOrEmpty(name)) deviceName = name;
                    return PROBE_SUCCESS;
                }
                if (r == 2 && err == 0x09)
                {
                    LogDebug("  HID++ 1.0 槽位 " + slot + " 已配对但当前未连接/休眠 (错误码 0x09)");
                    sawOfflineSlot = true;
                }
                else
                {
                    LogDebug("  HID++ 1.0 槽位 " + slot + (r == 2 ? " 错误码 0x" + err.ToString("X2") : " 无应答"));
                }
            }

            // 有槽位只是暂时离线 (鼠标休眠/关机)：不缓存，下轮重探；否则本端点没有 HID++ 1.0 设备
            return sawOfflineSlot ? PROBE_NO_BATTERY : PROBE_SKIP;
        }

        // 判断短报告端点上的槽位是否支持 HID++ 2.0（Root.GetProtocolVersion 正常应答）。
        // 2.0 设备即使也响应寄存器 0x07，也应交给 HID++ 2.0 路径读取，避免重复/低精度设备条目。
        private bool SupportsHidpp20Protocol(IntPtr handle, int deviceIndex)
        {
            int rtt;
            byte[] response = SendHidpp(handle, deviceIndex, 0x00, 0x01, PROBE_TIMEOUT_MS, true, out rtt);
            return response != null && response.Length >= 4
                && response[2] == 0x00 && (response[3] & 0xF0) == 0x10;
        }

        // 读取 HID++ 1.0 设备的名字：请求走短端点 (10 FF 83 B5 <0x40+slot-1>)，
        // 应答 (11 FF 83 B5 <sub> <len> <name...>) 出现在同接口的长报告端点上，需另开 handle 读取。
        // 长端点路径由短端点路径推导 (col01→col02，实例号 0000→0001)；推导失败或读不到则返回 null。
        private string GetHidpp10Name(IntPtr shortHandle, string shortPath, int slot)
        {
            IntPtr longHandle = new IntPtr(-1);
            try
            {
                string longPath = shortPath.Replace("&col01#", "&col02#");
                int p = longPath.LastIndexOf("&0000#", StringComparison.Ordinal);
                if (longPath == shortPath || p < 0) return null;
                longPath = longPath.Substring(0, p) + "&0001#" + longPath.Substring(p + 6);

                longHandle = CreateFile(longPath, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (longHandle == new IntPtr(-1)) return null;

                byte sub = (byte)(0x40 + slot - 1);
                byte[] req = new byte[] { 0x10, 0xFF, 0x83, 0xB5, sub, 0x00, 0x00 };
                uint written;
                if (!WriteFile(shortHandle, req, (uint)req.Length, out written, IntPtr.Zero)) return null;

                IntPtr lh = longHandle;
                bool[] done = new bool[] { false };
                ThreadPool.QueueUserWorkItem((state) =>
                {
                    Thread.Sleep(1000);
                    if (!done[0]) CancelIoEx(lh, IntPtr.Zero);
                });
                try
                {
                    while (true)
                    {
                        byte[] buf = new byte[20];
                        uint read;
                        if (!ReadFile(longHandle, buf, (uint)buf.Length, out read, IntPtr.Zero) || read < 7) return null;
                        if (buf[0] == 0x11 && buf[1] == 0xFF && buf[2] == 0x83 && buf[3] == 0xB5 && buf[4] == sub)
                        {
                            int len = Math.Min((int)buf[5], 14);
                            if (len <= 0) return null;
                            return System.Text.Encoding.ASCII.GetString(buf, 6, len).Trim();
                        }
                    }
                }
                finally
                {
                    done[0] = true;
                }
            }
            catch (Exception ex)
            {
                LogDebug("  HID++ 1.0 读取设备名异常: " + ex.Message);
                return null;
            }
            finally
            {
                if (longHandle != new IntPtr(-1)) CloseHandle(longHandle);
            }
        }

        // 轮询读取 HID++ 1.0 电量 (寄存器 0x07)。电量只有四档 (1/3/5/7)，按 Solaar 的近似取 5/20/50/90%。
        // 槽位离线/休眠 (错误 0x09 或无应答) 视为断连 (RawDisconnected)，沿用现有去抖。
        private bool ReadHidpp10Battery(IntPtr handle, LogiDevice dev)
        {
            byte[] data;
            int err;
            int r = Hidpp10ReadRegister(handle, dev.DeviceIndex, HIDPP10_REG_BATTERY_STATUS, 1500, out data, out err);
            if (r == -1) return false;

            bool slotChanged = false;
            if (r != 1)
            {
                // 记住的槽位没应答：设备可能换到了别的槽位，扫一遍其它未被占用的槽位
                HashSet<int> claimedSlots = new HashSet<int>();
                string baseTag = BaseTagFromProbeCacheKey(dev.Tag);
                foreach (var kv in probeCache)
                {
                    if (kv.Value == null) continue;
                    if (string.Equals(kv.Key, dev.Tag, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(BaseTagFromProbeCacheKey(kv.Key), baseTag, StringComparison.OrdinalIgnoreCase)) continue;
                    claimedSlots.Add(kv.Value.DeviceIndex);
                }

                for (int slot = 1; slot <= 6 && r != 1; slot++)
                {
                    if (slot == dev.DeviceIndex || claimedSlots.Contains(slot)) continue;
                    int e2;
                    byte[] d2;
                    if (Hidpp10ReadRegister(handle, slot, HIDPP10_REG_BATTERY_STATUS, 400, out d2, out e2) == 1)
                    {
                        dev.DeviceIndex = slot;
                        slotChanged = true;
                        data = d2;
                        r = 1;
                    }
                }
            }

            if (slotChanged)
            {
                ProbeInfo cached;
                if (!string.IsNullOrEmpty(dev.Tag) && probeCache.TryGetValue(dev.Tag, out cached) && cached != null)
                {
                    cached.DeviceIndex = dev.DeviceIndex;
                    SaveConfig();
                }
            }

            if (r != 1)
            {
                dev.Voltage = 0;
                dev.Soc = 0;
                dev.Charge = ChargeState.Discharging;
                dev.RawDisconnected = true;
                return true;
            }

            int level = data[4];
            int chg = data[5];
            dev.Voltage = 0;
            dev.RawDisconnected = false;
            dev.Soc = level >= 7 ? 90 : level >= 5 ? 50 : level >= 3 ? 20 : 5;
            // 依据 Solaar HID++ 1.0 battery status 位定义：0x21=充电中，0x22=已充满，其余按放电
            if ((chg & 0x22) == 0x22) dev.Charge = ChargeState.Full;
            else if ((chg & 0x21) == 0x21) dev.Charge = ChargeState.Charging;
            else dev.Charge = ChargeState.Discharging;
            return true;
        }

        // CheckProtocolVersion 的三态返回
        const int PROBE_WRITE_FAILED = -1; // 当前请求所需报告格式不可用
        const int PROBE_NO_RESPONSE = 0;   // 写出成功但无应答：空槽位/休眠
        const int PROBE_CONNECTED = 1;     // 通道连通

        // ProbeAndGetDeviceInfo 的三态返回，决定缓存策略
        const int PROBE_SKIP = -1;       // 结构性不可用 (打不开/非控制端点/所需报告格式不可用)：硬件描述符决定，永不变，可永久缓存路径直接跳过
        const int PROBE_NO_BATTERY = 0;  // 控制端点能通但没读到电池 (可能是设备休眠的假连通)：不缓存，每轮重探，保住唤醒发现
        const int PROBE_SUCCESS = 1;     // 成功读到电池特征：进 probeCache

        private int CheckProtocolVersion(IntPtr handle, int deviceIndex, out int rttMs)
        {
            // Root.GetProtocolVersion：特征索引 0x00，功能号 0x01。测活超时，空槽位到时放弃
            byte[] response = SendHidpp(handle, deviceIndex, 0x00, 0x01, PROBE_TIMEOUT_MS, true, out rttMs);
            if (response == null)
            {
                // 区分“写失败”与“写成功但读超时”：rttMs<0 约定为写失败
                return rttMs < 0 ? PROBE_WRITE_FAILED : PROBE_NO_RESPONSE;
            }
            // 子设备请求会在 func 高 4 位之外带 software-id 低 4 位，因此这里只看 func 高位即可。
            bool ok = (response[2] == 0x00 && (response[3] & 0xF0) == 0x10) || IsHidppErrorResponse(response);
            return ok ? PROBE_CONNECTED : PROBE_NO_RESPONSE;
        }

        private int QueryFeatureIndex(IntPtr handle, int deviceIndex, int featureId)
        {
            // Root(索引 0) func0 GetFeature，载荷为待查特征 ID 的高/低字节
            byte[] response = SendHidpp(handle, deviceIndex, 0x00, 0x00, PROBE_TIMEOUT_MS, true,
                (byte)((featureId >> 8) & 0xFF), (byte)(featureId & 0xFF));
            if (response == null) return 0; // 超时或无响应
            if (response[2] != 0x00 || (response[3] & 0xF0) != 0x00) return -1;
            int index = response[4];
            return index > 0 ? index : -1; // >0 表示支持，否则设备响应了但不支持该特征
        }

        // 通过 HID++ 特征 0x0005 (DeviceName) 向设备本体查询型号名。
        // 接收器 (Lightspeed/优联/Bolt) 下 HidD_GetProductString 只返回接收器自身的 "USB Receiver"，
        // 必须按协议问子设备才能拿到鼠标真名。流程: GetFeature(0x0005) 取索引 ->
        // func0 (getCount) 取名字长度 -> 循环 func1 (getName, 每次 16 字节) 拼接。
        private string GetDeviceNameViaHidpp(IntPtr handle, int deviceIndex)
        {
            try
            {
                // 1. 查询 0x0005 (DeviceName) 特征的索引
                int nameFeatureIndex = QueryFeatureIndex(handle, deviceIndex, 0x0005);
                if (nameFeatureIndex <= 0)
                {
                    return null; // 设备不支持 0x0005
                }

                // 2. func 0x00 (getDeviceNameCount) 读取名字总长度
                byte[] respLen = SendHidpp(handle, deviceIndex, nameFeatureIndex, 0x00, 800, true);
                if (respLen == null) return null;

                int nameLength = respLen[4]; // 缓冲首字节是 Report ID，数据区从 [4] 开始
                if (nameLength <= 0 || nameLength > 200) return null;
                if (!SupportsHidppLongReport())
                {
                    LogDebug("        -> [HID++ 0x0005] 设备名分片读取需要 long report 0x11 / 20 bytes，当前端点仅支持 short report 0x10 / 7 bytes");
                    return null;
                }

                // 3. 循环 func 0x01 (getDeviceName)，每次传入偏移量，回 16 字节
                byte[] nameBytes = new byte[nameLength];
                int filled = 0;
                while (filled < nameLength)
                {
                    byte[] respName = SendHidpp(handle, deviceIndex, nameFeatureIndex, 0x01, 800, (byte)filled);
                    if (respName == null) break;

                    int chunk = Math.Min(16, nameLength - filled);
                    for (int k = 0; k < chunk; k++)
                    {
                        nameBytes[filled + k] = respName[4 + k];
                    }
                    filled += chunk;
                }

                if (filled <= 0) return null;

                // ASCII 解码到第一个 0 终止符为止
                int realLen = 0;
                while (realLen < filled && nameBytes[realLen] != 0) realLen++;
                string name = System.Text.Encoding.ASCII.GetString(nameBytes, 0, realLen).Trim();
                return string.IsNullOrEmpty(name) ? null : name;
            }
            catch (Exception ex)
            {
                LogDebug("        -> [HID++ 0x0005 查询异常]: " + ex.Message);
                return null;
            }
        }

        private void ProcessNotificationsAndUI()
        {
            if (activeDevices.Count == 0)
            {
                // 与下方两处图标赋值一致：先存旧 Icon、换上新图标后再 Dispose，
                // 否则每一轮“无设备”轮询都会泄漏一个 Icon 的 GDI 句柄 (设备长期离线时会累积)。
                Icon oldIcon = trayIcon.Icon;
                trayIcon.Icon = CreateStaticIcon(Color.Gray);
                if (oldIcon != null && oldIcon != SystemIcons.Application)
                {
                    oldIcon.Dispose();
                }
                trayIcon.Text = L("tray_no_device");
                return;
            }

            // 0. 自定义电压表通知（每会话仅一次）
            if (usingCustomVoltageTable && !customTableNotified)
            {
                customTableNotified = true;
                trayIcon.ShowBalloonTip(4000, L("bal_custom_table_title"), L("bal_custom_table_body"), ToolTipIcon.Info);
            }

            // 1. 拼接托盘浮窗 Text：每台设备独占一行 (\r\n 换行)。
            //    注意：NotifyIcon.Text 在传统外壳下硬上限为 63 字符，超出会被截断。
            List<string> devInfos = new List<string>();
            int separatorBudget = activeDevices.Count > 1 ? (activeDevices.Count - 1) * 2 : 0;
            int perLineBudget = activeDevices.Count > 0 ? Math.Max(12, (63 - separatorBudget) / activeDevices.Count) : 63;
            foreach (var dev in activeDevices)
            {
                devInfos.Add(BuildTrayTooltipLine(dev, perLineBudget));
            }
            string trayText = string.Join("\r\n", devInfos.ToArray());
            if (trayText.Length > 63)
            {
                trayText = trayText.Substring(0, 60) + "...";
            }
            trayIcon.Text = trayText;

            // 2. 托盘电量图标：显示当前电量最吃紧的非充电设备
            //    断连设备(0%失效读数)不参与图标选择，否则会一直霸占红色 0% 电池图标。
            LogiDevice worstDevice = null;
            foreach (var dev in activeDevices)
            {
                if (dev.Offline)
                {
                    continue;
                }
                if (worstDevice == null)
                {
                    worstDevice = dev;
                }
                else
                {
                    // 优先选择处于放电状态的设备展示图标，如果都是放电或都是充电，则选择电量更低的那个
                    if (worstDevice.IsCharging && !dev.IsCharging)
                    {
                        worstDevice = dev;
                    }
                    else if (worstDevice.IsCharging == dev.IsCharging && dev.Soc < worstDevice.Soc)
                    {
                        worstDevice = dev;
                    }
                }
            }

            if (worstDevice != null)
            {
                Icon oldIcon = trayIcon.Icon;
                trayIcon.Icon = CreateBatteryIcon(worstDevice.Soc, worstDevice.Charge);
                if (oldIcon != null && oldIcon != SystemIcons.Application)
                {
                    oldIcon.Dispose();
                }
            }
            else
            {
                // 有设备条目但全部断连：显示灰色图标，而非停留在旧的 0% 红电池
                Icon oldIcon = trayIcon.Icon;
                trayIcon.Icon = CreateStaticIcon(Color.Gray);
                if (oldIcon != null && oldIcon != SystemIcons.Application)
                {
                    oldIcon.Dispose();
                }
            }

            // 3. 处理各设备的首次连接通知、断连→恢复重连提示与低电量警告
            foreach (var dev in activeDevices)
            {
                string statusStr = ChargeStatusText(dev.Charge);

                // 断连设备：不弹首次/重连/低电通知 (失效 0% 会误报)，仅记录本轮断连状态供下轮跳变检测。
                // 低电标志一并复位，避免恢复后立刻重复弹历史低电警报。
                if (dev.Disconnected)
                {
                    dev.WasDisconnected = true;
                    dev.LowBatteryNotified = false;
                    continue;
                }

                // 本帧脏读 (RawDisconnected 但尚未去抖确认 Disconnected)：电压低于物理下限 (如 257mV)，
                // 是无线设备唤醒瞬间的失效读数，本帧任何字段都不可信。整条跳过——不弹首次/重连/低电通知、
                // 不污染历史。关键：不动 InitialNotified (下一帧有效读数仍能正常弹“已连接”)，也不设
                // WasDisconnected (单帧脏读不算“断连”，避免误报重连)。覆盖设备硬消失→唤醒重现 (existing==null)
                // 时第一帧脏读同时误弹“已连接 0%”+“低电量 0%”的问题。
                if (dev.RawDisconnected)
                {
                    continue;
                }

                // 首次识别弹窗
                if (!dev.InitialNotified)
                {
                    trayIcon.ShowBalloonTip(3000, L("bal_connected_title"), L("bal_connected_body", dev.DeviceName, dev.Soc, statusStr), ToolTipIcon.Info);
                    dev.InitialNotified = true;
                }
                // 断连→恢复跳变：上一轮确认断连、本轮恢复正常读数，弹“已重新连接”提示
                else if (dev.WasDisconnected)
                {
                    trayIcon.ShowBalloonTip(3000, L("bal_reconnected_title"), L("bal_reconnected_body", dev.DeviceName, dev.Soc, statusStr), ToolTipIcon.Info);
                }
                dev.WasDisconnected = false;

                // 充电中→已充满跳变：上一轮在充电、本轮报已充满，弹一次充满提醒。
                // 用 WasCharging (仅 Charging 态，不含 Full) 判定跳变；FullNotified 防满电停留时每轮重复弹，
                // 离开满电态即复位，使下一次充满仍能提醒。设备接入即为 Full (WasCharging=false) 不弹。
                bool isFull = dev.Charge == ChargeState.Full;
                if (isFull && dev.WasCharging && !dev.FullNotified)
                {
                    trayIcon.ShowBalloonTip(3000, L("bal_full_title", dev.DeviceName), L("bal_full_body", dev.DeviceName), ToolTipIcon.Info);
                    dev.FullNotified = true;
                }
                if (!isFull) dev.FullNotified = false;
                dev.WasCharging = dev.Charge == ChargeState.Charging; // 记录本轮是否充电，供下轮检测跳变

                // 低电警报 (阈值可配置)
                if (dev.Soc <= lowBatteryThreshold && !dev.IsCharging)
                {
                    if (!dev.LowBatteryNotified)
                    {
                        trayIcon.ShowBalloonTip(5000, L("bal_low_title", dev.DeviceName), L("bal_low_body", dev.Soc), ToolTipIcon.Warning);
                        dev.LowBatteryNotified = true;
                    }
                }
                else
                {
                    dev.LowBatteryNotified = false;
                }
            }
        }

        private string BuildTrayTooltipLine(LogiDevice dev, int maxChars)
        {
            if (maxChars < 12) maxChars = 12;

            if (dev.Offline)
            {
                string status = L("status_disconnected");
                int nameBudget = Math.Max(4, maxChars - status.Length - 4);
                return CompactTrayLabel(dev.DeviceName, nameBudget) + " " + status + "[🔌]";
            }

            string icon = ChargeEmoji(dev.Charge);
            string suffix = " " + dev.Soc + "%";
            if (showVoltage && dev.Voltage > 0)
            {
                suffix += "(" + dev.Voltage + "mV)";
            }
            suffix += "[" + icon + "]";
            int labelBudget = Math.Max(4, maxChars - suffix.Length);
            return CompactTrayLabel(dev.DeviceName, labelBudget) + suffix;
        }

        private static string CompactTrayLabel(string name, int maxChars)
        {
            if (string.IsNullOrEmpty(name)) return "Logitech";

            string label = name.Trim();
            label = label.Replace("LIGHTSPEED", "LS");
            label = label.Replace("Lightspeed", "LS");
            label = label.Replace("WIRELESS", "WL");
            label = label.Replace("Wireless", "WL");
            label = label.Replace("Logitech ", "");
            while (label.IndexOf("  ", StringComparison.Ordinal) >= 0)
            {
                label = label.Replace("  ", " ");
            }

            if (label.Length <= maxChars) return label;
            if (maxChars <= 3) return label.Substring(0, maxChars);
            return label.Substring(0, maxChars - 3) + "...";
        }

        // ==========================================
        // --- 带有超时取消的非阻塞 USB 读写 ---
        // ==========================================
        // 构建并发送一个 HID++ 请求，按当前端点能力选择：
        //   - long report:  Report ID 0x11，最少 20 字节
        //   - short report: Report ID 0x10，固定 7 字节
        // 报文布局统一为：[0]=Report ID，[1]=设备索引，[2]=特征索引，[3]=功能号<<4，[4..]=载荷。
        // allowShort=true 时，若端点不支持 long 且该请求/应答都能装进 7 字节，则允许回退到 short。
        // 无 out 重载：用于已连通通道上的特征/名字查询，不关心 rtt 与写失败细分。
        private byte[] SendHidpp(IntPtr handle, int deviceIndex, int featIndex, int func, int timeoutMs, params byte[] payload)
        {
            int rtt;
            return SendHidpp(handle, deviceIndex, featIndex, func, timeoutMs, false, out rtt, payload);
        }

        private byte[] SendHidpp(IntPtr handle, int deviceIndex, int featIndex, int func, int timeoutMs, bool allowShort, params byte[] payload)
        {
            int rtt;
            return SendHidpp(handle, deviceIndex, featIndex, func, timeoutMs, allowShort, out rtt, payload);
        }

        // 主签名：通过 out rttMs 回传本次收发的实际耗时 (ms)。
        // 约定 rttMs = -1 表示当前端点不支持本次请求所需的 HID++ 报告格式，>=0 表示写成功后的读耗时。
        private byte[] SendHidpp(IntPtr handle, int deviceIndex, int featIndex, int func, int timeoutMs, out int rttMs, params byte[] payload)
        {
            return SendHidpp(handle, deviceIndex, featIndex, func, timeoutMs, false, out rttMs, payload);
        }

        private byte[] SendHidpp(IntPtr handle, int deviceIndex, int featIndex, int func, int timeoutMs, bool allowShort, out int rttMs, params byte[] payload)
        {
            // 报告缓冲长度必须严格等于端点的 output/inputReportByteLength，否则 WriteFile 报 err=87。
            // 这对长度由打开 handle 后取 caps 的调用方 (SetReportLengthsFromHandle) 写入
            // curOutReportLen/curInReportLen；取不到 (<=0) 时回退 20——G933/G903 的控制端点
            // 恰好是 20，历史上一直硬编码于此。
            int outLen = curOutReportLen > 0 ? curOutReportLen : 20;
            int inLen = curInReportLen > 0 ? curInReportLen : 20;
            int payloadLen = payload != null ? payload.Length : 0;
            bool supportsLong = SupportsHidppLongReport();
            bool supportsShort = SupportsHidppShortReport();
            bool useShort = false;

            if (supportsLong)
            {
                useShort = false;
            }
            else if (allowShort && supportsShort && payloadLen <= 3)
            {
                useShort = true;
                outLen = HIDPP_SHORT_REPORT_LEN;
                inLen = HIDPP_SHORT_REPORT_LEN;
            }
            else
            {
                rttMs = -1;
                string need = allowShort ? "当前请求至少需要 HID++ long report 0x11 / 20 bytes" : "当前请求明确要求 HID++ long report 0x11 / 20 bytes";
                LogDebug("    [HID++] " + need + "，但端点 outLen=" + curOutReportLen + " inLen=" + curInReportLen + " (" + DescribeHidppReportSupport() + ")");
                return null;
            }

            // HID++ 报文本体写在报告头部；long 报告补零到端点要求的 outLen，short 固定 7 字节。
            byte[] req = new byte[outLen];
            byte funcSw = (byte)((func << 4) | (deviceIndex == 0xFF ? 0x00 : HIDPP_SOFTWARE_ID));
            req[0] = useShort ? HIDPP_SHORT_REPORT_ID : HIDPP_LONG_REPORT_ID;
            req[1] = (byte)deviceIndex;
            req[2] = (byte)featIndex;
            req[3] = funcSw;
            if (payload != null)
            {
                int bodyLimit = useShort ? HIDPP_SHORT_REPORT_LEN : HIDPP_LONG_REPORT_LEN;
                for (int i = 0; i < payload.Length && 4 + i < bodyLimit && 4 + i < outLen; i++) req[4 + i] = payload[i];
            }

            rttMs = -1;
            uint written = 0;
            bool writeOk = WriteFile(handle, req, (uint)req.Length, out written, IntPtr.Zero) && written == req.Length;
            if (!writeOk)
            {
                // 必须紧跟 WriteFile 取错误码，避免被后续调用覆盖
                int writeErr = Marshal.GetLastWin32Error();
                // 某些罗技厂商端点 (如 PRO X 2 的 0xFF13) 拒绝 WriteFile (err=1/87)，
                // 但接受 HidD_SetOutputReport (走 IOCTL 控制通道而非 write 管道)。回退再试一次。
                // 仅当 WriteFile 与 SetOutputReport 都失败，才算当前请求无法在此报告格式下发出 (rttMs 保持 -1)。
                bool setOk = HidD_SetOutputReport(handle, req, (uint)req.Length);
                int setErr = setOk ? 0 : Marshal.GetLastWin32Error();
                LogDebug("    [发送] reportId=0x" + req[0].ToString("X2") + " outLen=" + outLen + " WriteFile失败 err=" + writeErr
                    + " → SetOutputReport " + (setOk ? "成功" : "也失败 err=" + setErr));
                if (!setOk)
                {
                    return null; // rttMs 保持 -1：写失败 (两种写法都不收)
                }
            }

            byte[] readBuf = new byte[inLen];
            uint read = 0;

            // 计时从写出后开始，到读完成结束，即设备的实际回包延迟
            var sw = System.Diagnostics.Stopwatch.StartNew();

            int minRead = useShort ? HIDPP_SHORT_REPORT_LEN : HIDPP_LONG_REPORT_LEN;
            int expectedReportId = useShort ? HIDPP_SHORT_REPORT_ID : HIDPP_LONG_REPORT_ID;
            int deadlineTick = Environment.TickCount + timeoutMs;
            while (true)
            {
                int remainingMs = unchecked(deadlineTick - Environment.TickCount);
                if (remainingMs <= 0) break;

                bool completed = false;
                ThreadPool.QueueUserWorkItem((state) =>
                {
                    Thread.Sleep(remainingMs);
                    if (!completed)
                    {
                        CancelIoEx(handle, IntPtr.Zero);
                    }
                });

                bool readOk = ReadFile(handle, readBuf, (uint)readBuf.Length, out read, IntPtr.Zero);
                completed = true;
                if (readOk && read >= minRead)
                {
                    if (IsExpectedHidppResponse(readBuf, (int)read, expectedReportId, (byte)deviceIndex, (byte)featIndex, funcSw))
                    {
                        sw.Stop();
                        rttMs = (int)sw.ElapsedMilliseconds;
                        if (useShort)
                        {
                            if (readBuf.Length == HIDPP_SHORT_REPORT_LEN) return readBuf;
                            byte[] rs = new byte[HIDPP_SHORT_REPORT_LEN];
                            Array.Copy(readBuf, rs, HIDPP_SHORT_REPORT_LEN);
                            return rs;
                        }
                        if (readBuf.Length == HIDPP_LONG_REPORT_LEN) return readBuf;
                        byte[] r = new byte[HIDPP_LONG_REPORT_LEN];
                        Array.Copy(readBuf, r, HIDPP_LONG_REPORT_LEN);
                        return r;
                    }

                    deadlineTick = Environment.TickCount + timeoutMs;
                }
                else
                {
                    break;
                }
            }

            sw.Stop();
            rttMs = (int)sw.ElapsedMilliseconds;
            // ReadFile 读超时/不回包：对走 SetOutputReport 的端点 (如 PRO X 2)，应答需用
            // HidD_GetInputReport 从控制通道取。兜底再读一次。
            if (HidD_GetInputReport(handle, readBuf, (uint)readBuf.Length))
            {
                if (IsExpectedHidppResponse(readBuf, readBuf.Length, expectedReportId, (byte)deviceIndex, (byte)featIndex, funcSw))
                {
                    if (useShort)
                    {
                        byte[] rs = new byte[HIDPP_SHORT_REPORT_LEN];
                        Array.Copy(readBuf, rs, HIDPP_SHORT_REPORT_LEN);
                        return rs;
                    }
                    byte[] r = new byte[HIDPP_LONG_REPORT_LEN];
                    Array.Copy(readBuf, r, HIDPP_LONG_REPORT_LEN);
                    return r;
                }
            }
            return null;
        }

        private static bool IsExpectedHidppResponse(byte[] buffer, int length, int expectedReportId, byte expectedDeviceIndex, byte expectedFeatIndex, byte expectedFuncSw)
        {
            if (buffer == null || length < 4) return false;
            if (buffer[0] != expectedReportId || buffer[1] != expectedDeviceIndex) return false;
            if (buffer[2] == expectedFeatIndex && buffer[3] == expectedFuncSw) return true;

            if (length >= 6)
            {
                // HID++ 2.0 error: [reportId, dev, 0xFF, featIdx, func|swId, err]
                if (buffer[2] == 0xFF && buffer[3] == expectedFeatIndex && buffer[4] == expectedFuncSw) return true;
                // HID++ 1.0 error on short path: [reportId, dev, 0x8F, subId, address, err]
                if (buffer[2] == 0x8F && buffer[3] == expectedFeatIndex && buffer[4] == expectedFuncSw) return true;
            }

            return false;
        }

        private static bool IsHidppErrorResponse(byte[] response)
        {
            return response != null && response.Length >= 6 && (response[2] == 0xFF || response[2] == 0x8F);
        }

        private byte[] SendHidppRaw(IntPtr handle, int deviceIndex, byte subId, byte address, int timeoutMs, bool forceShortReport, params byte[] payload)
        {
            int outLen = forceShortReport ? HIDPP_SHORT_REPORT_LEN : (curOutReportLen > 0 ? curOutReportLen : HIDPP_LONG_REPORT_LEN);
            int inLen = forceShortReport ? HIDPP_SHORT_REPORT_LEN : (curInReportLen > 0 ? curInReportLen : HIDPP_LONG_REPORT_LEN);
            byte reportId = forceShortReport ? HIDPP_SHORT_REPORT_ID : HIDPP_LONG_REPORT_ID;

            byte[] req = new byte[outLen];
            req[0] = reportId;
            req[1] = (byte)deviceIndex;
            req[2] = subId;
            req[3] = address;
            if (payload != null)
            {
                for (int i = 0; i < payload.Length && 4 + i < req.Length; i++) req[4 + i] = payload[i];
            }

            uint written;
            bool writeOk = WriteFile(handle, req, (uint)req.Length, out written, IntPtr.Zero) && written == req.Length;
            if (!writeOk)
            {
                if (!HidD_SetOutputReport(handle, req, (uint)req.Length)) return null;
            }

            byte[] readBuf = new byte[inLen];
            uint read = 0;
            int deadlineTick = Environment.TickCount + timeoutMs;
            while (true)
            {
                int remainingMs = unchecked(deadlineTick - Environment.TickCount);
                if (remainingMs <= 0) break;

                bool completed = false;
                ThreadPool.QueueUserWorkItem((state) =>
                {
                    Thread.Sleep(remainingMs);
                    if (!completed) CancelIoEx(handle, IntPtr.Zero);
                });

                bool readOk = ReadFile(handle, readBuf, (uint)readBuf.Length, out read, IntPtr.Zero);
                completed = true;
                if (!readOk || read < 4) break;

                if (readBuf[0] == reportId && readBuf[1] == (byte)deviceIndex)
                {
                    if ((readBuf[2] == subId && readBuf[3] == address)
                        || (read >= 6 && readBuf[2] == 0x8F && readBuf[3] == subId && readBuf[4] == address)
                        || (read >= 6 && readBuf[2] == 0xFF && readBuf[3] == subId && readBuf[4] == address))
                    {
                        byte[] resp = new byte[read];
                        Array.Copy(readBuf, resp, (int)read);
                        return resp;
                    }
                }
            }

            return null;
        }

        private HashSet<int> DiscoverReceiverChildSlots(IntPtr handle, string path)
        {
            var slots = new HashSet<int>();
            if (curOutReportLen != HIDPP_SHORT_REPORT_LEN || curInReportLen != HIDPP_SHORT_REPORT_LEN)
            {
                return slots;
            }

            SendHidppRaw(handle, 0xFF, 0x81, 0x02, 300, true);
            SendHidppRaw(handle, 0xFF, 0x80, 0x00, 300, true, 0x00, 0x01, 0x00);
            SendHidppRaw(handle, 0xFF, 0x80, 0x02, 300, true, 0x02);

            int deadlineTick = Environment.TickCount + 600;
            byte[] readBuf = new byte[HIDPP_SHORT_REPORT_LEN];
            while (true)
            {
                int remainingMs = unchecked(deadlineTick - Environment.TickCount);
                if (remainingMs <= 0) break;

                uint read = 0;
                bool completed = false;
                ThreadPool.QueueUserWorkItem((state) =>
                {
                    Thread.Sleep(remainingMs);
                    if (!completed) CancelIoEx(handle, IntPtr.Zero);
                });

                bool readOk = ReadFile(handle, readBuf, (uint)readBuf.Length, out read, IntPtr.Zero);
                completed = true;
                if (!readOk || read < 5) break;
                if (readBuf[0] != HIDPP_SHORT_REPORT_ID && readBuf[0] != HIDPP_LONG_REPORT_ID) continue;

                if (readBuf[2] == 0x41)
                {
                    bool connected = (readBuf[4] & 0x40) == 0;
                    LogDebug("    [Receiver] child-notify raw: " + HexDump(readBuf));
                    if (connected)
                    {
                        slots.Add(readBuf[1]);
                    }
                }
            }

            string receiverGroup = ReceiverGroupTag(ShortTagFromPath(path));
            if (slots.Count > 0)
            {
                receiverChildSlotHints[receiverGroup] = slots;
                LogDebug("    [Receiver] 发现子通道: " + string.Join(", ", new List<int>(slots).ConvertAll(s => s.ToString()).ToArray()));
            }
            else if (!receiverChildSlotHints.ContainsKey(receiverGroup))
            {
                receiverChildSlotHints[receiverGroup] = slots;
            }
            return slots;
        }

        private List<int> BuildCandidateChannels(string path)
        {
            var channels = new List<int>();
            channels.Add(0xFF);

            HashSet<int> hints;
            if (receiverChildSlotHints.TryGetValue(ReceiverGroupTag(ShortTagFromPath(path)), out hints) && hints != null && hints.Count > 0)
            {
                foreach (int slot in hints)
                {
                    if (slot >= 0 && slot <= 6 && !channels.Contains(slot)) channels.Add(slot);
                }
            }

            for (int slot = 0; slot <= 6; slot++)
            {
                if (!channels.Contains(slot)) channels.Add(slot);
            }
            return channels;
        }

        private static string ReceiverGroupTag(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return tag;
            int p = tag.LastIndexOf(" col", StringComparison.OrdinalIgnoreCase);
            return p > 0 ? tag.Substring(0, p) : tag;
        }

        private static string HexDump(byte[] data)
        {
            if (data == null || data.Length == 0) return "<null>";
            string[] parts = new string[data.Length];
            for (int i = 0; i < data.Length; i++) parts[i] = data[i].ToString("X2");
            return string.Join(" ", parts);
        }

        // 在完整 LoadConfig 之前，仅从 config.json 轻量探出 debugEnabled 开关。
        // 因为 LogDebug 是静态方法且在构造函数 LoadConfig 之前就被 Main 调用，
        // 必须尽早确定开关，否则启动阶段的日志会被误判。失败时静默保持默认 (关闭)。
        static void PeekDebugFlag()
        {
            try
            {
                string cfgPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
                if (!System.IO.File.Exists(cfgPath)) return;
                string json = System.IO.File.ReadAllText(cfgPath);
                if (string.IsNullOrEmpty(json.Trim())) return;
                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                AppConfig cfg = serializer.Deserialize<AppConfig>(json);
                if (cfg != null) debugEnabled = cfg.debugEnabled;
            }
            catch {}
        }

        static void LogDebug(string msg)
        {
            // release 默认关闭日志，避免后台静默写盘；排障时通过托盘菜单或 config.json 打开
            if (!debugEnabled) return;
            try
            {
                string logPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "battery_debug.log");
                // 始终追加，跨启动累积历史；启动横幅作为分隔线留在同一份连续日志里。
                // 防止无限增长：超过 2MB 时丢弃旧内容，只保留尾部约 1MB。
                try
                {
                    var fi = new System.IO.FileInfo(logPath);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                    {
                        byte[] all = System.IO.File.ReadAllBytes(logPath);
                        int keep = 1024 * 1024;
                        byte[] tail = new byte[keep];
                        Array.Copy(all, all.Length - keep, tail, 0, keep);
                        System.IO.File.WriteAllBytes(logPath, tail);
                    }
                }
                catch {}
                System.IO.File.AppendAllText(logPath, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + msg + "\r\n");
            }
            catch {}
        }

        // ==========================================
        // --- 动态图标绘制算法 ---
        // ==========================================
        private Icon CreateBatteryIcon(int soc, ChargeState state)
        {
            using (Bitmap bmp = new Bitmap(16, 16))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);

                bool charging = state == ChargeState.Charging;
                bool full = state == ChargeState.Full;
                bool fault = state == ChargeState.ChargingFault;

                // 主题色：故障橙、充电黄、满电绿、放电按阈值红/绿
                Color themeColor;
                if (fault) themeColor = Color.Orange;
                else if (charging) themeColor = Color.Yellow;
                else if (full) themeColor = Color.LimeGreen;
                else if (soc <= lowBatteryThreshold) themeColor = Color.Red;
                else themeColor = Color.LimeGreen;

                // 1. 画电池外壳边框
                using (Pen pen = new Pen(themeColor, 1))
                {
                    g.DrawRectangle(pen, 0, 3, 12, 9);
                }

                // 2. 画电池正极小突起
                using (Brush brush = new SolidBrush(themeColor))
                {
                    g.FillRectangle(brush, 13, 6, 2, 3);
                }

                // 3. 画电量填充。满电强制画满格 (设备报的 SOC 可能略低于 100，但状态已是已充满)
                int fillSoc = full ? 100 : soc;
                int fillWidth = (int)Math.Round(10.0 * fillSoc / 100.0);
                if (fillWidth > 0)
                {
                    if (fillWidth > 10) fillWidth = 10;
                    using (Brush brush = new SolidBrush(themeColor))
                    {
                        g.FillRectangle(brush, 2, 5, fillWidth, 6);
                    }
                }

                // 4a. 充电中 / 充电故障：绘制小闪电 (⚡)。故障态用橙色主题已表达异常。
                if (charging || fault)
                {
                    PointF[] lightningPoints = new PointF[] {
                        new PointF(7, 1),
                        new PointF(4, 8),
                        new PointF(7, 8),
                        new PointF(5, 14),
                        new PointF(10, 6),
                        new PointF(7, 6)
                    };
                    using (Brush brush = new SolidBrush(Color.Gold))
                    {
                        g.FillPolygon(brush, lightningPoints);
                    }
                    using (Pen borderPen = new Pen(Color.Black, 0.5f))
                    {
                        g.DrawPolygon(borderPen, lightningPoints);
                    }
                }

                // 4b. 满电：绘制一个对勾 (✓) 表示已充满，区别于充电中的闪电
                if (full)
                {
                    using (Pen checkPen = new Pen(Color.Black, 1.5f))
                    {
                        g.DrawLines(checkPen, new PointF[] {
                            new PointF(3, 8),
                            new PointF(6, 11),
                            new PointF(11, 5)
                        });
                    }
                }

                // GetHicon 产生一个非托管 HICON。用它构造临时 Icon 后克隆出一份完全托管的副本，
                // 再立即 DestroyIcon 释放原始句柄，避免 GDI 句柄泄漏。返回的克隆体可安全 Dispose。
                IntPtr hIcon = bmp.GetHicon();
                using (Icon tmp = Icon.FromHandle(hIcon))
                {
                    Icon managed = (Icon)tmp.Clone();
                    DestroyIcon(hIcon);
                    return managed;
                }
            }
        }

        private Icon CreateStaticIcon(Color c)
        {
            using (Bitmap bmp = new Bitmap(16, 16))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                using (Pen pen = new Pen(c, 1))
                {
                    g.DrawRectangle(pen, 0, 3, 12, 9);
                }
                using (Brush brush = new SolidBrush(c))
                {
                    g.FillRectangle(brush, 13, 6, 2, 3);
                    g.FillRectangle(brush, 2, 5, 3, 6); // 填充一点点置灰电量
                }
                IntPtr hIcon = bmp.GetHicon();
                using (Icon tmp = Icon.FromHandle(hIcon))
                {
                    Icon managed = (Icon)tmp.Clone();
                    DestroyIcon(hIcon);
                    return managed;
                }
            }
        }

        // ==========================================
        // --- 菜单交互逻辑 ---
        // ==========================================
        private void OnForceCheck(object sender, EventArgs e)
        {
            if (uiControl == null || !uiControl.IsHandleCreated) return;

            // 派回 UI 线程执行，与定时轮询 OnPollTimer 走同一条线程，
            // 避免菜单"立即检测"/双击与定时轮询并发改写 activeDevices 和 trayIcon
            uiControl.BeginInvoke(new Action(() =>
            {
                try
                {
                    PollBatteryStatus();
                }
                catch (Exception ex)
                {
                    LogDebug("立即检测时发生异常: " + ex.ToString());
                }
            }));
        }

        private void OnAbout(object sender, EventArgs e)
        {
            MessageBox.Show(L("about_body", APP_VERSION), L("about_title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OnExit(object sender, EventArgs e)
        {
            trayIcon.Visible = false;
            monitorTimer.Dispose();
            Application.Exit();
        }

        // ==========================================
        // --- 统一配置持久化 (config.json) ---
        // ==========================================
        // 别名表与界面设置统一存到同目录 config.json，结构如下：
        // {
        //   "showVoltage": false,
        //   "aliases": { "设备完整型号名": "自定义别名", ... }
        // }
        private static string ConfigFilePath
        {
            get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json"); }
        }

        // 序列化用的配置载体 (JavaScriptSerializer 反序列化用；写盘走 SaveConfig 手工拼接以控制字段顺序)
        public class AppConfig
        {
            public bool showVoltage { get; set; }
            public int lowBatteryThreshold { get; set; }
            public bool debugEnabled { get; set; }
            public int pollIntervalSec { get; set; }
            public bool historyEnabled { get; set; } // 是否记录电量历史到 battery_history.csv
            public string language { get; set; } // "zh" / "en"；缺省时跟随系统区域
            public int[] voltageTable { get; set; } // 100 个电压阈值（降序），覆盖默认映射表
            // 已记住的设备：短标签 (如 "pid_c539 mi_02 col02") -> 通道/特征/型号名/别名。
            // 首次探测成功后写入，重启后直接按此读电量，不再探测。
            public Dictionary<string, ProbeInfo> devices { get; set; }
        }

        // 当前使用的电压映射表 (100 个电压阈值，严格降序)。
        // 默认使用基于 G933 新电池 (测试 20260701164449) 三次放电曲线标定的值。
        // config.json 的 voltageTable 字段可覆盖，用于适配电池老化或不同型号。
        private int[] voltageTable = new int[] {
            4100, 4070, 4059, 4050, 4043, 4034, 4025, 4018, 4008, 4001,
            3996, 3991, 3984, 3981, 3975, 3974, 3973, 3971, 3969, 3968,
            3965, 3964, 3958, 3956, 3954, 3949, 3944, 3940, 3933, 3926,
            3919, 3910, 3900, 3894, 3886, 3876, 3870, 3861, 3853, 3845,
            3839, 3832, 3827, 3820, 3817, 3809, 3806, 3802, 3797, 3791,
            3789, 3785, 3780, 3776, 3771, 3764, 3759, 3755, 3746, 3744,
            3738, 3731, 3722, 3714, 3705, 3696, 3686, 3677, 3665, 3654,
            3644, 3632, 3621, 3612, 3601, 3593, 3581, 3573, 3563, 3557,
            3546, 3538, 3530, 3522, 3513, 3499, 3491, 3480, 3472, 3460,
            3452, 3444, 3434, 3430, 3423, 3410, 3400, 3387, 3361, 3320
        };

        // 是否启用了用户自定义的电压映射表（从 config.json 加载），首次连接时弹通知提示
        private bool usingCustomVoltageTable = false;
        private bool customTableNotified = false;

        // 启动时一次性加载别名表与界面设置
        private void LoadConfig()
        {
            try
            {
                if (!System.IO.File.Exists(ConfigFilePath))
                {
                    // config.json 尚不存在 (全新安装)：用当前默认值生成一份，便于用户查看与手动编辑
                    SaveConfig();
                    LogDebug("未找到 config.json，已生成默认配置文件.");
                    return;
                }

                string json = System.IO.File.ReadAllText(ConfigFilePath);
                if (string.IsNullOrEmpty(json.Trim())) return;

                var serializer = new System.Web.Script.Serialization.JavaScriptSerializer();
                AppConfig cfg = serializer.Deserialize<AppConfig>(json);
                if (cfg == null) return;
                showVoltage = cfg.showVoltage;
                debugEnabled = cfg.debugEnabled;
                historyEnabled = cfg.historyEnabled;
                // 阈值合法区间 1..99，超出或缺省 (0) 时回退字段初始默认值 (8)
                if (cfg.lowBatteryThreshold >= 1 && cfg.lowBatteryThreshold <= 99)
                {
                    lowBatteryThreshold = cfg.lowBatteryThreshold;
                }
                // 轮询间隔合法区间 5..3600 秒，超出或缺省 (0) 时回退默认 60
                if (cfg.pollIntervalSec >= 5 && cfg.pollIntervalSec <= 3600)
                {
                    pollIntervalSec = cfg.pollIntervalSec;
                }
                // 界面语言：config 显式指定 zh/en 时覆盖系统默认值；其余值忽略
                if (cfg.language == "zh" || cfg.language == "en")
                {
                    language = cfg.language;
                }
                // 加载已记住的设备：之后按此直接读电量，不再探测。别名随条目一并读回
                probeCache.Clear();
                if (cfg.devices != null)
                {
                    foreach (var kv in cfg.devices)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                        {
                            probeCache[kv.Key] = kv.Value;
                        }
                    }
                    bool normalized = NormalizeProbeCache();
                    LogDebug("从配置加载了 " + probeCache.Count + " 个已记住的设备位置.");
                    if (normalized)
                    {
                        SaveConfig();
                    }
                }

                // 电压映射表：从 config 读取并严格校验。
                // 必须恰好 100 个、严格降序、首值 >=4100、末值 <=3320，否则静默忽略
                if (cfg.voltageTable != null && cfg.voltageTable.Length == 100)
                {
                    bool valid = true;
                    for (int i = 1; i < 100; i++)
                    {
                        if (cfg.voltageTable[i] >= cfg.voltageTable[i - 1]) { valid = false; break; }
                    }
                    if (valid && cfg.voltageTable[0] >= 4100 && cfg.voltageTable[99] <= 3320)
                    {
                        voltageTable = cfg.voltageTable;
                        usingCustomVoltageTable = true;
                        LogDebug("从 config.json 加载自定义电压映射表完成 (" + voltageTable[0] + ".." + voltageTable[99] + ").");
                    }
                    else
                    {
                        LogDebug("config.json 中的 voltageTable 校验失败 (需 100 个严格降序值)，使用默认映射表.");
                    }
                }
            }
            catch (Exception ex)
            {
                LogDebug("加载配置 config.json 失败: " + ex.Message);
            }
        }

        // 写回 config.json。手工拼接 JSON 而非用 JavaScriptSerializer，
        // 目的有二：① 字段顺序稳定可读 (序列化器按反射顺序输出，会乱)；
        // ② 避免序列化器把 & 等字符转义成 &。别名随各设备条目一并写出。
        private void SaveConfig()
        {
            try
            {
                NormalizeProbeCache();
                var sb = new System.Text.StringBuilder();
                sb.Append("{\r\n");
                sb.Append("  \"showVoltage\": ").Append(showVoltage ? "true" : "false").Append(",\r\n");
                sb.Append("  \"lowBatteryThreshold\": ").Append(lowBatteryThreshold).Append(",\r\n");
                sb.Append("  \"debugEnabled\": ").Append(debugEnabled ? "true" : "false").Append(",\r\n");
                sb.Append("  \"historyEnabled\": ").Append(historyEnabled ? "true" : "false").Append(",\r\n");
                sb.Append("  \"pollIntervalSec\": ").Append(pollIntervalSec).Append(",\r\n");
                sb.Append("  \"language\": \"").Append(JsonEscape(language)).Append("\",\r\n");
                sb.Append("  \"voltageTable\": [");
                for (int vi = 0; vi < voltageTable.Length; vi++)
                {
                    if (vi > 0) sb.Append(vi % 10 == 0 ? ",\r\n    " : ", ");
                    else sb.Append("\r\n    ");
                    sb.Append(voltageTable[vi]);
                }
                sb.Append("\r\n  ],\r\n");
                sb.Append("  \"devices\": {");

                int n = 0;
                foreach (var kv in probeCache)
                {
                    ProbeInfo info = kv.Value;
                    if (info == null) continue;
                    sb.Append(n++ == 0 ? "\r\n" : ",\r\n");
                    sb.Append("    \"").Append(JsonEscape(kv.Key)).Append("\": {\r\n");
                    sb.Append("      \"FeatureId\": \"").Append(JsonEscape(info.FeatureId)).Append("\",\r\n");
                    sb.Append("      \"FeatureIndex\": ").Append(info.FeatureIndex).Append(",\r\n");
                    sb.Append("      \"DeviceIndex\": ").Append(info.DeviceIndex).Append(",\r\n");
                    sb.Append("      \"FullName\": \"").Append(JsonEscape(info.FullName)).Append("\",\r\n");
                    sb.Append("      \"Alias\": \"").Append(JsonEscape(info.Alias)).Append("\",\r\n");
                    sb.Append("      \"Ignored\": ").Append(info.Ignored ? "true" : "false").Append("\r\n");
                    sb.Append("    }");
                }
                sb.Append(n > 0 ? "\r\n  }\r\n" : "}\r\n");
                sb.Append("}\r\n");

                System.IO.File.WriteAllText(ConfigFilePath, sb.ToString());
            }
            catch (Exception ex)
            {
                LogDebug("保存配置 config.json 失败: " + ex.Message);
            }
        }

        // 转义 JSON 字符串里的特殊字符 (引号、反斜杠、控制符)。不转义 &，保持路径可读
        private static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new System.Text.StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // 从设备接口路径提取一个简短可读且稳定区分物理设备的标识。
        // 例: "\\?\hid#vid_046d&pid_c547&mi_02&col02#7&268a24c2&0&0001#{...}"
        //  -> "pid_c547 mi_02 col02 node_7_268A24C2_0_0001"
        // 仅用 pid/mi/col 会把同型号多台设备折叠到同一缓存键上；追加 HID 实例段可避免冲突。
        private static string ShortTagFromPath(string path)
        {
            string legacy = LegacyShortTagFromPath(path);
            if (string.IsNullOrEmpty(path)) return legacy;

            int firstHash = path.IndexOf('#');
            if (firstHash < 0) return legacy;
            int secondHash = path.IndexOf('#', firstHash + 1);
            if (secondHash < 0) return legacy;
            int thirdHash = path.IndexOf('#', secondHash + 1);
            if (thirdHash < 0) return legacy;

            string instance = path.Substring(secondHash + 1, thirdHash - secondHash - 1).Trim();
            if (string.IsNullOrEmpty(instance)) return legacy;

            var sb = new System.Text.StringBuilder(instance.Length);
            foreach (char ch in instance)
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
                else if (ch == '&') sb.Append('_');
            }
            if (sb.Length == 0) return legacy;
            return legacy + ProbeTagNodeSuffix + sb.ToString();
        }

        private static string LegacyShortTagFromPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "?";
            var parts = new List<string>();
            foreach (string key in new[] { "pid_", "mi_", "col" })
            {
                int i = path.IndexOf(key, StringComparison.OrdinalIgnoreCase);
                if (i < 0) continue;
                int j = i + key.Length;
                int end = j;
                while (end < path.Length && Uri.IsHexDigit(path[end])) end++;
                if (end > j) parts.Add(key + path.Substring(j, end - j));
            }
            if (parts.Count > 0) return string.Join(" ", parts.ToArray());
            return "hash" + (path.GetHashCode() & 0xFFFF).ToString("X4");
        }

        private static string MakeProbeCacheKey(string tag, int deviceIndex, bool keepLegacyTag)
        {
            if (keepLegacyTag || deviceIndex == 0xFF) return tag;
            return tag + ProbeCacheChildSuffix + deviceIndex;
        }

        private static string BaseTagFromProbeCacheKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return key;
            int p = key.LastIndexOf(ProbeCacheChildSuffix, StringComparison.OrdinalIgnoreCase);
            if (p <= 0) return key;
            int parsed;
            return int.TryParse(key.Substring(p + ProbeCacheChildSuffix.Length), out parsed) ? key.Substring(0, p) : key;
        }

        private static string StripNodeSuffix(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return tag;
            int p = tag.LastIndexOf(ProbeTagNodeSuffix, StringComparison.OrdinalIgnoreCase);
            return p > 0 ? tag.Substring(0, p) : tag;
        }

        private bool NormalizeProbeCache()
        {
            bool changed = false;
            var keys = new List<string>(probeCache.Keys);
            foreach (string key in keys)
            {
                ProbeInfo legacyInfo;
                if (!probeCache.TryGetValue(key, out legacyInfo) || legacyInfo == null) continue;

                string baseTag = BaseTagFromProbeCacheKey(key);
                if (!string.Equals(baseTag, StripNodeSuffix(baseTag), StringComparison.OrdinalIgnoreCase)) continue;

                var matches = new List<KeyValuePair<string, ProbeInfo>>();
                foreach (var kv in probeCache)
                {
                    if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) || kv.Value == null) continue;

                    string candidateBaseTag = BaseTagFromProbeCacheKey(kv.Key);
                    if (string.Equals(candidateBaseTag, baseTag, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(StripNodeSuffix(candidateBaseTag), baseTag, StringComparison.OrdinalIgnoreCase)) continue;
                    if (kv.Value.DeviceIndex != legacyInfo.DeviceIndex) continue;
                    matches.Add(kv);
                }

                if (matches.Count > 1 && !string.IsNullOrEmpty(legacyInfo.FullName))
                {
                    var namedMatches = matches.FindAll(kv => string.Equals(kv.Value.FullName, legacyInfo.FullName, StringComparison.OrdinalIgnoreCase));
                    if (namedMatches.Count == 1)
                    {
                        matches = namedMatches;
                    }
                }

                if (matches.Count > 1 && !string.IsNullOrEmpty(legacyInfo.Alias))
                {
                    var aliasMatches = matches.FindAll(kv => string.Equals(kv.Value.Alias, legacyInfo.Alias, StringComparison.OrdinalIgnoreCase));
                    if (aliasMatches.Count == 1)
                    {
                        matches = aliasMatches;
                    }
                }

                if (matches.Count != 1) continue;

                ProbeInfo specificInfo = matches[0].Value;
                if (!string.IsNullOrEmpty(legacyInfo.Alias) && string.IsNullOrEmpty(specificInfo.Alias))
                {
                    specificInfo.Alias = legacyInfo.Alias;
                    changed = true;
                }
                if (!string.IsNullOrEmpty(legacyInfo.FullName) && string.IsNullOrEmpty(specificInfo.FullName))
                {
                    specificInfo.FullName = legacyInfo.FullName;
                    changed = true;
                }

                probeCache.Remove(key);
                changed = true;
            }
            return changed;
        }

        // 旧配置（PR #1 之前）的设备键只有 pid/mi/col，没有 node_ 实例后缀。
        // 首次枚举到带 node_ 的路径时把唯一旧键迁移过来，避免休眠设备与别名因键变化而失效。
        private void MigrateLegacyProbeCacheEntry(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return;
            string legacyBase = StripNodeSuffix(tag);
            if (string.Equals(legacyBase, tag, StringComparison.OrdinalIgnoreCase)) return;

            ProbeInfo legacy;
            if (!probeCache.TryGetValue(legacyBase, out legacy) || legacy == null) return;

            string newKey = legacy.DeviceIndex == 0xFF
                ? tag
                : MakeProbeCacheKey(tag, legacy.DeviceIndex, false);
            if (probeCache.ContainsKey(newKey)) return;

            probeCache.Remove(legacyBase);
            probeCache[newKey] = legacy;
        }

        private List<KeyValuePair<string, ProbeInfo>> GetProbeCacheEntriesForTag(string tag)
        {
            var list = new List<KeyValuePair<string, ProbeInfo>>();
            foreach (var kv in probeCache)
            {
                if (string.Equals(BaseTagFromProbeCacheKey(kv.Key), tag, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(kv);
                }
            }
            return list;
        }

        // 把特征码格式化为十六进制字符串 (如 0x1001)，写入 config 便于人眼识别
        private static string FeatureIdToHex(int featureId)
        {
            return "0x" + featureId.ToString("X4");
        }

        // 解析 config 里的十六进制特征码字符串，兼容十进制与异常输入 (失败回 0)
        private static int ParseFeatureId(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return 0;
            hex = hex.Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                int v;
                return int.TryParse(hex.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out v) ? v : 0;
            }
            int d;
            return int.TryParse(hex, out d) ? d : 0;
        }

        // 设备条目的最终显示名：有别名用别名，否则回退到完整型号名
        private static string DisplayNameOf(ProbeInfo info)
        {
            if (info == null) return "罗技设备";
            if (!string.IsNullOrEmpty(info.Alias)) return info.Alias;
            if (!string.IsNullOrEmpty(info.FullName)) return info.FullName;
            return "罗技设备";
        }

        private void OnToggleShowVoltage(object sender, EventArgs e)
        {
            showVoltage = !showVoltage;
            if (showVoltageMenuItem != null) showVoltageMenuItem.Checked = showVoltage;
            SaveConfig();
            ProcessNotificationsAndUI(); // 立即刷新浮窗显示
        }

        private void OnToggleDebug(object sender, EventArgs e)
        {
            debugEnabled = !debugEnabled;
            if (debugMenuItem != null) debugMenuItem.Checked = debugEnabled;
            SaveConfig();
            if (debugEnabled)
            {
                // 追加一条开启标记，日志不再清空、跨启动累积
                LogDebug("=== 调试日志已通过托盘菜单开启 ===");
            }
        }

        private void OnToggleHistory(object sender, EventArgs e)
        {
            historyEnabled = !historyEnabled;
            if (historyMenuItem != null) historyMenuItem.Checked = historyEnabled;
            SaveConfig();
        }

        // 开机启动：写/删 HKCU\...\Run 下的注册表值 (无需管理员)。注册表本身即真相源，
        // 不存进 config.json，避免两边不一致。切换后立即按当前实际状态回写菜单勾选。
        private void OnToggleAutoStart(object sender, EventArgs e)
        {
            bool enable = !IsAutoStartEnabled();
            SetAutoStart(enable);
            // 以注册表的实际结果为准刷新勾选 (写失败时不会误显示为已开启)
            if (autoStartMenuItem != null) autoStartMenuItem.Checked = IsAutoStartEnabled();
        }

        // HKCU 下的开机启动注册表项位置与值名
        private const string AutoStartRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartValueName = "LogitechBatteryMonitor";

        // 当前 exe 的全路径，用引号包裹以兼容路径含空格的情况
        private static string AutoStartCommand()
        {
            return "\"" + Application.ExecutablePath + "\"";
        }

        // 读注册表判断开机启动是否已开启 (值存在即视为开启)
        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AutoStartValueName);
                    return val != null && !string.IsNullOrEmpty(val.ToString());
                }
            }
            catch
            {
                return false;
            }
        }

        // 写/删开机启动注册表值。enable=true 写入当前 exe 路径，false 删除该值。
        private void SetAutoStart(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        key.SetValue(AutoStartValueName, AutoStartCommand());
                    }
                    else
                    {
                        if (key.GetValue(AutoStartValueName) != null) key.DeleteValue(AutoStartValueName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                LogDebug("设置开机启动失败: " + ex.Message);
            }
        }

        // 若开机启动已开启，用当前 exe 路径刷新注册表值——exe 被移动后自愈，永远指向正确位置。
        private void RefreshAutoStartPathIfEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoStartRunKey, true))
                {
                    if (key == null) return;
                    object val = key.GetValue(AutoStartValueName);
                    if (val == null) return; // 未开启，不动
                    string current = AutoStartCommand();
                    if (!string.Equals(val.ToString(), current, StringComparison.OrdinalIgnoreCase))
                    {
                        key.SetValue(AutoStartValueName, current);
                        LogDebug("开机启动路径已自愈刷新为: " + current);
                    }
                }
            }
            catch (Exception ex)
            {
                LogDebug("刷新开机启动路径失败: " + ex.Message);
            }
        }

        // 刷新两个带当前值的菜单项文字，单一来源，构造时与值变更后统一调用
        private void RefreshValueMenuLabels()
        {
            if (thresholdMenuItem != null) thresholdMenuItem.Text = L("menu_threshold", lowBatteryThreshold);
            if (pollIntervalMenuItem != null) pollIntervalMenuItem.Text = L("menu_interval", pollIntervalSec);
        }

        // 按当前语言构建托盘右键菜单。构造时与语言切换后统一调用，保证整份菜单文案随语言更新。
        private ContextMenu BuildContextMenu()
        {
            showVoltageMenuItem = new MenuItem(L("menu_show_voltage"), OnToggleShowVoltage);
            showVoltageMenuItem.Checked = showVoltage;

            debugMenuItem = new MenuItem(L("menu_debug_log"), OnToggleDebug);
            debugMenuItem.Checked = debugEnabled;

            historyMenuItem = new MenuItem(L("menu_history"), OnToggleHistory);
            historyMenuItem.Checked = historyEnabled;

            autoStartMenuItem = new MenuItem(L("menu_autostart"), OnToggleAutoStart);
            autoStartMenuItem.Checked = IsAutoStartEnabled();

            thresholdMenuItem = new MenuItem("", OnSetThreshold);
            pollIntervalMenuItem = new MenuItem("", OnSetPollInterval);
            RefreshValueMenuLabels();

            languageMenuItem = new MenuItem(L("menu_language"), OnToggleLanguage);

            return new ContextMenu(new MenuItem[] {
                new MenuItem(L("menu_check_now"), OnForceCheck),
                new MenuItem(L("menu_set_alias"), OnSetAlias),
                new MenuItem(L("menu_ignore_devices"), OnSetIgnoreDevices),
                thresholdMenuItem,
                pollIntervalMenuItem,
                showVoltageMenuItem,
                debugMenuItem,
                historyMenuItem,
                autoStartMenuItem,
                languageMenuItem,
                new MenuItem(L("menu_about"), OnAbout),
                new MenuItem(L("menu_exit"), OnExit)
            });
        }

        // 在中/英之间切换界面语言，持久化并重建整份菜单使文案立即更新
        private void OnToggleLanguage(object sender, EventArgs e)
        {
            language = (language == "en") ? "zh" : "en";
            SaveConfig();
            trayIcon.ContextMenu = BuildContextMenu();
            ProcessNotificationsAndUI(); // 浮窗文案也随之刷新
        }

        private void OnSetThreshold(object sender, EventArgs e)
        {
            if (uiControl == null || !uiControl.IsHandleCreated) return;

            uiControl.BeginInvoke(new Action(() =>
            {
                string input = ShowInputDialog(
                    L("threshold_prompt"),
                    L("threshold_title"),
                    lowBatteryThreshold.ToString(),
                    L("btn_ok"), L("btn_cancel"));

                if (input == null) return; // 用户取消

                int value;
                if (!int.TryParse(input.Trim(), out value) || value < 1 || value > 99)
                {
                    MessageBox.Show(L("threshold_invalid"), L("threshold_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                lowBatteryThreshold = value;
                // 阈值变更后，重置各设备的已通知标志，使其在新阈值下能重新评估并报警
                foreach (var dev in activeDevices) dev.LowBatteryNotified = false;
                SaveConfig();
                RefreshValueMenuLabels(); // 同步菜单上显示的当前值
                ProcessNotificationsAndUI(); // 立即按新阈值刷新
            }));
        }

        private void OnSetPollInterval(object sender, EventArgs e)
        {
            if (uiControl == null || !uiControl.IsHandleCreated) return;

            uiControl.BeginInvoke(new Action(() =>
            {
                string input = ShowInputDialog(
                    L("interval_prompt"),
                    L("interval_title"),
                    pollIntervalSec.ToString(),
                    L("btn_ok"), L("btn_cancel"));

                if (input == null) return; // 用户取消

                int value;
                if (!int.TryParse(input.Trim(), out value) || value < 5 || value > 3600)
                {
                    MessageBox.Show(L("interval_invalid"), L("interval_title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                pollIntervalSec = value;
                SaveConfig();
                RefreshValueMenuLabels(); // 同步菜单上显示的当前值
                // 立即用新间隔重置定时器：1 秒后先跑一次，之后按新周期轮询
                if (monitorTimer != null)
                {
                    monitorTimer.Change(1000, pollIntervalSec * 1000);
                }
            }));
        }

        private void OnSetAlias(object sender, EventArgs e)
        {
            if (uiControl == null || !uiControl.IsHandleCreated) return;

            uiControl.BeginInvoke(new Action(() =>
            {
                if (activeDevices.Count == 0)
                {
                    MessageBox.Show(L("alias_none_body"), L("alias_none_title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                foreach (var dev in activeDevices)
                {
                    // 别名直接存进该设备在 probeCache 里的条目 (按短标签定位)
                    ProbeInfo info;
                    if (string.IsNullOrEmpty(dev.Tag) || !probeCache.TryGetValue(dev.Tag, out info))
                    {
                        continue; // 未记入缓存的设备 (理论上不会发生)，跳过
                    }

                    string input = ShowInputDialog(
                        L("alias_prompt", dev.FullName),
                        L("alias_none_title"),
                        info.Alias ?? "",
                        L("btn_ok"), L("btn_cancel"));

                    if (input == null) continue; // 用户取消

                    input = input.Trim();
                    info.Alias = input.Length == 0 ? null : input;
                    dev.DeviceName = DisplayNameOf(info);
                }

                SaveConfig();
                ProcessNotificationsAndUI(); // 立即刷新托盘显示
            }));
        }

        private class IgnoreDeviceItem
        {
            public string Key;
            public ProbeInfo Info;

            public override string ToString()
            {
                string name = DisplayNameOf(Info);
                if (!string.IsNullOrEmpty(Info.FullName) && !string.Equals(name, Info.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    name += " (" + Info.FullName + ")";
                }
                return name;
            }
        }

        private void OnSetIgnoreDevices(object sender, EventArgs e)
        {
            if (uiControl == null || !uiControl.IsHandleCreated) return;

            uiControl.BeginInvoke(new Action(() =>
            {
                var items = new List<IgnoreDeviceItem>();
                foreach (var kv in probeCache)
                {
                    if (kv.Value == null) continue;
                    items.Add(new IgnoreDeviceItem() { Key = kv.Key, Info = kv.Value });
                }
                if (items.Count == 0)
                {
                    MessageBox.Show(L("ignore_none_body"), L("ignore_title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                items.Sort((a, b) => string.Compare(a.ToString(), b.ToString(), StringComparison.OrdinalIgnoreCase));

                if (!ShowIgnoreDevicesDialog(items, L("ignore_title"), L("ignore_prompt"), L("btn_ok"), L("btn_cancel")))
                {
                    return;
                }

                SaveConfig();
                try
                {
                    PollBatteryStatus(); // 立即按新的忽略列表刷新托盘显示
                }
                catch (Exception ex)
                {
                    LogDebug("应用忽略设备设置时发生异常: " + ex.ToString());
                }
            }));
        }

        private static bool ShowIgnoreDevicesDialog(List<IgnoreDeviceItem> items, string title, string prompt, string okText, string cancelText)
        {
            Form form = new Form();
            Label label = new Label();
            CheckedListBox list = new CheckedListBox();
            Button okButton = new Button();
            Button cancelButton = new Button();

            form.Text = title;
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.MinimizeBox = false;
            form.MaximizeBox = false;
            form.ClientSize = new Size(440, 320);

            label.SetBounds(12, 12, 416, 36);
            label.Text = prompt;
            label.AutoSize = false;

            list.SetBounds(12, 52, 416, 208);
            list.CheckOnClick = true;
            for (int i = 0; i < items.Count; i++)
            {
                list.Items.Add(items[i], items[i].Info.Ignored);
            }

            okButton.SetBounds(260, 272, 80, 26);
            okButton.Text = okText;
            okButton.DialogResult = DialogResult.OK;

            cancelButton.SetBounds(348, 272, 80, 26);
            cancelButton.Text = cancelText;
            cancelButton.DialogResult = DialogResult.Cancel;

            form.Controls.Add(label);
            form.Controls.Add(list);
            form.Controls.Add(okButton);
            form.Controls.Add(cancelButton);
            form.AcceptButton = okButton;
            form.CancelButton = cancelButton;

            DialogResult result = form.ShowDialog();
            bool accepted = result == DialogResult.OK;
            if (accepted)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    items[i].Info.Ignored = list.GetItemChecked(i);
                }
            }
            form.Dispose();
            return accepted;
        }

        // 轻量级输入对话框 (WinForms 无内置 InputBox，手搓一个)。
        // static 方法取不到实例的 L()，故按钮文案由调用方传入。
        private static string ShowInputDialog(string prompt, string title, string defaultValue, string okText, string cancelText)
        {
            Form form = new Form();
            Label label = new Label();
            TextBox textBox = new TextBox();
            Button okButton = new Button();
            Button cancelButton = new Button();

            form.Text = title;
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.MinimizeBox = false;
            form.MaximizeBox = false;
            form.ClientSize = new Size(380, 140);

            label.SetBounds(12, 12, 356, 60);
            label.Text = prompt;
            label.AutoSize = false;

            textBox.SetBounds(12, 78, 356, 24);
            textBox.Text = defaultValue;

            okButton.SetBounds(200, 108, 80, 26);
            okButton.Text = okText;
            okButton.DialogResult = DialogResult.OK;

            cancelButton.SetBounds(288, 108, 80, 26);
            cancelButton.Text = cancelText;
            cancelButton.DialogResult = DialogResult.Cancel;

            form.Controls.Add(label);
            form.Controls.Add(textBox);
            form.Controls.Add(okButton);
            form.Controls.Add(cancelButton);
            form.AcceptButton = okButton;
            form.CancelButton = cancelButton;

            DialogResult result = form.ShowDialog();
            string value = textBox.Text;
            form.Dispose();

            return result == DialogResult.OK ? value : null;
        }

        // ==========================================
        // --- Centurion 电量协议 (PRO X 2 LIGHTSPEED 等) ---
        // ==========================================
        // 背景：PRO X 2 (PID 0af7) 不走 HID++。它的电量在 col03 / usagePage 0xFFA0 端点，
        // 用罗技私有的 "Centurion" 协议：报告 ID 0x51、64 字节帧。G HUB 即通过此通道读电量。
        // 协议依据开源项目 HeadsetControl (GPL-2.0) 的实现复刻，已在本机 PRO X 2 实测读到电量。
        //   请求帧 (64B)：[0]=0x51 [1]=0x08 [3]=0x03 [4]=0x1a [6]=0x03 [8]=0x04 [9]=0x0a 其余0
        //   响应判定：    [0]=0x51 [1]=0x0b [8]=0x04，长度>=13
        //   解析：        电量% = packet[10]；packet[12]==0x02 表示充电中
        //   关机包：      [0]=0x51 [1]=0x05 [6]=0x00 (设备关机/未连接)
        //   ACK 包：      [0]=0x51 [1]=0x03；电源事件包：[0]=0x51 [1]=0x05 —— 均跳过继续读
        // 常量 FEATURE_CENTURION / CENTURION_FRAME / CENTURION_REPORT_ID 在成员变量区声明。

        // 向 Centurion 端点发一次电量请求并读取响应。成功时把电量/充电/在线状态写入 dev，返回 true。
        // 关机包 → dev.RawDisconnected=true 返回 true (视为成功读到“已关机”状态，去抖确认在 PollBatteryStatus)。
        // 写失败/读不到有效响应 → 返回 false (上层按采样失败处理)。
        private bool ReadCenturionBattery(IntPtr handle, LogiDevice dev)
        {
            byte[] req = new byte[CENTURION_FRAME];
            req[0] = 0x51; req[1] = 0x08; req[3] = 0x03; req[4] = 0x1a; req[6] = 0x03; req[8] = 0x04; req[9] = 0x0a;

            uint written;
            bool wrote = WriteFile(handle, req, (uint)CENTURION_FRAME, out written, IntPtr.Zero) && written == CENTURION_FRAME;
            if (!wrote)
            {
                // col03 端点声明了输出报告 0x51，WriteFile 一般直接成功；失败则回退 IOCTL 通道
                if (!HidD_SetOutputReport(handle, req, (uint)CENTURION_FRAME))
                {
                    return false;
                }
            }

            // 设备会先回 ACK / 电源事件包，需多读几帧才到电量响应包。
            // 上限对齐 HeadsetControl 的 POLL_ATTEMPTS=8：Centurion 是持续吐遥测的通道，
            // 设备正推送其它事件时，6 帧内可能读不到电量包而误判采样失败，放宽到 8 帧更鲁棒。
            for (int attempt = 0; attempt < 8; attempt++)
            {
                byte[] resp = ReadCenturionFrame(handle);
                if (resp == null) continue;

                // 关机/未连接包
                if (resp.Length >= 7 && resp[0] == 0x51 && resp[1] == 0x05 && resp[6] == 0x00)
                {
                    dev.Voltage = 0;
                    dev.Soc = 0;
                    dev.Charge = ChargeState.Discharging;
                    dev.RawDisconnected = true;
                    return true;
                }
                // 电源事件包 / ACK 包：继续读
                if (resp.Length >= 2 && resp[0] == 0x51 && (resp[1] == 0x05 || resp[1] == 0x03)) continue;
                // 电量响应包
                if (resp.Length >= 13 && resp[0] == 0x51 && resp[1] == 0x0b && resp[8] == 0x04)
                {
                    int level = resp[10];
                    if (level > 100) level = 100;
                    dev.Voltage = 0; // Centurion 给的是百分比，无电压
                    dev.Soc = level;
                    // Centurion 充电字节 packet[12]，本机 PRO X 2 三态全部实测确认：
                    //   0x00 = 放电中，0x02 = 充电中，0x03 = 充满 (ChargingComplete)。兜底：其余未知值按放电。
                    //   注：HeadsetControl 上游把充电写成 0x01 (与本机的 0x02 不符)，但其标注的
                    //   0x03=full 经本机实测证实；Centurion 状态字节编码因固件而异，以本机实测为准。
                    if (resp[12] == 0x02) dev.Charge = ChargeState.Charging;
                    else if (resp[12] == 0x03) dev.Charge = ChargeState.Full;
                    else dev.Charge = ChargeState.Discharging;
                    dev.RawDisconnected = false;
                    // 调试诊断：开启调试日志时转储电量响应帧前 16 字节，便于排查不同固件/批次的
                    // Centurion 充电字节取值 (LogDebug 内部已按 debugEnabled 开关，平时静默不写盘)。
                    if (debugEnabled)
                    {
                        var sbHex = new System.Text.StringBuilder();
                        int dumpLen = Math.Min(16, resp.Length);
                        for (int di = 0; di < dumpLen; di++) sbHex.Append(resp[di].ToString("X2")).Append(' ');
                        LogDebug("  [Centurion 报文] level=" + level + " p12=0x" + resp[12].ToString("X2")
                            + " | " + sbHex.ToString().TrimEnd());
                    }
                    return true;
                }
                // 其它包：继续读
            }
            return false;
        }

        // 读一帧 Centurion 报告：ReadFile 带超时，失败回退 HidD_GetInputReport(buf[0]=0x51)。
        private byte[] ReadCenturionFrame(IntPtr handle)
        {
            byte[] readBuf = new byte[CENTURION_FRAME];
            uint read = 0;
            bool completed = false;
            ThreadPool.QueueUserWorkItem((state) =>
            {
                Thread.Sleep(1000);
                if (!completed) CancelIoEx(handle, IntPtr.Zero);
            });
            bool ok = ReadFile(handle, readBuf, (uint)CENTURION_FRAME, out read, IntPtr.Zero);
            completed = true;
            // 最短的有效 Centurion 帧 (关机包) 也要 7 字节；不足 7 字节是残帧/噪声，丢弃以免白耗一次 attempt
            if (ok && read >= 7) return readBuf;

            byte[] inBuf = new byte[CENTURION_FRAME];
            inBuf[0] = CENTURION_REPORT_ID;
            if (HidD_GetInputReport(handle, inBuf, (uint)CENTURION_FRAME)) return inBuf;
            return null;
        }

        // 把百分比型特征 (0x1000/0x1004) 的状态字节映射为 ChargeState。
        // 依据 g-web BatteryStatus1000：0=放电 1=充电 2=快满(AlmostFull) 3=已充满(Charged)。
        // 3 视为 Full；1/2 为 Charging；其余 (含 0 及错误码 4..7) 一律按放电处理。
        private static ChargeState MapStatus1000(byte status)
        {
            if (status == 3) return ChargeState.Full;
            if (status == 1 || status == 2) return ChargeState.Charging;
            return ChargeState.Discharging;
        }

        // 电量历史 CSV 的状态列标识 (稳定英文，便于机读/绘图)。
        private static string ChargeCsvToken(ChargeState s)
        {
            switch (s)
            {
                case ChargeState.Charging: return "Charging";
                case ChargeState.Full: return "Full";
                case ChargeState.ChargingFault: return "ChargingFault";
                default: return "Discharging";
            }
        }

        // 充电状态 -> 托盘 emoji
        private static string ChargeEmoji(ChargeState s)
        {
            switch (s)
            {
                case ChargeState.Charging: return "⚡";
                case ChargeState.Full: return "🔌";
                case ChargeState.ChargingFault: return "⚠️";
                default: return "🔋";
            }
        }

        // 充电状态 -> 当前语言的状态文案
        private string ChargeStatusText(ChargeState s)
        {
            switch (s)
            {
                case ChargeState.Charging: return L("status_charging");
                case ChargeState.Full: return L("status_full");
                case ChargeState.ChargingFault: return L("status_fault");
                default: return L("status_discharging");
            }
        }

        // ==========================================
        // --- 罗技电压映射算法 ---
        // ==========================================
        // 映射表说明：
        //   index i 对应 SOC = 100 - i，数组按电压降序排列。voltage > voltages[i] 即判为 (100-i)%。
        //   共有 100 个值 (100%~1%)，低于末值则判为 0%。
        //
        //   默认映射表基于 G933 新电池 (测试 20260701164449) 的完整放电曲线标定。
        //   也可通过 config.json 的 voltageTable 字段覆盖，用于适配电池老化或不同型号设备。
        private int MapVoltageToSoc(int voltage)
        {
            for (int i = 0; i < voltageTable.Length; i++)
            {
                if (voltage > voltageTable[i])
                {
                    return voltageTable.Length - i;
                }
            }
            return 0;
        }
    }
}
