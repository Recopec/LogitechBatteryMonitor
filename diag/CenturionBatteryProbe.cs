using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;

// ============================================================
// Centurion 电量协议探针 (PRO X 2)
// ------------------------------------------------------------
// 依据 HeadsetControl 权威实现 (GPL-2.0) 复刻：
//   logitech_gpro_x2_lightspeed.hpp + protocols/logitech_centurion_protocol.hpp
//
// 已确认事实：
//   - PRO X 2 电量走 Centurion 协议 (非 HID++)，端点 col03 / usagePage 0xFFA0，
//     报告 ID 0x51，64 字节帧。col03 描述符确实声明了输出/输入报告 ID 0x51，
//     所以 WriteFile 应当接受 (区别于 0xFF13 端点拒收 0x11)。
//
// getBattery 的【裸包快路径】(不需要 bridge 特征发现)：
//   请求 64B: [0]=0x51 [1]=0x08 [3]=0x03 [4]=0x1a [6]=0x03 [8]=0x04 [9]=0x0a 其余0
//   响应判定: [0]=0x51 [1]=0x0b [8]=0x04，长度>=13
//   解析:     电量% = packet[10]；packet[12]==0x02 表示充电中
//   关机包:   [0]=0x51 [1]=0x05 [6]=0x00
//
// 本探针只读电量，零持久化、零写配置。只操作 PRO X 2 (pid_0af7) 的 col03。
//   csc /target:exe /out:CenturionBatteryProbe.exe CenturionBatteryProbe.cs
// ============================================================
namespace LogiDiag
{
    class CenturionBatteryProbe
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

        const byte REPORT_ID = 0x51;
        const int FRAME = 64;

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
        static int outLen = FRAME, inLen = FRAME;
        static void Out(string s) { Console.WriteLine(s); if (logFile != null) logFile.WriteLine(s); }

        static void Main()
        {
            string outPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "centurion_output.txt");
            logFile = new System.IO.StreamWriter(outPath, false);
            try
            {
                Out("==== Centurion 电量协议探针 (PRO X 2) ====  " + DateTime.Now);
                Out("端点 col03 / 0xFFA0 / 报告ID 0x51，发裸包电量请求。\r\n");
                EnumerateAll();
            }
            catch (Exception ex) { Out("致命异常: " + ex); }
            finally { logFile.Flush(); logFile.Close(); }
            Console.WriteLine("\r\n完成，结果已写入 centurion_output.txt。");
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
                            // PRO X 2 的 col03 (0xFFA0) 控制端点
                            if (path != null && path.IndexOf("pid_0af7", StringComparison.OrdinalIgnoreCase) >= 0
                                && path.IndexOf("col03", StringComparison.OrdinalIgnoreCase) >= 0)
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
                        outLen = caps.outputReportByteLength > 0 ? caps.outputReportByteLength : FRAME;
                        inLen = caps.inputReportByteLength > 0 ? caps.inputReportByteLength : FRAME;
                        Out("  UsagePage=0x" + caps.usagePage.ToString("X") + " outLen=" + outLen + " inLen=" + inLen);
                    }
                    HidD_FreePreparsedData(pp);
                }

                // 裸包电量请求 (buildBatteryRequest)
                byte[] req = new byte[outLen];
                req[0] = 0x51; req[1] = 0x08; req[3] = 0x03; req[4] = 0x1a; req[6] = 0x03; req[8] = 0x04; req[9] = 0x0a;

                uint written;
                bool wrote = WriteFile(h, req, (uint)outLen, out written, IntPtr.Zero) && written == outLen;
                string via;
                if (!wrote)
                {
                    int werr = Marshal.GetLastWin32Error();
                    bool setOk = HidD_SetOutputReport(h, req, (uint)outLen);
                    via = setOk ? "SetOutputReport" : ("都失败 wErr=" + werr);
                    Out("  写电量请求: " + (setOk ? "WriteFile失败(err=" + werr + ")→SetOutputReport成功" : ("两者都失败 wErr=" + werr)));
                    if (!setOk) return;
                }
                else { via = "WriteFile"; Out("  写电量请求: WriteFile 成功 (" + written + "B)"); }

                // 读多个包，找电量响应 [0]=0x51 [1]=0x0b [8]=0x04
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    byte[] resp = ReadOne(h);
                    if (resp == null) { Out("    [读 " + attempt + "] 无回包"); continue; }
                    Out("    [读 " + attempt + "] " + Hex(resp, 64));

                    if (resp.Length >= 7 && resp[0] == 0x51 && resp[1] == 0x05 && resp[6] == 0x00)
                    { Out("      => 关机/未连接包"); continue; }
                    if (resp.Length >= 2 && resp[0] == 0x51 && resp[1] == 0x05)
                    { Out("      => 电源事件包，继续"); continue; }
                    if (resp.Length >= 2 && resp[0] == 0x51 && resp[1] == 0x03)
                    { Out("      => ACK 包，继续"); continue; }
                    if (resp.Length >= 13 && resp[0] == 0x51 && resp[1] == 0x0b && resp[8] == 0x04)
                    {
                        int level = resp[10];
                        bool charging = resp[12] == 0x02;
                        Out("      ★ 电量响应包！电量 = " + level + "%  " + (charging ? "充电中" : "放电中"));
                        return;
                    }
                    Out("      => 非电量包，继续");
                }
                Out("  未在 6 个回包内找到电量响应包");
            }
            finally { CloseHandle(h); }
        }

        // 读一帧：ReadFile 带超时，失败回退 GetInputReport(buf[0]=0x51)
        static byte[] ReadOne(IntPtr h)
        {
            byte[] readBuf = new byte[inLen];
            uint read = 0;
            bool done = false;
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(TIMEOUT); if (!done) CancelIoEx(h, IntPtr.Zero); });
            bool ok = ReadFile(h, readBuf, (uint)inLen, out read, IntPtr.Zero);
            done = true;
            if (ok && read >= 1) return readBuf;

            byte[] inBuf = new byte[inLen];
            inBuf[0] = REPORT_ID;
            if (HidD_GetInputReport(h, inBuf, (uint)inLen)) return inBuf;
            return null;
        }

        static string Hex(byte[] b, int n)
        {
            var sb = new System.Text.StringBuilder();
            int m = Math.Min(b.Length, n);
            for (int i = 0; i < m; i++) sb.Append(b[i].ToString("X2")).Append(' ');
            return sb.ToString().Trim();
        }
    }
}
