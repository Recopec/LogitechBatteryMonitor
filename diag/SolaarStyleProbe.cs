using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;

// ============================================================
// Solaar 式 HID++ 探测 (Windows 版)
// ------------------------------------------------------------
// 背景 (已确认的事实)：
//   - PRO X 2 的 0xFF13 端点只声明输出报告 ID 0x06 / 输入 0x07，没有 0x10/0x11。
//   - 经典 HID++ 用报告 ID 0x10(short,7B)/0x11(long,20B)。Windows WriteFile 会校验
//     报告 ID 必须在报告描述符里声明过，所以发 0x11 → err=87。
//   - Solaar(Linux hidraw) 不受此限，直接 GetInputReport(0x10/0x11) 判 HID++。
//
// 本探针：对 PRO X 2 每个接口，分别尝试
//   (A) HidD_GetInputReport(buf[0]=0x10, 7B) 和 (buf[0]=0x11, 20B) —— 走 IOCTL，
//       绕开 WriteFile 的报告 ID 校验，看能否拿到 HID++ 输入报告。
//   (B) HidD_SetOutputReport 发 0x10 短帧 / 0x11 长帧 Root.GetProtocolVersion，
//       再 GetInputReport 读应答。
// 目的：判定 PRO X 2 在 Windows 下到底能不能走经典 HID++。零持久化、零副作用。
//   csc /target:exe /out:SolaarStyleProbe.exe SolaarStyleProbe.cs
// ============================================================
namespace LogiDiag
{
    class SolaarStyleProbe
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
        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetPreparsedData(IntPtr hidDeviceObject, out IntPtr preparsedData);
        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_FreePreparsedData(IntPtr preparsedData);
        [DllImport("hid.dll", SetLastError = true)]
        static extern int HidP_GetCaps(IntPtr preparsedData, ref HIDP_CAPS caps);
        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetProductString(IntPtr hidDeviceObject, [Out] System.Text.StringBuilder buffer, uint bufferLength);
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

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid interfaceClassGuid; public uint flags; public IntPtr reserved; }
        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort usage; public ushort usagePage;
            public ushort inputReportByteLength; public ushort outputReportByteLength; public ushort featureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] reserved;
        }

        static System.IO.StreamWriter logFile;
        static void Out(string s) { Console.WriteLine(s); if (logFile != null) logFile.WriteLine(s); }

        static void Main()
        {
            string outPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "solaar_probe_output.txt");
            logFile = new System.IO.StreamWriter(outPath, false);
            try
            {
                Out("==== Solaar 式 HID++ 探测 (Windows) ====  " + DateTime.Now);
                Out("对 PRO X 2 每个接口试 GetInputReport(0x10/0x11) 与 SetOutputReport(0x10/0x11)。\r\n");
                EnumerateAll();
            }
            catch (Exception ex) { Out("致命异常: " + ex); }
            finally { logFile.Flush(); logFile.Close(); }
            Console.WriteLine("\r\n完成，结果已写入 solaar_probe_output.txt。");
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
                            // 只看 PRO X 2 (pid_0af7) 的接口
                            if (path != null && path.IndexOf("pid_0af7", StringComparison.OrdinalIgnoreCase) >= 0)
                                Inspect(path);
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        static void Inspect(string path)
        {
            Out("----------------------------------------------------------------");
            Out("接口: " + ShortTag(path));
            IntPtr h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) { Out("  打不开 err=" + Marshal.GetLastWin32Error()); return; }
            try
            {
                int inLen = 64, outLen = 64;
                IntPtr pp;
                if (HidD_GetPreparsedData(h, out pp))
                {
                    HIDP_CAPS caps = new HIDP_CAPS();
                    if (HidP_GetCaps(pp, ref caps) >= 0)
                    {
                        inLen = caps.inputReportByteLength; outLen = caps.outputReportByteLength;
                        Out("  UsagePage=0x" + caps.usagePage.ToString("X") + " inLen=" + inLen + " outLen=" + outLen);
                    }
                    HidD_FreePreparsedData(pp);
                }

                // (A) Solaar 式判定：GetInputReport(0x10) short / (0x11) long
                TryGetInput(h, 0x10, 7,  "GetInputReport short 0x10");
                TryGetInput(h, 0x11, 20, "GetInputReport long  0x11");

                // (B) SetOutputReport 发 Root.GetProtocolVersion，再 GetInputReport 读
                //    short: [0x10][devidx][featidx=0][func=0x10|sw=0x0B? 这里用 0x1B][ping payload]
                //    经典 ping: Root(0).func1 GetProtocolVersion，参数随意，回包含版本
                TrySendThenRead(h, 0x10, 7,  0xFF, "SetOutput short 0x10 ch=FF");
                TrySendThenRead(h, 0x11, 20, 0xFF, "SetOutput long  0x11 ch=FF");
                TrySendThenRead(h, 0x11, 20, 0x01, "SetOutput long  0x11 ch=01");
            }
            finally { CloseHandle(h); }
        }

        // GetInputReport：buf[0]=报告ID，调用后看回包首字节
        static void TryGetInput(IntPtr h, byte reportId, int len, string label)
        {
            byte[] buf = new byte[Math.Max(len, 1)];
            buf[0] = reportId;
            bool ok = HidD_GetInputReport(h, buf, (uint)buf.Length);
            if (ok)
                Out("    [" + label + "] OK 回包: " + Hex(buf));
            else
                Out("    [" + label + "] 失败 err=" + Marshal.GetLastWin32Error());
        }

        // SetOutputReport 发 Root.GetProtocolVersion，sleep 后 GetInputReport 读应答
        static void TrySendThenRead(IntPtr h, byte reportId, int len, byte devIdx, string label)
        {
            byte[] req = new byte[len];
            req[0] = reportId;
            req[1] = devIdx;
            req[2] = 0x00;        // 特征索引 0 = Root
            req[3] = 0x11;        // func1<<4 | sw_id=0x01 (GetProtocolVersion=func1)
            req[4] = 0x00; req[5] = 0x00; req[6] = 0xAA; // ping marker
            bool setOk = HidD_SetOutputReport(h, req, (uint)len);
            if (!setOk)
            {
                Out("    [" + label + "] SetOutputReport 失败 err=" + Marshal.GetLastWin32Error());
                return;
            }
            Thread.Sleep(devIdx == 0xFF ? 30 : 700);
            // 读应答：HID++ 应答报告 ID 与请求同 (short→0x10, long→0x11)
            byte[] rbuf = new byte[len];
            rbuf[0] = reportId;
            bool gotOk = HidD_GetInputReport(h, rbuf, (uint)len);
            if (gotOk)
                Out("    [" + label + "] SetOutput OK → 应答: " + Hex(rbuf));
            else
                Out("    [" + label + "] SetOutput OK 但读应答失败 err=" + Marshal.GetLastWin32Error());
        }

        static string Hex(byte[] b)
        {
            var sb = new System.Text.StringBuilder();
            int n = Math.Min(b.Length, 20);
            for (int i = 0; i < n; i++) sb.Append(b[i].ToString("X2")).Append(' ');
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
