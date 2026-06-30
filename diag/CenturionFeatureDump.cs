using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;

// ============================================================
// Centurion 特征表枚举探针 (PRO X 2)
// ------------------------------------------------------------
// 目的：dump 出 PRO X 2 通过 Centurion 协议实际支持的【全部特征】，
//   重点确认有没有【电压 / ADC 类】特征 (如经典 HID++ 的 0x1F20 / 0x1001)，
//   从而回答“Centurion 能不能读电压”。
//
// 依据 HeadsetControl (GPL-2.0) 的 logitech_centurion_protocol.hpp 复刻：
//   帧:   [0]=0x51 [1]=payload长+1 [2]=flags(0) [3..]=payload
//   直接载荷: [0]=特征索引 [1]=(func&0xF0)|SW_ID(0x01) [2..]=参数
//   应答:  extractCenturionPayload 取 frame[3 .. 2+frame[1]]，
//          sendCenturionRequest 里匹配 reply[0]==特征索引，返回 reply[2..]
//
// 发现流程：
//   1. 直接 Root.GetFeature(0x0001 FeatureSet) -> 顶层 FeatureSet 索引
//   2. 直接 FeatureSet.func0 -> 顶层特征数
//   3. 直接 FeatureSet.func1(i) -> 各顶层特征 ID；找出 Bridge(0x0003) 索引
//   4. 过 Bridge: Root.GetFeature(0x0001) -> 子设备 FeatureSet 索引
//   5. 过 Bridge: 子FeatureSet.func0 -> 子特征数
//   6. 过 Bridge: 子FeatureSet.func1(i) -> 各子特征 ID/版本/标志 (电池等在这层)
//
// 只读，零持久化。只操作 PRO X 2 (pid_0af7) 的 col03。
//   csc /target:exe /out:CenturionFeatureDump.exe CenturionFeatureDump.cs
// ============================================================
namespace LogiDiag
{
    class CenturionFeatureDump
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
        const int TIMEOUT = 800;

        const byte REPORT_ID = 0x51;
        const byte SOFTWARE_ID = 0x01;
        const byte BRIDGE_FN = 0x10;     // BRIDGE_SEND_FRAGMENT_FN / BRIDGE_MESSAGE_EVENT_FN
        const int FRAME = 64;

        // 已知特征名表，便于阅读
        static readonly Dictionary<int, string> KNOWN = new Dictionary<int, string>
        {
            { 0x0000, "Root" }, { 0x0001, "FeatureSet" }, { 0x0003, "CenturionBridge / DeviceInfo" },
            { 0x0005, "DeviceName" }, { 0x0104, "CenturionBatterySoc (电量%)" },
            { 0x0108, "CenturionAutoSleep (自动休眠)" }, { 0x020d, "AdvancedParaEQ" },
            { 0x0604, "AudioSidetone (侧音)" }, { 0x0636, "OnboardEQ" },
            // 电压/ADC 类，重点关注
            { 0x1000, "Battery UnifiedLevel (百分比)" }, { 0x1001, "Battery Voltage (电压!)" },
            { 0x1004, "UnifiedBattery" }, { 0x1f20, "ADC Measurement 电压!" },
        };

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
        static int bridgeIndex = -1;
        static void Out(string s) { Console.WriteLine(s); if (logFile != null) logFile.WriteLine(s); }

        static void Main()
        {
            string outPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "centurion_features.txt");
            logFile = new System.IO.StreamWriter(outPath, false);
            try
            {
                Out("==== Centurion 特征表枚举 (PRO X 2) ====  " + DateTime.Now);
                Out("枚举顶层 + 子设备(过 Bridge) 全部特征，重点找电压/ADC 类。\r\n");
                EnumerateAll();
            }
            catch (Exception ex) { Out("致命异常: " + ex); }
            finally { logFile.Flush(); logFile.Close(); }
            Console.WriteLine("\r\n完成，结果已写入 centurion_features.txt。");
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
                    }
                    HidD_FreePreparsedData(pp);
                }

                // ---- 1. 顶层 FeatureSet 索引 ----
                byte[] r = SendDirect(h, 0x00, 0x00, 0x00, 0x01); // Root.GetFeature(0x0001)
                if (r == null || r.Length < 1 || r[0] == 0) { Out("  顶层 FeatureSet 查询失败"); return; }
                int topFsIdx = r[0];
                Out("  顶层 FeatureSet 索引 = " + topFsIdx);

                // ---- 2. 顶层特征数 ----
                byte[] cnt = SendDirect(h, topFsIdx, 0x00);
                if (cnt == null || cnt.Length < 1) { Out("  顶层特征数查询失败"); return; }
                int topCount = cnt[0];
                Out("  顶层特征数 = " + topCount);

                // ---- 3. 枚举顶层特征，找 Bridge(0x0003) ----
                Out("  --- 顶层特征 ---");
                for (int i = 0; i <= topCount; i++)
                {
                    byte[] f = SendDirect(h, topFsIdx, 0x10, (byte)i);
                    if (f == null || f.Length < 3) continue;
                    int id = (f[1] << 8) | f[2];
                    Out("    [" + i + "] 0x" + id.ToString("X4") + "  " + Name(id));
                    if (id == 0x0003) bridgeIndex = i;
                }

                if (bridgeIndex < 0) { Out("  未找到 Bridge(0x0003)，无法枚举子设备特征"); return; }
                Out("  Bridge 索引 = " + bridgeIndex);

                // ---- 4. 过 Bridge 取子设备 FeatureSet 索引 ----
                byte[] sr = SendBridge(h, 0x00, 0x00, 0x00, 0x01); // 子设备 Root.GetFeature(0x0001)
                if (sr == null || sr.Length < 1 || sr[0] == 0) { Out("  子设备 FeatureSet 查询失败"); return; }
                int subFsIdx = sr[0];
                Out("  子设备 FeatureSet 索引 = " + subFsIdx);

                // ---- 5. 子特征数 ----
                byte[] sc = SendBridge(h, subFsIdx, 0x00);
                if (sc == null || sc.Length < 1) { Out("  子特征数查询失败"); return; }
                int subCount = sc[0];
                Out("  子设备特征数 = " + subCount);

                // ---- 6. 枚举子设备特征 (电池/电压等在这层) ----
                Out("  --- 子设备特征 (★=电压/ADC 类) ---");
                bool foundVoltage = false;
                for (int i = 0; i <= subCount; i++)
                {
                    byte[] sf = SendBridge(h, subFsIdx, 0x10, (byte)i);
                    if (sf == null || sf.Length < 3) { Out("    [" + i + "] 读取失败"); continue; }
                    int id = (sf[1] << 8) | sf[2];
                    int ver = sf.Length > 3 ? sf[3] : 0;
                    bool isVolt = id == 0x1001 || id == 0x1f20 || id == 0x1000 || id == 0x1004;
                    if (isVolt) foundVoltage = true;
                    Out("    [" + i + "] 0x" + id.ToString("X4") + " v" + ver + "  " + Name(id) + (isVolt ? "  ★★★" : ""));
                }

                Out("");
                Out("  === 结论：" + (foundVoltage
                    ? "发现电压/ADC 类特征，理论上可读电压 (见上 ★)"
                    : "未发现任何电压/ADC 特征，Centurion 仅暴露百分比电量 (0x0104)，读不到电压") + " ===");
            }
            finally { CloseHandle(h); }
        }

        // 直接请求 (不过 Bridge)：payload=[特征索引, (func&0xF0)|SW, params...]
        static byte[] SendDirect(IntPtr h, int featIndex, int func, params byte[] prms)
        {
            byte[] payload = new byte[2 + (prms == null ? 0 : prms.Length)];
            payload[0] = (byte)featIndex;
            payload[1] = (byte)((func & 0xF0) | SOFTWARE_ID);
            if (prms != null) for (int i = 0; i < prms.Length; i++) payload[2 + i] = prms[i];

            if (!WriteFrame(h, BuildFrame(payload, 0x00))) return null;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                byte[] reply = ReadPayload(h);
                if (reply == null || reply.Length < 2) continue;
                if (reply[0] != featIndex) continue;
                byte[] data = new byte[reply.Length - 2];
                Array.Copy(reply, 2, data, 0, data.Length);
                return data;
            }
            return null;
        }

        // 过 Bridge 请求 (单帧，子消息 <56B)：
        //   子消息 = [0x00, 子特征索引, (func&0xF0)|SW, params...]
        //   bridge_prefix = [bridgeIndex, BRIDGE_FN|SW, (size>>8)&0x0F, size&0xFF]
        //   layer3 = bridge_prefix + 子消息 -> 帧
        static byte[] SendBridge(IntPtr h, int subFeatIndex, int func, params byte[] prms)
        {
            int plen = prms == null ? 0 : prms.Length;
            byte[] sub = new byte[3 + plen];
            sub[0] = 0x00;
            sub[1] = (byte)subFeatIndex;
            sub[2] = (byte)((func & 0xF0) | SOFTWARE_ID);
            if (prms != null) for (int i = 0; i < plen; i++) sub[3 + i] = prms[i];

            int size = sub.Length;
            byte[] layer3 = new byte[4 + size];
            layer3[0] = (byte)bridgeIndex;
            layer3[1] = (byte)(BRIDGE_FN | SOFTWARE_ID);
            layer3[2] = (byte)((size >> 8) & 0x0F);
            layer3[3] = (byte)(size & 0xFF);
            Array.Copy(sub, 0, layer3, 4, size);

            if (!WriteFrame(h, BuildFrame(layer3, 0x00))) return null;

            bool ackSeen = false;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                byte[] reply = ReadPayload(h);
                if (reply == null || reply.Length < 2) continue;
                if (reply[0] != bridgeIndex) continue;
                byte funcSw = reply[1];
                if ((funcSw >> 4) != (BRIDGE_FN >> 4)) continue;
                if ((funcSw & 0x0F) == SOFTWARE_ID) { ackSeen = true; continue; } // ACK
                if ((funcSw & 0x0F) != 0x00) continue;
                // isBridgeResponseFor: reply[4]=sub_cpl==0, reply[5]=sub_feature==subFeatIndex (或 0xFF 且 reply[6]==idx)
                if (reply.Length < 6 || reply[4] != 0x00) continue;
                bool match = reply[5] == subFeatIndex
                    || (reply[5] == 0xFF && reply.Length >= 7 && reply[6] == subFeatIndex);
                if (!match) continue;
                // parseBridgeResponse: 返回 reply[7..]
                if (reply.Length < 7) return new byte[0];
                byte[] data = new byte[reply.Length - 7];
                Array.Copy(reply, 7, data, 0, data.Length);
                return data;
            }
            if (!ackSeen) Out("      (bridge 子特征 " + subFeatIndex + " 无 ACK)");
            return null;
        }

        // 帧: [0]=0x51 [1]=payload长+1 [2]=flags [3..]=payload，补零到 outLen
        static byte[] BuildFrame(byte[] payload, byte flags)
        {
            byte[] frame = new byte[outLen];
            frame[0] = REPORT_ID;
            frame[1] = (byte)(payload.Length + 1);
            frame[2] = flags;
            for (int i = 0; i < payload.Length && (i + 3) < outLen; i++) frame[i + 3] = payload[i];
            return frame;
        }

        static bool WriteFrame(IntPtr h, byte[] frame)
        {
            uint written;
            bool ok = WriteFile(h, frame, (uint)outLen, out written, IntPtr.Zero) && written == outLen;
            if (!ok) ok = HidD_SetOutputReport(h, frame, (uint)outLen);
            return ok;
        }

        // 读一帧并抽取 payload: extractCenturionPayload 取 frame[3 .. 2+frame[1]]
        static byte[] ReadPayload(IntPtr h)
        {
            byte[] frame = ReadFrame(h);
            if (frame == null || frame.Length < 4 || frame[0] != REPORT_ID) return null;
            int cpl = frame[1];
            if (cpl <= 1 || (cpl + 2) > frame.Length) return null;
            byte[] payload = new byte[cpl - 1];
            Array.Copy(frame, 3, payload, 0, cpl - 1);
            return payload;
        }

        static byte[] ReadFrame(IntPtr h)
        {
            byte[] buf = new byte[inLen];
            uint read = 0;
            bool done = false;
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(TIMEOUT); if (!done) CancelIoEx(h, IntPtr.Zero); });
            bool ok = ReadFile(h, buf, (uint)inLen, out read, IntPtr.Zero);
            done = true;
            if (ok && read >= 1) return buf;
            byte[] inBuf = new byte[inLen];
            inBuf[0] = REPORT_ID;
            if (HidD_GetInputReport(h, inBuf, (uint)inLen)) return inBuf;
            return null;
        }

        static string Name(int id) { return KNOWN.ContainsKey(id) ? KNOWN[id] : "(未知)"; }
    }
}
