using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;

// ============================================================
// 实验：用报告 ID 0x06(写)/0x07(读) + 62 字节帧，对 PRO X 2 的 0xFF13 端点
// 发 HID++ 报文，验证能否连通并读到电量。
//
// 背景：ReportIdProbe 已证明 PRO X 2 的 0xFF13 端点真实声明的报告 ID 是
//   输出 0x06 / 输入 0x07，而非经典 HID++ 的 0x11。之前一直发 0x11 → err=87。
//
// 假设：HID++ 内部结构不变 (byte[1]=设备索引, [2]=特征索引, [3]=func<<4, [4..]=参数)，
//   仅报告 ID 与帧长不同。本工具按此假设收发。
//
// 只对 PRO X 2 (pid_0af7) 的控制端点操作，零持久化、零副作用。
//   csc /target:exe /out:Hidpp06Probe.exe Hidpp06Probe.cs
// ============================================================
namespace LogiDiag
{
    class Hidpp06Probe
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

        static System.IO.StreamWriter logFile;
        static int outLen = 62, inLen = 62;
        static byte OUT_REPORT_ID = 0x06;   // 0xFF13 端点声明的输出报告 ID
        static byte IN_REPORT_ID = 0x07;    // 0xFF13 端点声明的输入报告 ID
        static void Out(string s) { Console.WriteLine(s); if (logFile != null) logFile.WriteLine(s); }

        static void Main()
        {
            string outPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hidpp06_output.txt");
            logFile = new System.IO.StreamWriter(outPath, false);
            try
            {
                Out("==== PRO X 2 报告ID 0x06/0x07 收发实验 ====  " + DateTime.Now);
                Out("假设：0xFF13 端点用报告 ID 0x06(写)/0x07(读)，HID++ 内部结构不变。\r\n");
                EnumerateAll();
            }
            catch (Exception ex) { Out("致命异常: " + ex); }
            finally { logFile.Flush(); logFile.Close(); }
            Console.WriteLine("\r\n完成，结果已写入 hidpp06_output.txt。");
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
                            // 只看 PRO X 2 的 0xFF13 控制端点 (col02)
                            if (path != null && path.IndexOf("pid_0af7", StringComparison.OrdinalIgnoreCase) >= 0
                                && path.IndexOf("col02", StringComparison.OrdinalIgnoreCase) >= 0)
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
            Out("接口: " + path);
            IntPtr h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) { Out("  打不开 err=" + Marshal.GetLastWin32Error()); return; }
            try
            {
                IntPtr pp;
                if (HidD_GetPreparsedData(h, out pp))
                {
                    HIDP_CAPS caps = new HIDP_CAPS();
                    if (HidP_GetCaps(pp, ref caps) >= 0)
                    {
                        outLen = caps.outputReportByteLength > 0 ? caps.outputReportByteLength : 62;
                        inLen = caps.inputReportByteLength > 0 ? caps.inputReportByteLength : 62;
                        Out("  outLen=" + outLen + " inLen=" + inLen);
                    }
                    HidD_FreePreparsedData(pp);
                }

                // 逐通道发 Root.GetProtocolVersion (特征索引0, func1)，看哪条连通
                int[] channels = { 0xFF, 1, 2, 3, 4, 5, 6 };
                foreach (int ch in channels)
                {
                    byte[] resp = Send(h, ch, 0x00, 0x01, "Root.GetProtocolVersion ch=" + ch);
                    if (resp == null) continue;
                    bool connected = (resp[2] == 0x00 && resp[3] == 0x10) || resp[2] == 0xFF || resp[1] == 0xFF;
                    Out("    -> 通道 " + ch + (connected ? " 疑似连通" : " 有回包但非预期") + "，继续在此通道查电量特征");
                    if (connected)
                    {
                        TryBattery(h, ch);
                        break;
                    }
                }
            }
            finally { CloseHandle(h); }
        }

        static void TryBattery(IntPtr h, int ch)
        {
            int[] feats = { 0x1f20, 0x1004, 0x1001, 0x1000 };
            foreach (int fid in feats)
            {
                byte[] r = Send(h, ch, 0x00, 0x00, "GetFeature 0x" + fid.ToString("X4"),
                    (byte)((fid >> 8) & 0xFF), (byte)(fid & 0xFF));
                if (r == null) { Out("      0x" + fid.ToString("X4") + " 查询无回包"); continue; }
                int fi = r[4];
                Out("      0x" + fid.ToString("X4") + " 特征索引 = " + fi + (fi > 0 ? " 支持" : " 不支持"));
                if (fi > 0)
                {
                    int func = fid == 0x1004 ? 0x01 : 0x00;
                    byte[] b = Send(h, ch, fi, func, "读电量 0x" + fid.ToString("X4"));
                    if (b != null)
                    {
                        Out("        电量原始: " + Hex(b));
                        if (fid == 0x1f20 || fid == 0x1001)
                        {
                            int mv = (b[4] << 8) | b[5];
                            Out("        => 电压 " + mv + " mV");
                        }
                        else
                        {
                            Out("        => 电量 " + b[4] + " %");
                        }
                    }
                }
            }
        }

        // 用报告 ID 0x06 写、按 inLen 读。HID++ 报文体放在 [1..]：
        //   [0]=报告ID, [1]=设备索引, [2]=特征索引, [3]=func<<4, [4..]=参数
        static byte[] Send(IntPtr h, int deviceIndex, int featIndex, int func, string label, params byte[] payload)
        {
            byte[] req = new byte[outLen];
            req[0] = OUT_REPORT_ID;
            req[1] = (byte)deviceIndex;
            req[2] = (byte)featIndex;
            req[3] = (byte)(func << 4);
            if (payload != null) for (int i = 0; i < payload.Length && 4 + i < outLen; i++) req[4 + i] = payload[i];

            uint written;
            bool wrote = WriteFile(h, req, (uint)outLen, out written, IntPtr.Zero) && written == outLen;
            string via;
            if (!wrote)
            {
                int werr = Marshal.GetLastWin32Error();
                bool setOk = HidD_SetOutputReport(h, req, (uint)outLen);
                via = setOk ? "SetOutputReport" : ("都失败 wErr=" + werr);
                if (!setOk) { Out("    [" + label + "] 写失败 (" + via + ")"); return null; }
            }
            else via = "WriteFile";

            byte[] readBuf = new byte[inLen];
            uint read = 0;
            bool done = false;
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(TIMEOUT); if (!done) CancelIoEx(h, IntPtr.Zero); });
            bool ok = ReadFile(h, readBuf, (uint)inLen, out read, IntPtr.Zero);
            int rdErr = ok ? 0 : Marshal.GetLastWin32Error();
            done = true;

            if (ok && read >= 7)
            {
                Out("    [" + label + "] via " + via + " ReadFile 回包 " + read + "B: " + Hex(readBuf));
                byte[] head = new byte[20];
                Array.Copy(readBuf, head, Math.Min(20, readBuf.Length));
                return head;
            }
            Out("    [" + label + "] via " + via + " ReadFile 无回包 (ok=" + ok + " read=" + read + " err=" + rdErr + ")");

            // 读超时兜底：GetInputReport 要求 buf[0] 预置成想读的输入报告 ID (0x07)，否则 err=87。
            byte[] inBuf = new byte[inLen];
            inBuf[0] = IN_REPORT_ID;
            if (HidD_GetInputReport(h, inBuf, (uint)inLen))
            {
                Out("    [" + label + "] (GetInputReport id=0x" + IN_REPORT_ID.ToString("X2") + ") 回包: " + Hex(inBuf));
                byte[] head = new byte[20];
                Array.Copy(inBuf, head, Math.Min(20, inBuf.Length));
                return head;
            }
            Out("    [" + label + "] GetInputReport(id=0x" + IN_REPORT_ID.ToString("X2") + ") 也失败 err=" + Marshal.GetLastWin32Error());
            return null;
        }

        static string Hex(byte[] b)
        {
            var sb = new System.Text.StringBuilder();
            int n = Math.Min(b.Length, 20);
            for (int i = 0; i < n; i++) sb.Append(b[i].ToString("X2")).Append(' ');
            return sb.ToString().Trim();
        }
    }
}
