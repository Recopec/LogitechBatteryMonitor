using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;

// ============================================================
// HID 报告 ID 探针 (只读，无副作用)
// ------------------------------------------------------------
// 目的：对 err=87 写失败的端点 (如 PRO X 2 的 0xFF13)，向驱动查询它的
// 报告描述符里【真实声明的输入/输出/特征报告 ID 与各自长度】。
// 我们一直用 report ID 0x11 (HID++ 经典长报文) 去写，若该端点根本没声明
// 0x11，WriteFile 会以 ERROR_INVALID_PARAMETER(87) 拒绝——这能直接证实/证伪。
//
// 用到的全是只读 API：HidD_GetPreparsedData / HidP_GetCaps /
// HidP_GetValueCaps / HidP_GetButtonCaps。不发任何报文。
//
// 编译：C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:exe /out:ReportIdProbe.exe ReportIdProbe.cs
// ============================================================
namespace LogiDiag
{
    class ReportIdProbe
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
        static extern int HidP_GetValueCaps(int reportType, [Out] HIDP_VALUE_CAPS[] valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);
        [DllImport("hid.dll", SetLastError = true)]
        static extern int HidP_GetButtonCaps(int reportType, [Out] HIDP_BUTTON_CAPS[] buttonCaps, ref ushort buttonCapsLength, IntPtr preparsedData);
        [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool HidD_GetProductString(IntPtr hidDeviceObject, [Out] System.Text.StringBuilder buffer, uint bufferLength);

        const uint DIGCF_PRESENT = 0x00000002;
        const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        const uint GENERIC_READ = 0x80000000;
        const uint GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 0x00000001;
        const uint FILE_SHARE_WRITE = 0x00000002;
        const uint OPEN_EXISTING = 3;

        // HIDP_REPORT_TYPE
        const int HidP_Input = 0;
        const int HidP_Output = 1;
        const int HidP_Feature = 2;

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid interfaceClassGuid; public uint flags; public IntPtr reserved; }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort usage; public ushort usagePage;
            public ushort inputReportByteLength; public ushort outputReportByteLength; public ushort featureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] reserved;
            public ushort numberLinkCollectionNodes;
            public ushort numberInputButtonCaps; public ushort numberInputValueCaps; public ushort numberInputDataIndices;
            public ushort numberOutputButtonCaps; public ushort numberOutputValueCaps; public ushort numberOutputDataIndices;
            public ushort numberFeatureButtonCaps; public ushort numberFeatureValueCaps; public ushort numberFeatureDataIndices;
        }

        // HIDP_VALUE_CAPS：布局固定 size。我们只关心头部的 UsagePage/ReportID/字段尺寸，
        // 其余用 ByValArray 占位补齐到原生大小，确保 P/Invoke marshaling 正确。
        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            [MarshalAs(UnmanagedType.I1)] public bool IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            [MarshalAs(UnmanagedType.I1)] public bool IsRange;
            [MarshalAs(UnmanagedType.I1)] public bool IsStringRange;
            [MarshalAs(UnmanagedType.I1)] public bool IsDesignatorRange;
            [MarshalAs(UnmanagedType.I1)] public bool IsAbsolute;
            [MarshalAs(UnmanagedType.I1)] public bool HasNull;
            public byte Reserved;
            public ushort BitSize;
            public ushort ReportCount;
            public ushort Reserved2a; public ushort Reserved2b; public ushort Reserved2c;
            public ushort Reserved2d; public ushort Reserved2e;
            public uint UnitsExp; public uint Units;
            public int LogicalMin; public int LogicalMax;
            public int PhysicalMin; public int PhysicalMax;
            // union 部分 (Range/NotRange)：最大 16 字节，占位
            public ushort U0; public ushort U1; public ushort U2; public ushort U3;
            public ushort U4; public ushort U5; public ushort U6; public ushort U7;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_BUTTON_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            [MarshalAs(UnmanagedType.I1)] public bool IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            [MarshalAs(UnmanagedType.I1)] public bool IsRange;
            [MarshalAs(UnmanagedType.I1)] public bool IsStringRange;
            [MarshalAs(UnmanagedType.I1)] public bool IsDesignatorRange;
            [MarshalAs(UnmanagedType.I1)] public bool IsAbsolute;
            public ushort ReportCount;
            public ushort Reserved0;
            public ushort R1; public ushort R2; public ushort R3; public ushort R4;
            public ushort R5; public ushort R6; public ushort R7; public ushort R8;
            public ushort R9; public ushort R10;
            public ushort U0; public ushort U1; public ushort U2; public ushort U3;
            public ushort U4; public ushort U5; public ushort U6; public ushort U7;
        }

        static System.IO.StreamWriter logFile;
        static void Out(string s) { Console.WriteLine(s); if (logFile != null) logFile.WriteLine(s); }

        static void Main()
        {
            string outPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reportid_output.txt");
            logFile = new System.IO.StreamWriter(outPath, false);
            try
            {
                Out("==== HID 报告 ID 探针 (只读) ====  " + DateTime.Now);
                Out("查询每个罗技控制端点真实声明的 输入/输出/特征 报告 ID 与长度。\r\n");
                EnumerateAll();
            }
            catch (Exception ex) { Out("致命异常: " + ex); }
            finally { logFile.Flush(); logFile.Close(); }
            Console.WriteLine("\r\n完成，结果写入 reportid_output.txt。");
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
            if (h == new IntPtr(-1)) { Out("  打不开 (err " + Marshal.GetLastWin32Error() + ")"); return; }
            try
            {
                var sb = new System.Text.StringBuilder(256);
                if (HidD_GetProductString(h, sb, 512)) Out("  产品名: " + sb.ToString().Trim());

                IntPtr pp;
                if (!HidD_GetPreparsedData(h, out pp)) { Out("  HidD_GetPreparsedData 失败"); return; }
                try
                {
                    HIDP_CAPS caps = new HIDP_CAPS();
                    if (HidP_GetCaps(pp, ref caps) < 0) { Out("  HidP_GetCaps 失败"); return; }
                    Out("  UsagePage=0x" + caps.usagePage.ToString("X") + " Usage=0x" + caps.usage.ToString("X")
                        + "  inLen=" + caps.inputReportByteLength + " outLen=" + caps.outputReportByteLength + " featLen=" + caps.featureReportByteLength);
                    Out("  capsCount: outValueCaps=" + caps.numberOutputValueCaps + " outButtonCaps=" + caps.numberOutputButtonCaps
                        + " inValueCaps=" + caps.numberInputValueCaps + " inButtonCaps=" + caps.numberInputButtonCaps
                        + " featValueCaps=" + caps.numberFeatureValueCaps);

                    DumpReportIds(pp, caps, HidP_Output, "输出(Output)", caps.numberOutputValueCaps, caps.numberOutputButtonCaps);
                    DumpReportIds(pp, caps, HidP_Input, "输入(Input)", caps.numberInputValueCaps, caps.numberInputButtonCaps);
                    DumpReportIds(pp, caps, HidP_Feature, "特征(Feature)", caps.numberFeatureValueCaps, caps.numberFeatureButtonCaps);
                }
                finally { HidD_FreePreparsedData(pp); }
            }
            finally { CloseHandle(h); }
        }

        static void DumpReportIds(IntPtr pp, HIDP_CAPS caps, int reportType, string label, ushort valueCount, ushort buttonCount)
        {
            var ids = new SortedDictionary<byte, string>();
            if (valueCount > 0)
            {
                var arr = new HIDP_VALUE_CAPS[valueCount];
                ushort len = valueCount;
                int r = HidP_GetValueCaps(reportType, arr, ref len, pp);
                if (r >= 0)
                {
                    for (int i = 0; i < len; i++)
                    {
                        byte id = arr[i].ReportID;
                        string desc = "UsagePage=0x" + arr[i].UsagePage.ToString("X") + " BitSize=" + arr[i].BitSize + " Count=" + arr[i].ReportCount;
                        if (!ids.ContainsKey(id)) ids[id] = desc;
                    }
                }
                else Out("    [" + label + "] HidP_GetValueCaps 失败 r=" + r);
            }
            if (buttonCount > 0)
            {
                var arr = new HIDP_BUTTON_CAPS[buttonCount];
                ushort len = buttonCount;
                int r = HidP_GetButtonCaps(reportType, arr, ref len, pp);
                if (r >= 0)
                {
                    for (int i = 0; i < len; i++)
                    {
                        byte id = arr[i].ReportID;
                        if (!ids.ContainsKey(id)) ids[id] = "(button) UsagePage=0x" + arr[i].UsagePage.ToString("X");
                    }
                }
            }

            if (ids.Count == 0) { Out("    [" + label + "] 无声明的报告 ID"); return; }
            Out("    [" + label + "] 声明的报告 ID:");
            foreach (var kv in ids)
                Out("        报告ID 0x" + kv.Key.ToString("X2") + " (" + kv.Key + ")  " + kv.Value
                    + (kv.Key == 0x11 ? "   <== HID++ 长报文 0x11" : (kv.Key == 0x10 ? "   <== HID++ 短报文 0x10" : "")));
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
