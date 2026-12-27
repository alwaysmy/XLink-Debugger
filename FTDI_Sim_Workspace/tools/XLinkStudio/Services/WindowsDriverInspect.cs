using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace XLinkStudio.Services;

public sealed record UsbInterfaceDriverItem(
    string VidPid,
    string SerialNumber,
    string InterfaceId,
    string RoleGuess,
    string DriverService,
    string ComPort,
    string FriendlyName,
    string StatusLevel,
    string StatusHint);

public static class WindowsDriverInspect
{
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_ALLCLASSES = 0x00000004;
    private const uint SPDRP_DEVICEDESC = 0x00000000;
    private const uint SPDRP_SERVICE = 0x00000004;
    private const uint SPDRP_FRIENDLYNAME = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevs(
        IntPtr ClassGuid,
        string? Enumerator,
        IntPtr hwndParent,
        uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr DeviceInfoSet,
        uint MemberIndex,
        ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property,
        out uint PropertyRegDataType,
        byte[] PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceId(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        StringBuilder DeviceInstanceId,
        uint DeviceInstanceIdSize,
        out uint RequiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, int ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint dnDevInst, StringBuilder Buffer, int BufferLen, int ulFlags);

    private static readonly Regex RxMi = new(@"MI_([0-9A-Fa-f]{2})", RegexOptions.Compiled);
    private static readonly Regex RxPid = new(@"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RxCom = new(@"\((COM\d+)\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static List<UsbInterfaceDriverItem> InspectPresentXLinkInterfaces()
    {
        var comBySerialMi = CollectPresentFtdiComPorts();
        var items = new List<UsbInterfaceDriverItem>();

        IntPtr hInfo = SetupDiGetClassDevs(IntPtr.Zero, "USB", IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (hInfo == IntPtr.Zero || hInfo == new IntPtr(-1))
            return items;

        try
        {
            var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(hInfo, i, ref devData); i++)
            {
                string instId = GetInstanceId(hInfo, ref devData);
                if (string.IsNullOrEmpty(instId)) continue;

                var pidMatch = RxPid.Match(instId);
                if (!pidMatch.Success) continue;

                string vid = pidMatch.Groups[1].Value.ToUpperInvariant();
                string pid = pidMatch.Groups[2].Value.ToUpperInvariant();
                bool isFtdi = vid == "0403" && (pid == "6010" || pid == "6011" || pid == "6014");
                bool isBl = vid == "4348" && pid == "55E1";
                if (!isFtdi && !isBl) continue;

                var miMatch = RxMi.Match(instId);
                string mi = miMatch.Success ? $"MI_{miMatch.Groups[1].Value.ToUpperInvariant()}" : (isBl ? "BL" : "ROOT");
                string service = GetRegPropString(hInfo, ref devData, SPDRP_SERVICE);
                string friendly = GetRegPropString(hInfo, ref devData, SPDRP_FRIENDLYNAME);
                if (string.IsNullOrEmpty(friendly))
                    friendly = GetRegPropString(hInfo, ref devData, SPDRP_DEVICEDESC);

                // Skip composite parent usbccgp when MI_xx children exist for FT2232H/FT4232H
                if (isFtdi && (pid == "6010" || pid == "6011") && mi == "ROOT" &&
                    service.Equals("usbccgp", StringComparison.OrdinalIgnoreCase))
                    continue;

                string usbSerial = ExtractUsbSerial(devData.DevInst, instId, mi);
                string comPort = LookupComPort(instId, pid, usbSerial, mi, friendly, comBySerialMi);
                string role = GuessRole(vid, pid, mi, friendly, comPort);
                (string level, string hint) = EvaluateDriverHealth(vid, pid, mi, service, comPort);

                items.Add(new UsbInterfaceDriverItem(
                    $"{vid}:{pid}",
                    string.IsNullOrEmpty(usbSerial) ? "-" : usbSerial,
                    mi,
                    role,
                    string.IsNullOrEmpty(service) ? "(未绑定)" : service.ToUpperInvariant(),
                    string.IsNullOrEmpty(comPort) ? "-" : comPort,
                    friendly,
                    level,
                    hint));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hInfo);
        }

        return items
            .OrderBy(x => x.VidPid, StringComparer.Ordinal)
            .ThenBy(x => x.SerialNumber, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.InterfaceId, StringComparer.Ordinal)
            .ToList();
    }

    private static string ExtractUsbSerial(uint devInst, string instId, string mi)
    {
        if (mi.StartsWith("MI_", StringComparison.OrdinalIgnoreCase))
        {
            if (CM_Get_Parent(out uint parentInst, devInst, 0) == 0)
            {
                var sb = new StringBuilder(512);
                if (CM_Get_Device_IDW(parentInst, sb, sb.Capacity, 0) == 0)
                {
                    string parentId = sb.ToString();
                    int slash = parentId.LastIndexOf('\\');
                    if (slash >= 0 && slash + 1 < parentId.Length)
                        return parentId[(slash + 1)..];
                }
            }
            return string.Empty;
        }
        else
        {
            int slash = instId.LastIndexOf('\\');
            return slash >= 0 && slash + 1 < instId.Length ? instId[(slash + 1)..] : string.Empty;
        }
    }

    private static Dictionary<string, string> CollectPresentFtdiComPorts()
    {
        // Maps "PID:USB_SERIAL:MI_xx" -> "COM14"
        // Example FTDIBUS instId: FTDIBUS\VID_0403+PID_6010+XL1549C1WB\0000
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        IntPtr hInfo = SetupDiGetClassDevs(IntPtr.Zero, "FTDIBUS", IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (hInfo == IntPtr.Zero || hInfo == new IntPtr(-1))
            return map;

        try
        {
            var devData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(hInfo, i, ref devData); i++)
            {
                string instId = GetInstanceId(hInfo, ref devData);
                string friendly = GetRegPropString(hInfo, ref devData, SPDRP_FRIENDLYNAME);
                string com = string.Empty;
                var mCom = RxCom.Match(friendly);
                if (mCom.Success)
                {
                    com = mCom.Groups[1].Value.ToUpperInvariant();
                }
                else
                {
                    try
                    {
                        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instId}\Device Parameters");
                        com = k?.GetValue("PortName") as string ?? string.Empty;
                    }
                    catch { /* ignore */ }
                }

                if (string.IsNullOrEmpty(com)) continue;

                var mPid = Regex.Match(instId, @"PID_([0-9A-Fa-f]{4})\+([^\\]+)", RegexOptions.IgnoreCase);
                if (mPid.Success)
                {
                    string pid = mPid.Groups[1].Value.ToUpperInvariant();
                    string snWithCh = mPid.Groups[2].Value;
                    if (pid == "6014")
                    {
                        map[$"{pid}:{snWithCh}:ROOT"] = com;
                        continue;
                    }

                    if (snWithCh.Length >= 2)
                    {
                        char ch = char.ToUpperInvariant(snWithCh[^1]);
                        string baseSn = snWithCh[..^1];
                        string mi = ch switch
                        {
                            'A' => "MI_00",
                            'B' => "MI_01",
                            'C' => "MI_02",
                            'D' => "MI_03",
                            _ => string.Empty
                        };
                        if (!string.IsNullOrEmpty(mi))
                        {
                            string key = $"{pid}:{baseSn}:{mi}";
                            map[key] = com;
                        }
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hInfo);
        }

        return map;
    }

    private static string LookupComPort(
        string instId, string pid, string usbSerial, string mi, string friendly, Dictionary<string, string> comBySerialMi)
    {
        var mCom = RxCom.Match(friendly);
        if (mCom.Success) return mCom.Groups[1].Value.ToUpperInvariant();

        try
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instId}\Device Parameters");
            if (k?.GetValue("PortName") is string pn && !string.IsNullOrEmpty(pn))
                return pn;
        }
        catch { /* ignore */ }

        if (!string.IsNullOrEmpty(usbSerial) &&
            comBySerialMi.TryGetValue($"{pid}:{usbSerial}:{mi}", out string? mapped))
        {
            return mapped;
        }

        return string.Empty;
    }

    private static string GuessRole(string vid, string pid, string mi, string friendly, string comPort)
    {
        if (vid == "4348" && pid == "55E1") return "WinUSB Bootloader";
        if (friendly.Contains("CMSIS-DAP", StringComparison.OrdinalIgnoreCase)) return "CMSIS-DAP v2 (SWD)";
        if (pid == "6014") return "FT232H JTAG / MPSSE";
        if (pid == "6010")
        {
            return mi switch
            {
                "MI_00" => "Ch A — JTAG / MPSSE",
                "MI_01" => "Ch B — UART1 (VCP)",
                "MI_02" => "CMSIS-DAP v2 / HID",
                _ => "扩展接口"
            };
        }
        if (pid == "6011")
        {
            return mi switch
            {
                "MI_00" => "Ch A — JTAG / MPSSE",
                "MI_01" => "Ch B — UART1 (VCP)",
                "MI_02" => "Ch C — UART2 (VCP)",
                "MI_03" => "Ch D — UART3 (VCP)",
                "MI_04" => "CMSIS-DAP v2 (SWD)",
                _ => "扩展接口"
            };
        }
        return string.IsNullOrEmpty(comPort) ? "USB 接口" : "串口";
    }

    private static (string Level, string Hint) EvaluateDriverHealth(
        string vid, string pid, string mi, string service, string comPort)
    {
        string svc = service.ToUpperInvariant();
        if (svc.Contains("LIBUSB0") || svc.Contains("LIBUSBK"))
            return ("ERROR", "严禁使用 libusb-win32，会阻塞同设备 CMSIS-DAP v2！");

        if (vid == "4348" && pid == "55E1")
            return svc == "WINUSB"
                ? ("OK", "免驱 WinUSB IAP 就绪")
                : ("WARN", $"当前驱动 {svc}，建议绑定系统 WINUSB");

        if (mi == "MI_00" || (pid == "6014" && mi == "ROOT"))
        {
            if (svc == "FTDIBUS") return ("OK", "Vivado / XLinkStudio D2XX 就绪");
            if (svc == "WINUSB") return ("WARN", "OpenOCD ftdi 模式（Vivado 需切回 FTDIBUS）");
            return ("WARN", $"非标准驱动 ({svc})");
        }

        if ((pid == "6010" && mi == "MI_02") || (pid == "6011" && mi == "MI_04"))
        {
            if (svc == "WINUSB") return ("OK", "CMSIS-DAP v2 免驱就绪");
            if (svc == "HIDUSB") return ("OK", "CMSIS-DAP v1 HID 就绪");
            return ("WARN", $"请确认驱动绑定 ({svc})");
        }

        if (svc == "FTDIBUS")
            return string.IsNullOrEmpty(comPort)
                ? ("OK", "FTDIBUS 就绪 (未启用 VCP 或未分配 COM)")
                : ("OK", $"VCP 串口就绪 ({comPort})");

        return ("INFO", $"驱动: {svc}");
    }

    private static string GetInstanceId(IntPtr hInfo, ref SP_DEVINFO_DATA devData)
    {
        var sb = new StringBuilder(512);
        return SetupDiGetDeviceInstanceId(hInfo, ref devData, sb, (uint)sb.Capacity, out _)
            ? sb.ToString()
            : string.Empty;
    }

    private static string GetRegPropString(IntPtr hInfo, ref SP_DEVINFO_DATA devData, uint prop)
    {
        var buf = new byte[512];
        if (!SetupDiGetDeviceRegistryProperty(hInfo, ref devData, prop, out _, buf, (uint)buf.Length, out uint req) || req < 2)
            return string.Empty;
        string s = Encoding.Unicode.GetString(buf, 0, (int)Math.Min(req, (uint)buf.Length));
        int nul = s.IndexOf('\0');
        return (nul >= 0 ? s[..nul] : s).Trim();
    }
}
