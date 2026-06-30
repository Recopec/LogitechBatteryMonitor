using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;

// ============================================================
// 罗技 HID++ 设备诊断工具 (控制台)
// ------------------------------------------------------------
// 目的：对检测不到电量的设备 (如 G PRO X 2)，把它的所有 HID 接口、
// 所有 HID++ 通道、以及通过 0x0001 (FeatureSet) 枚举出的【完整特征表】
// 全部 dump 出来，从而看清它到底用哪个电量特征码，以及通道/索引是多少。
//
// 编译 (Windows 自带 csc)：
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:exe /out:Diag.exe Diag.cs
// 运行：双击或命令行 Diag.exe，输出直接打印到控制台 (也同时写 diag_output.txt)
// ============================================================
namespace LogiDiag
{
    class Diag
    {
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
        // 经 IOCTL 通道收发 report（区别于 WriteFile/ReadFile 走的 read/write 管道）。
        // 某些罗技厂商端点 (如 PRO X 2 的 0xFF13) 拒绝 WriteFile (err=1)，但接受 HidD_SetOutputReport。
        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_SetOutputReport(IntPtr hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);
        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetInputReport(IntPtr hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

        const uint DIGCF_PRESENT = 0x00000002;
        const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        const uint GENERIC_READ = 0x80000000;
        const uint GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 0x00000001;
        const uint FILE_SHARE_WRITE = 0x00000002;
        const uint OPEN_EXISTING = 3;

        // 探测超时给宽一点：诊断不在乎慢，但要尽量不漏 (耳机唤醒可能慢)
        const int TIMEOUT = 1000;

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid interfaceClassGuid; public uint flags; public IntPtr reserved; }
        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort usage; public ushort usagePage;
            public ushort inputReportByteLength; public ushort outputReportByteLength; public ushort featureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] reserved;
        }

        // 已知特征码名字表，便于阅读 dump 结果
        static readonly Dictionary<int, string> KNOWN = new Dictionary<int, string>
        {
            { 0x0000, "Root" }, { 0x0001, "FeatureSet" }, { 0x0003, "DeviceInfo/FwInfo" },
            { 0x0005, "DeviceNameType" }, { 0x1000, "Battery v0 (UnifiedLevel)" },
            { 0x1001, "Battery v1 (Voltage)" }, { 0x1004, "UnifiedBattery v4" },
            { 0x1f20, "ADC Measurement (1f20)" }, { 0x1f00, "?1f00" },
            { 0x0007, "DeviceFriendlyName" }, { 0x1b04, "ReprogControls" },
            { 0x8070, "RGB" }, { 0x8071, "RGB Effects" },
        };

        static System.IO.StreamWriter logFile;
        static int lastWriteErr = 0;
        static void Out(string s) { Console.WriteLine(s); if (logFile != null) logFile.WriteLine(s); }

        static void Main()
        {
            string outPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "diag_output.txt");
            logFile = new System.IO.StreamWriter(outPath, false);
            try
            {
                Out("==== 罗技 HID++ 设备诊断 ====  " + DateTime.Now);
                Out("目的：dump 所有罗技设备的完整特征表，定位电量特征码与通道。\r\n");
                EnumerateAll();
            }
            catch (Exception ex) { Out("致命异常: " + ex); }
            finally { logFile.Flush(); logFile.Close(); }

            Console.WriteLine("\r\n诊断完成，结果已写入 diag_output.txt。");
        }

        static void EnumerateAll()
        {
            Guid hidGuid; HidD_GetHidGuid(out hidGuid);
            IntPtr set = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1)) { Out("SetupDiGetClassDevs 失败"); return; }
            try
            {
                SP_DEVICE_INTERFACE_DATA ifd = new SP_DEVICE_INTERFACE_DATA();
                ifd.cbSize = (uint)Marshal.SizeOf(ifd);
                uint idx = 0;
                while (SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, idx++, ref ifd))
                {
                    uint need = 0;
                    SetupDiGetDeviceInterfaceDetail(set, ref ifd, IntPtr.Zero, 0, ref need, IntPtr.Zero);
                    if (need == 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal((int)need);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (SetupDiGetDeviceInterfaceDetail(set, ref ifd, buf, need, ref need, IntPtr.Zero))
                        {
                            string path = Marshal.PtrToStringAuto(new IntPtr(buf.ToInt64() + 4));
                            if (path != null && path.IndexOf("vid_046d", StringComparison.OrdinalIgnoreCase) >= 0)
                                InspectInterface(path);
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        static void InspectInterface(string path)
        {
            Out("----------------------------------------------------------------");
            Out("接口: " + ShortTag(path));
            Out("  完整路径: " + path);

            IntPtr h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) { Out("  打不开 (错误码 " + Marshal.GetLastWin32Error() + ")，跳过"); return; }
            try
            {
                // UsagePage
                IntPtr pp;
                if (HidD_GetPreparsedData(h, out pp))
                {
                    HIDP_CAPS caps = new HIDP_CAPS();
                    if (HidP_GetCaps(pp, ref caps) >= 0)
                    {
                        // 放宽：罗技 HID++ 控制端点都落在厂商自定义页段 0xFF00–0xFFFF。
                        // 旧白名单只认 0xFF00/0xFF43，漏掉了 G PRO X 2 的 0xFF13。
                        bool ctrl = caps.usagePage >= 0xFF00 && caps.usagePage <= 0xFFFF;
                        Out("  UsagePage=0x" + caps.usagePage.ToString("X") + " Usage=0x" + caps.usage.ToString("X") + "  inLen=" + caps.inputReportByteLength + " outLen=" + caps.outputReportByteLength + (ctrl ? "  (HID++ 控制端点)" : "  (非控制端点，跳过 HID++ 探测)"));
                        // 关键：写缓冲必须严格等于端点的 outputReportByteLength，否则 WriteFile 报 err=87。
                        // HID++ 报文仍是开头 20 字节 (0x11...)，其余补零到该长度。读缓冲同理用 inputReportByteLength。
                        sendBufLen = caps.outputReportByteLength > 0 ? caps.outputReportByteLength : 20;
                        readBufLen = caps.inputReportByteLength > 0 ? caps.inputReportByteLength : 20;
                        HidD_FreePreparsedData(pp);
                        if (!ctrl) { TryProductString(h); return; }
                    }
                    else { HidD_FreePreparsedData(pp); Out("  HidP_GetCaps 失败"); return; }
                }
                else { Out("  HidD_GetPreparsedData 失败"); return; }

                TryProductString(h);

                // 遍历通道，找连通的
                int[] channels = { 0xFF, 1, 2, 3, 4, 5, 6 };
                foreach (int ch in channels)
                {
                    int rtt;
                    byte[] resp = Send(h, ch, 0x00, 0x01, out rtt); // Root.GetProtocolVersion
                    bool connected = resp != null && ((resp[2] == 0x00 && resp[3] == 0x10) || resp[2] == 0xFF || resp[1] == 0xFF);
                    if (!connected)
                    {
                        string why = resp == null
                            ? (lastWriteErr != 0 ? "写失败 err=" + lastWriteErr : "读超时 " + rtt + "ms")
                            : "异常包";
                        Out("    通道 " + ch + ": 无响应/不通 (" + why + ")");
                        continue;
                    }
                    Out("    通道 " + ch + ": 连通 (" + rtt + "ms, via " + lastSendVia + ") ===> 枚举完整特征表");
                    DumpFeatureTable(h, ch);
                }
            }
            finally { CloseHandle(h); }
        }

        static void TryProductString(IntPtr h)
        {
            var sb = new System.Text.StringBuilder(256);
            if (HidD_GetProductString(h, sb, 512))
            {
                string s = sb.ToString().Trim();
                if (!string.IsNullOrEmpty(s)) Out("  USB 产品名: " + s);
            }
        }

        // 通过 0x0001 FeatureSet 枚举设备支持的全部特征，逐个打印；
        // 对疑似电量特征 (0x1000/0x1001/0x1004/0x1f20 等) 额外尝试读一次原始数据。
        static void DumpFeatureTable(IntPtr h, int ch)
        {
            // 1. 找 0x0001 的索引 (用 Root.GetFeature)
            int fsIndex = GetFeatureIndex(h, ch, 0x0001);
            if (fsIndex <= 0)
            {
                Out("      [!] 设备不支持 0x0001 FeatureSet，退回逐个试探已知电量特征");
                ProbeKnownBattery(h, ch);
                return;
            }

            // 2. featureCount = FeatureSet.func0
            int rtt;
            byte[] cnt = Send(h, ch, fsIndex, 0x00, out rtt);
            if (cnt == null) { Out("      [!] 读取特征数量失败"); return; }
            int count = cnt[4];
            Out("      特征总数: " + count + " (含索引 0..)");

            // 3. 逐个 featureId = FeatureSet.func1(index)
            for (int i = 0; i <= count; i++)
            {
                byte[] f = Send(h, ch, fsIndex, 0x01, out rtt, (byte)i);
                if (f == null) { Out("        [" + i + "] 读取失败"); continue; }
                int id = (f[4] << 8) | f[5];
                byte flags = f[6];
                string tags = "";
                if ((flags & 0x80) != 0) tags += " obsolete";
                if ((flags & 0x40) != 0) tags += " hidden";
                if ((flags & 0x20) != 0) tags += " internal";
                string name = KNOWN.ContainsKey(id) ? KNOWN[id] : "";
                bool isBattery = (id >= 0x1000 && id <= 0x1004) || id == 0x1f20 || id == 0x1f1f || id == 0x1f21;
                string mark = isBattery ? "  <==== 疑似电量特征!" : "";
                Out("        idx " + i.ToString().PadLeft(2) + " -> 0x" + id.ToString("X4") + "  " + name + tags + mark);

                if (isBattery)
                {
                    // 尝试读一次该特征 func0，dump 原始字节
                    byte[] b = Send(h, ch, i, 0x00, out rtt);
                    if (b != null) Out("              func0 原始: " + Hex(b));
                    byte[] b1 = Send(h, ch, i, 0x01, out rtt);
                    if (b1 != null) Out("              func1 原始: " + Hex(b1));
                }
            }
        }

        static void ProbeKnownBattery(IntPtr h, int ch)
        {
            int[] feats = { 0x1f20, 0x1004, 0x1001, 0x1000 };
            foreach (int fid in feats)
            {
                int fi = GetFeatureIndex(h, ch, fid);
                Out("        0x" + fid.ToString("X4") + " -> " + (fi > 0 ? "支持, 索引 " + fi : "不支持"));
            }
        }

        static int GetFeatureIndex(IntPtr h, int ch, int featureId)
        {
            int rtt;
            byte[] r = Send(h, ch, 0x00, 0x00, out rtt, (byte)((featureId >> 8) & 0xFF), (byte)(featureId & 0xFF));
            if (r == null) return 0;
            if (r[2] != 0x00 || r[3] != 0x00) return -1;
            return r[4] > 0 ? r[4] : -1;
        }

        // 发送一个 HID++ 长报告，带超时取消，返回前 20 字节响应或 null。
        // 关键：写/读缓冲必须严格等于端点的 output/inputReportByteLength (用 0 填充)，
        // 否则 WriteFile 报 err=87 (参数错)。HID++ 报文本身仍是开头那 20 字节。
        static byte[] Send(IntPtr h, int deviceIndex, int featIndex, int func, out int rttMs, params byte[] payload)
        {
            int wlen = sendBufLen > 0 ? sendBufLen : 20;
            byte[] req = new byte[wlen];
            req[0] = 0x11; req[1] = (byte)deviceIndex; req[2] = (byte)featIndex; req[3] = (byte)(func << 4);
            if (payload != null) for (int i = 0; i < payload.Length && 4 + i < wlen; i++) req[4 + i] = payload[i];

            rttMs = -1;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            uint written;
            bool wrote = WriteFile(h, req, (uint)wlen, out written, IntPtr.Zero) && written == wlen;
            if (!wrote)
            {
                // WriteFile 失败时回退用 HidD_SetOutputReport (走 IOCTL 而非 write 管道)。
                lastWriteErr = Marshal.GetLastWin32Error();
                bool setOk = HidD_SetOutputReport(h, req, (uint)wlen);
                lastSendVia = setOk ? "SetOutputReport" : "都失败";
                if (!setOk) return null;
            }
            else
            {
                lastWriteErr = 0;
                lastSendVia = "WriteFile";
            }

            int rlen = readBufLen > 0 ? readBufLen : 20;
            byte[] readBuf = new byte[rlen];
            uint read = 0;
            bool done = false;
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(TIMEOUT); if (!done) CancelIoEx(h, IntPtr.Zero); });
            bool ok = ReadFile(h, readBuf, (uint)rlen, out read, IntPtr.Zero);
            done = true; sw.Stop(); rttMs = (int)sw.ElapsedMilliseconds;

            // 读到则返回前 20 字节 (HID++ 报文本体)；若读超时，补一发 GetInputReport 兜底
            byte[] head = new byte[20];
            if (ok && read >= 20) { Array.Copy(readBuf, head, 20); return head; }
            if (HidD_GetInputReport(h, readBuf, (uint)rlen)) { Array.Copy(readBuf, head, 20); return head; }
            return null;
        }

        static string lastSendVia = "";
        static int sendBufLen = 20; // 当前端点要求的写缓冲长度 (= outputReportByteLength)，按它补零
        static int readBufLen = 20; // 当前端点要求的读缓冲长度 (= inputReportByteLength)

        static string Hex(byte[] b)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("X2")).Append(' ');
            return sb.ToString().Trim();
        }

        static string ShortTag(string path)
        {
            if (string.IsNullOrEmpty(path)) return "?";
            var parts = new List<string>();
            foreach (string key in new[] { "pid_", "mi_", "col" })
            {
                int i = path.IndexOf(key, StringComparison.OrdinalIgnoreCase);
                if (i < 0) continue;
                int j = i + key.Length, e = j;
                while (e < path.Length && Uri.IsHexDigit(path[e])) e++;
                if (e > j) parts.Add(key + path.Substring(j, e - j));
            }
            return parts.Count > 0 ? string.Join(" ", parts.ToArray()) : "?";
        }
    }
}
