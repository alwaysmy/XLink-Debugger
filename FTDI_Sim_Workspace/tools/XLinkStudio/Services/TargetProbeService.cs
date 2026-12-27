using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace XLinkStudio.Services;

public sealed record JtagTapInfo(
    int Index,
    uint IdCode,
    string IdCodeHex,
    bool IsBypass,
    string Manufacturer,
    string DeviceName,
    int Version,
    string PartNumberHex);

public sealed record JtagProbeRow(
    string SerialNumber,
    string TapLabel,
    string StatusLevel,
    string IdCodeHex,
    string DeviceName,
    string Manufacturer,
    string RevText,
    string DetailTip);

public sealed record JtagProbeResult(
    bool Ok,
    string SerialNumber,
    uint ClockHz,
    List<JtagTapInfo> Taps,
    string Message,
    string RawHex,
    byte? AdbusLevel = null);

public sealed record DapDeviceItem(
    string DevicePath,
    string Vendor,
    string Product,
    string SerialNumber,
    string FwVersion)
{
    public string DisplayText =>
        string.IsNullOrWhiteSpace(SerialNumber)
            ? $"{Product} ({Vendor})"
            : $"{Product}  |  SN: {SerialNumber}  |  FW: {FwVersion}";
}

public sealed record SwdProbeResult(
    bool Ok,
    string DevicePath,
    string AdapterProduct,
    string AdapterSerial,
    string AdapterFwVersion,
    uint ClockHz,
    bool UnderReset,
    uint DpIdr,
    string DpIdrHex,
    string DpVersion,
    string DpDesigner,
    uint Ap0Idr,
    string Ap0IdrHex,
    uint CpuId,
    string CpuIdHex,
    string CoreName,
    string MultiDropNote,
    string Message);

public sealed record SpeedSweepPoint(
    uint ClockHz,
    string ClockLabel,
    int Passed,
    int Total,
    bool Ok,
    string Note);

public static class TargetProbeService
{
    public static readonly Guid CmsisDapV2Guid = new("CDB3B5AD-293B-4663-AA36-1AAE46463776");

    #region JTAG MPSSE Probe

    public static JtagProbeResult ProbeJtag(string serialNumber, uint clockHz = 1_000_000)
    {
        if (string.IsNullOrWhiteSpace(serialNumber))
            return new JtagProbeResult(false, "", clockHz, [], "未选择 FTDI Channel A 设备", "");

        byte[] raw = [];
        byte? adbus = null;
        string? errMsg = null;

        bool sessionOk = D2xxNative.ExecuteMpsse(serialNumber, (write, read, purge) =>
        {
            if (!SyncMpsse(write, read, purge, out errMsg))
                return false;

            byte[] pinSeq = BuildJtagSetupSequence(clockHz);
            if (!write(pinSeq))
            {
                errMsg = "MPSSE 写入配置序列失败";
                return false;
            }
            byte[] pinByte = read(1, 300);
            if (pinByte.Length == 1)
                adbus = pinByte[0];

            byte[] scanSeq = BuildJtagIdcodeScanOnly(readBytes: 64);
            if (!write(scanSeq))
            {
                errMsg = "MPSSE 写入 JTAG 扫描序列失败";
                return false;
            }
            raw = read(64, 600);
            if (raw.Length < 4)
            {
                errMsg = $"TDO 回读超时（仅收到 {raw.Length} 字节）";
                return false;
            }
            return true;
        }, out string openErr);

        if (!sessionOk)
            return new JtagProbeResult(false, serialNumber, clockHz, [], errMsg ?? openErr, "", adbus);

        string rawHex = BitConverter.ToString(raw, 0, Math.Min(raw.Length, 16)).Replace("-", " ");
        string pinNote = adbus.HasValue ? $"，ADBUS=0x{adbus.Value:X2} (TDO={((adbus.Value >> 2) & 1)})" : "";

        bool allZero = raw.All(b => b == 0x00);
        bool allOne = raw.All(b => b == 0xFF);
        if (allZero)
        {
            return new JtagProbeResult(false, serialNumber, clockHz, [],
                $"TDO 恒为低电平 (0x00000000{pinNote})：MPSSE 正常，请检查目标板供电、VREF 或 TCK/TMS/TDO 接线", rawHex, adbus);
        }
        if (allOne)
        {
            return new JtagProbeResult(false, serialNumber, clockHz, [],
                $"TDO 恒为高电平 (0xFFFFFFFF{pinNote})：MPSSE 正常，目标未连接、未上电或链路开路", rawHex, adbus);
        }

        var taps = ParseJtagIdcodeChain(raw);
        if (taps.Count == 0)
        {
            return new JtagProbeResult(false, serialNumber, clockHz, taps,
                $"未解析到有效 JTAG TAP{pinNote} (Raw: {rawHex})", rawHex, adbus);
        }

        return new JtagProbeResult(true, serialNumber, clockHz, taps,
            $"识别到 {taps.Count} 颗 JTAG 器件 @ {FormatHz(clockHz)}{pinNote}", rawHex, adbus);
    }

    public static List<JtagProbeResult> ProbeAllJtag(IEnumerable<string> serialNumbers, uint clockHz = 1_000_000)
    {
        var list = new List<JtagProbeResult>();
        foreach (string sn in serialNumbers.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            list.Add(ProbeJtag(sn, clockHz));
        }
        return list;
    }

    public static List<JtagProbeRow> BuildJtagDisplayRows(IEnumerable<JtagProbeResult> results)
    {
        var rows = new List<JtagProbeRow>();
        foreach (var res in results)
        {
            if (res.Ok && res.Taps.Count > 0)
            {
                foreach (var t in res.Taps)
                {
                    rows.Add(new JtagProbeRow(
                        res.SerialNumber,
                        t.IsBypass ? $"TAP{t.Index}" : t.Index.ToString(),
                        "OK",
                        t.IdCodeHex,
                        t.DeviceName,
                        t.Manufacturer,
                        t.IsBypass ? "-" : t.Version.ToString(),
                        $"{res.SerialNumber}: {res.Message}\nPart={t.PartNumberHex}  Raw={res.RawHex}"));
                }
            }
            else
            {
                rows.Add(new JtagProbeRow(
                    res.SerialNumber,
                    "-",
                    "FAIL",
                    "-",
                    res.Message,
                    "-",
                    "-",
                    string.IsNullOrEmpty(res.RawHex) ? res.Message : $"{res.Message}\nRaw={res.RawHex}"));
            }
        }
        return rows;
    }

    private static bool SyncMpsse(
        Func<byte[], bool> write,
        Func<int, int, byte[]> read,
        Action purge,
        out string? error)
    {
        error = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            purge();
            if (!write([0xAA, 0x87]))
            {
                error = "MPSSE 同步指令写入失败";
                return false;
            }
            byte[] resp = read(2, 250);
            if (resp.Length >= 2 && resp[0] == 0xFA && resp[1] == 0xAA)
                return true;
        }
        error = "MPSSE 同步握手失败 (未收到 0xFA 0xAA)，请检查驱动是否被占用";
        return false;
    }

    public static List<SpeedSweepPoint> SweepJtagSpeed(string serialNumber, uint[] clocksHz, int rounds = 30)
    {
        var results = new List<SpeedSweepPoint>();
        var baseline = ProbeJtag(serialNumber, 1_000_000);
        if (!baseline.Ok || baseline.Taps.Count == 0)
        {
            results.Add(new SpeedSweepPoint(1_000_000, "1.0 MHz", 0, rounds, false, $"基线失败: {baseline.Message}"));
            return results;
        }

        uint[] expectedIds = baseline.Taps.Select(t => t.IdCode).ToArray();
        int readBytes = Math.Clamp(expectedIds.Length * 4 + 4, 8, 32);

        bool sessionOk = D2xxNative.ExecuteMpsse(serialNumber, (write, read, purge) =>
        {
            if (!SyncMpsse(write, read, purge, out string? syncErr))
            {
                results.Add(new SpeedSweepPoint(0, "SYNC", 0, rounds, false, syncErr ?? "同步失败"));
                return false;
            }

            foreach (uint hz in clocksHz)
            {
                int pass = 0;
                string note = "";
                byte[] setup = BuildJtagClockAndPinSequence(hz);
                byte[] scan = BuildJtagIdcodeScanOnly(readBytes);
                if (!write(setup))
                {
                    results.Add(new SpeedSweepPoint(hz, FormatHz(hz), 0, rounds, false, "配置写入失败"));
                    continue;
                }

                for (int r = 0; r < rounds; r++)
                {
                    if (!write(scan)) { note = "写入失败"; break; }
                    byte[] got = read(readBytes, 400);
                    if (got.Length < expectedIds.Length * 4) continue;
                    var taps = ParseJtagIdcodeChain(got);
                    if (taps.Count == expectedIds.Length &&
                        taps.Select(t => t.IdCode).SequenceEqual(expectedIds))
                    {
                        pass++;
                    }
                }

                if (string.IsNullOrEmpty(note))
                    note = pass == rounds ? "100% 稳定" : $"误码 ({pass}/{rounds})";
                results.Add(new SpeedSweepPoint(hz, FormatHz(hz), pass, rounds, pass == rounds, note));
            }
            return true;
        }, out string err);

        if (!sessionOk && results.Count == 0)
            results.Add(new SpeedSweepPoint(0, "ERR", 0, rounds, false, err));

        return results;
    }

    private static byte[] BuildJtagClockAndPinSequence(uint clockHz)
    {
        bool use60M = clockHz > 6_000_000;
        uint baseClk = use60M ? 60_000_000U : 12_000_000U;
        uint clamped = Math.Clamp(clockHz, 10_000U, 30_000_000U);
        uint div = baseClk / (2U * clamped);
        if (div > 0) div--;
        if (div > 0xFFFF) div = 0xFFFF;

        return
        [
            (byte)(use60M ? 0x8A : 0x8B), // 60MHz / 12MHz base
            0x97,                         // disable adaptive clocking
            0x8D,                         // disable 3-phase clocking
            0x86, (byte)(div & 0xFF), (byte)((div >> 8) & 0xFF),
            0x80, 0x08, 0x0B,             // TCK=0, TDI=0, TDO=in, TMS=1
            0x85                          // loopback off
        ];
    }

    private static byte[] BuildJtagSetupSequence(uint clockHz)
    {
        byte[] cfg = BuildJtagClockAndPinSequence(clockHz);
        byte[] seq = new byte[cfg.Length + 2];
        Array.Copy(cfg, seq, cfg.Length);
        seq[^2] = 0x81; // read ADBUS pin levels
        seq[^1] = 0x87; // SEND_IMMEDIATE
        return seq;
    }

    private static byte[] BuildJtagIdcodeScanOnly(int readBytes)
    {
        int lenM1 = Math.Clamp(readBytes - 1, 0, 255);
        return
        [
            0x4B, 0x05, 0x7F,             // 6x TMS=1 -> Test-Logic-Reset
            0x4B, 0x03, 0x02,             // TMS=0,1,0,0 -> Shift-DR
            0x28, (byte)(lenM1 & 0xFF), (byte)((lenM1 >> 8) & 0xFF), // Pure TDO read (LSB, +ve edge)
            0x87                          // SEND_IMMEDIATE
        ];
    }

    private static List<JtagTapInfo> ParseJtagIdcodeChain(byte[] raw)
    {
        var taps = new List<JtagTapInfo>();
        int totalBits = raw.Length * 8;
        int bitPos = 0;

        bool GetBit(int pos) => ((raw[pos >> 3] >> (pos & 7)) & 1) != 0;

        bool RemainingAllZero(int startBit)
        {
            for (int b = startBit; b < totalBits; b++)
                if (GetBit(b)) return false;
            return true;
        }

        while (bitPos < totalBits && taps.Count < 16)
        {
            if (RemainingAllZero(bitPos))
                break;

            if (!GetBit(bitPos))
            {
                taps.Add(new JtagTapInfo(
                    taps.Count, 0, "BYPASS (1-bit)", true, "-", "无 IDCODE (BYPASS 寄存器)", 0, "-"));
                bitPos += 1;
                continue;
            }

            if (bitPos + 32 > totalBits)
                break;

            uint id = 0;
            for (int i = 0; i < 32; i++)
            {
                if (GetBit(bitPos + i))
                    id |= (1U << i);
            }

            if (id == 0xFFFFFFFFU || id == 0x00000000U)
                break;

            taps.Add(DecodeJtagIdCode(taps.Count, id));
            bitPos += 32;
        }

        return taps;
    }

    private static JtagTapInfo DecodeJtagIdCode(int index, uint id)
    {
        int version = (int)((id >> 28) & 0xF);
        uint part = (id >> 12) & 0xFFFFU;
        uint mfg = (id >> 1) & 0x7FFU;
        uint maskedId = id & 0x0FFFFFFFU; // ignore version nibble for lookup

        string mfgName = mfg switch
        {
            0x049 => "Xilinx / AMD",
            0x23B => "ARM Ltd.",
            0x06E => "Altera / Intel",
            0x043 => "Lattice",
            0x41A => "Gowin (高云)",
            0x5E7 => "Efinix (易灵思)",
            0x020 => "STMicroelectronics",
            0x7A3 => "GigaDevice",
            0x017 => "Texas Instruments",
            0x00E => "NXP / Freescale",
            0x01F => "Microchip / Atmel",
            0x0C1 => "Infineon",
            0x270 => "Anlogic (安路)",
            _ => $"JEP106 0x{mfg:X3}"
        };

        string devName = maskedId switch
        {
            // ARM CoreSight
            0x0BA00477 => "ARM CoreSight JTAG-DP",
            0x0BA01477 => "ARM CoreSight JTAG-DP (SWJ-DP)",
            0x0BA02477 => "ARM CoreSight JTAG-DP (v2)",

            // Xilinx Zynq-7000 PL
            0x03722093 => "Xilinx XC7Z010 (Zynq-7000 PL)",
            0x03723093 => "Xilinx XC7Z007S (Zynq-7000 PL)",
            0x03727093 => "Xilinx XC7Z020 (Zynq-7000 PL)",
            0x0372B093 => "Xilinx XC7Z015 (Zynq-7000 PL)",
            0x0372C093 => "Xilinx XC7Z030 (Zynq-7000 PL)",
            0x03731093 => "Xilinx XC7Z045 (Zynq-7000 PL)",
            0x03732093 => "Xilinx XC7Z035 (Zynq-7000 PL)",
            0x03736093 => "Xilinx XC7Z100 (Zynq-7000 PL)",

            // Xilinx Artix-7 / Kintex-7 / Spartan-7
            0x03622093 => "Xilinx XC7S25 (Spartan-7)",
            0x0362F093 => "Xilinx XC7S50 (Spartan-7)",
            0x0362D093 => "Xilinx XC7A35T (Artix-7)",
            0x0362C093 => "Xilinx XC7A50T (Artix-7)",
            0x03632093 => "Xilinx XC7A75T (Artix-7)",
            0x03631093 => "Xilinx XC7A100T (Artix-7)",
            0x03636093 => "Xilinx XC7A200T (Artix-7)",
            0x03647093 => "Xilinx XC7K70T (Kintex-7)",
            0x0364C093 => "Xilinx XC7K160T (Kintex-7)",
            0x03651093 => "Xilinx XC7K325T (Kintex-7)",
            0x03656093 => "Xilinx XC7K410T (Kintex-7)",

            // Xilinx UltraScale / UltraScale+
            0x04A62093 => "Xilinx XCKU3P (Kintex UltraScale+)",
            0x04A63093 => "Xilinx XCKU5P (Kintex UltraScale+)",
            0x04AC2093 => "Xilinx XCKU15P (Kintex UltraScale+)",
            0x04B31093 => "Xilinx XCVU35P (Virtex UltraScale+ HBM)",
            0x04B39093 => "Xilinx XCVU37P (Virtex UltraScale+ HBM)",
            0x04710093 => "Xilinx XCZU3EG/CG (Zynq UltraScale+)",
            0x04721093 => "Xilinx XCZU4EV/5EV (Zynq UltraScale+)",
            0x04730093 => "Xilinx XCZU7EV (Zynq UltraScale+)",

            // Altera / Intel
            0x020F10DD => "Intel/Altera EP4CE6/EP4CE10 (Cyclone IV)",
            0x020F20DD => "Intel/Altera EP4CE15 (Cyclone IV)",
            0x020F30DD => "Intel/Altera EP4CE22 (Cyclone IV)",
            0x02B150DD => "Intel/Altera 5CEFA2 (Cyclone V)",

            // Gowin
            0x0100481B => "Gowin GW1N-1 / GW1NR-1",
            0x0100581B => "Gowin GW1N-4 / GW1NR-4",
            0x01004819 => "Gowin GW1N-9 / GW1NR-9",
            0x0000081B => "Gowin GW2A-18 / GW2AR-18",

            // STM32 Boundary Scan TAPs
            0x06414041 => "STM32F10x High-Density (BS TAP)",
            0x06413041 => "STM32F405/407 (BS TAP)",
            0x06450041 => "STM32H743/750 (BS TAP)",
            _ => $"{mfgName} Part 0x{part:X4}"
        };

        return new JtagTapInfo(
            index, id, $"0x{id:X8}", false, mfgName, devName, version, $"0x{part:X4}");
    }

    #endregion

    #region CMSIS-DAP v2 Native WinUSB SWD Probe

    public static List<DapDeviceItem> ListCmsisDapV2Devices()
    {
        var list = new List<DapDeviceItem>();
        foreach (string path in FindCmsisDapV2DevicePaths())
        {
            try
            {
                using var dap = new CmsisDapV2Client();
                dap.Open(path);
                string vendor = dap.GetInfoString(0x01);
                string product = dap.GetInfoString(0x02);
                string serial = dap.GetInfoString(0x03);
                string fw = dap.GetInfoString(0x04);
                list.Add(new DapDeviceItem(
                    path,
                    string.IsNullOrEmpty(vendor) ? "CMSIS-DAP" : vendor,
                    string.IsNullOrEmpty(product) ? "CMSIS-DAP v2" : product,
                    serial,
                    fw));
            }
            catch
            {
                list.Add(new DapDeviceItem(path, "CMSIS-DAP", "CMSIS-DAP v2 (忙碌或无法读取)", "", ""));
            }
        }
        return list;
    }

    public static SwdProbeResult ProbeSwd(string? devicePath, uint clockHz = 1_000_000, bool connectUnderReset = false)
    {
        devicePath ??= FindCmsisDapV2DevicePaths().FirstOrDefault();
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            return new SwdProbeResult(
                false, "", "", "", "", clockHz, connectUnderReset,
                0, "-", "-", "-", 0, "-", 0, "-", "-", "",
                "未检测到 CMSIS-DAP v2 WinUSB 设备（请确认固件已启用 WINUSB 接口且未被 libusb-win32 阻塞）");
        }

        try
        {
            using var dap = new CmsisDapV2Client();
            dap.Open(devicePath);
            string product = dap.GetInfoString(0x02);
            string serial = dap.GetInfoString(0x03);
            string fw = dap.GetInfoString(0x04);

            if (!dap.ConnectSwd())
                return MakeSwdFail(devicePath, product, serial, fw, clockHz, connectUnderReset, "DAP_Connect(SWD) 失败");

            try
            {
                dap.SetClock(clockHz);
                dap.TransferConfigure(0, 100, 0);
                dap.SwdConfigure(0);

                if (connectUnderReset)
                {
                    dap.SetPins(0x00, 0x80, 5000); // nRST = 0
                    Thread.Sleep(15);
                }

                uint dpidr = 0;
                string multiDrop = "";

                // 1) Standard JTAG-to-SWD switch
                dap.SwjLineResetAndSwitch();
                bool gotDp = dap.ReadDp(0x00, out dpidr);

                // 2) Fallback: DPv2 Dormant-to-SWD + RP2040 Core 0 TARGETSEL
                if (!gotDp)
                {
                    dap.SwjDormantToSwd();
                    dap.WriteDpIgnoreAck(0x0C, 0x01002927U); // RP2040 Core 0 TARGETSEL
                    if (dap.ReadDp(0x00, out dpidr))
                        multiDrop = "DPv2 Multi-Drop (RP2040 Core0 0x01002927)";
                }

                if (!gotDp && dpidr == 0)
                {
                    return MakeSwdFail(devicePath, product, serial, fw, clockHz, connectUnderReset,
                        "SWD 无应答 (NO_ACK)：请检查目标供电、SWCLK/SWDIO 接线，或勾选「复位下识别」重试");
                }

                // Decode DPIDR
                int dpVerCode = (int)((dpidr >> 12) & 0xF);
                string dpVer = dpVerCode switch
                {
                    1 => "DPv1",
                    2 => "DPv2 (Multi-drop)",
                    3 => "DPv3",
                    _ => $"DPv{dpVerCode}"
                };
                uint dpDesigner = (dpidr >> 1) & 0x7FFU;
                string dpDesignerName = dpDesigner == 0x23B ? "ARM Ltd." : $"JEP106 0x{dpDesigner:X3}";

                // Clear sticky errors & power up debug domain
                dap.WriteDp(0x00, 0x0000001EU); // ABORT: ORUNERRCLR|WDERRCLR|STKERRCLR|STKCMPCLR
                dap.WriteDp(0x08, 0x00000000U); // SELECT = 0
                dap.WriteDp(0x04, 0x50000000U); // CTRL/STAT: CSYSPWRUPREQ | CDBGPWRUPREQ

                bool pwrAck = false;
                for (int i = 0; i < 15; i++)
                {
                    if (dap.ReadDp(0x04, out uint stat) && (stat & 0xA0000000U) == 0xA0000000U)
                    {
                        pwrAck = true;
                        break;
                    }
                    Thread.Sleep(2);
                }

                uint ap0Idr = 0;
                uint cpuid = 0;
                string coreName = pwrAck ? "未读取到 CPUID" : "调试域上电超时";

                if (pwrAck)
                {
                    // Read AP[0] IDR (bank 0xF, reg 0x0C)
                    dap.WriteDp(0x08, 0x000000F0U);
                    dap.ReadAp(0x0C, out ap0Idr);

                    // Read CPUID @ 0xE000ED00 via MEM-AP
                    dap.WriteDp(0x08, 0x00000000U);
                    dap.WriteAp(0x00, 0x23000002U); // CSW: 32-bit, no auto-inc
                    dap.WriteAp(0x04, 0xE000ED00U); // TAR: SCB->CPUID
                    if (dap.ReadAp(0x0C, out cpuid) && cpuid != 0 && cpuid != 0xFFFFFFFFU)
                    {
                        coreName = DecodeArmCpuId(cpuid);
                    }
                }

                return new SwdProbeResult(
                    true, devicePath, product, serial, fw, clockHz, connectUnderReset,
                    dpidr, $"0x{dpidr:X8}", dpVer, dpDesignerName,
                    ap0Idr, ap0Idr != 0 ? $"0x{ap0Idr:X8}" : "-",
                    cpuid, cpuid != 0 ? $"0x{cpuid:X8}" : "-",
                    coreName, multiDrop,
                    $"SWD 连接成功 @ {FormatHz(clockHz)} — {coreName}");
            }
            finally
            {
                if (connectUnderReset)
                {
                    try { dap.SetPins(0x80, 0x80, 0); } catch { /* ignore */ }
                }
                try { dap.Disconnect(); } catch { /* ignore */ }
            }
        }
        catch (Exception ex)
        {
            return MakeSwdFail(devicePath, "", "", "", clockHz, connectUnderReset, $"WinUSB 异常: {ex.Message}");
        }
    }

    public static bool ResetSwdTarget(string? devicePath, int holdMs, out string message)
    {
        devicePath ??= FindCmsisDapV2DevicePaths().FirstOrDefault();
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            message = "未检测到 CMSIS-DAP v2 设备";
            return false;
        }
        try
        {
            using var dap = new CmsisDapV2Client();
            dap.Open(devicePath);
            dap.ConnectSwd();
            try
            {
                dap.SetPins(0x00, 0x80, 0); // nRST low
                Thread.Sleep(Math.Clamp(holdMs, 10, 500));
                dap.SetPins(0x80, 0x80, 0); // nRST high (release)
            }
            finally
            {
                dap.Disconnect();
            }
            message = $"已通过 CMSIS-DAP 发送 nRST 硬件复位脉冲 ({holdMs} ms)";
            return true;
        }
        catch (Exception ex)
        {
            message = $"复位失败: {ex.Message}";
            return false;
        }
    }

    public static List<SpeedSweepPoint> SweepSwdSpeed(string? devicePath, uint[] clocksHz, int rounds = 30)
    {
        var results = new List<SpeedSweepPoint>();
        var baseline = ProbeSwd(devicePath, 1_000_000, false);
        if (!baseline.Ok)
        {
            results.Add(new SpeedSweepPoint(1_000_000, "1.0 MHz", 0, rounds, false, $"基线失败: {baseline.Message}"));
            return results;
        }

        uint expectedDp = baseline.DpIdr;
        try
        {
            using var dap = new CmsisDapV2Client();
            dap.Open(baseline.DevicePath);
            dap.ConnectSwd();
            try
            {
                dap.TransferConfigure(0, 100, 0);
                dap.SwdConfigure(0);
                foreach (uint hz in clocksHz)
                {
                    dap.SetClock(hz);
                    dap.SwjLineResetAndSwitch();
                    if (!string.IsNullOrEmpty(baseline.MultiDropNote))
                    {
                        dap.SwjDormantToSwd();
                        dap.WriteDpIgnoreAck(0x0C, 0x01002927U);
                    }
                    int pass = 0;
                    for (int r = 0; r < rounds; r++)
                    {
                        if (dap.ReadDp(0x00, out uint val) && val == expectedDp)
                            pass++;
                    }
                    results.Add(new SpeedSweepPoint(
                        hz, FormatHz(hz), pass, rounds, pass == rounds,
                        pass == rounds ? "100% 稳定" : $"失败/误码 ({pass}/{rounds})"));
                }
            }
            finally
            {
                dap.Disconnect();
            }
        }
        catch (Exception ex)
        {
            results.Add(new SpeedSweepPoint(0, "ERR", 0, rounds, false, ex.Message));
        }

        return results;
    }

    private static SwdProbeResult MakeSwdFail(
        string path, string prod, string sn, string fw, uint hz, bool underReset, string msg) =>
        new(false, path, prod, sn, fw, hz, underReset, 0, "-", "-", "-", 0, "-", 0, "-", "-", "", msg);

    private static string DecodeArmCpuId(uint cpuid)
    {
        uint impl = (cpuid >> 24) & 0xFF;
        uint varRev = (cpuid >> 20) & 0xF;
        uint part = (cpuid >> 4) & 0xFFF;
        uint patch = cpuid & 0xF;

        string core = (impl, part) switch
        {
            (0x41, 0xC20) => "ARM Cortex-M0",
            (0x41, 0xC60) => "ARM Cortex-M0+",
            (0x41, 0xC21) => "ARM Cortex-M1",
            (0x41, 0xC23) => "ARM Cortex-M3",
            (0x41, 0xC24) => "ARM Cortex-M4",
            (0x41, 0xC27) => "ARM Cortex-M7",
            (0x41, 0xD20) => "ARM Cortex-M23",
            (0x41, 0xD21) => "ARM Cortex-M33",
            (0x41, 0xD22) => "ARM Cortex-M55",
            (0x63, 0x132) => "Arm China Star-MC1",
            _ => $"Impl 0x{impl:X2} Part 0x{part:X3}"
        };
        return $"{core} (r{varRev}p{patch})";
    }

    public static string FormatHz(uint hz) =>
        hz >= 1_000_000 ? $"{hz / 1_000_000.0:0.##} MHz" : $"{hz / 1000.0:0.#} kHz";

    public static List<string> FindCmsisDapV2DevicePaths()
    {
        var paths = new List<string>();
        Guid guid = CmsisDapV2Guid;
        IntPtr hInfo = SetupDiGetClassDevs(ref guid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (hInfo == INVALID_HANDLE_VALUE) return paths;

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(hInfo, IntPtr.Zero, ref guid, i, ref ifData); i++)
            {
                SetupDiGetDeviceInterfaceDetail(hInfo, ref ifData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                if (reqSize == 0) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(hInfo, ref ifData, detailBuf, reqSize, out _, IntPtr.Zero))
                    {
                        string? p = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                        if (!string.IsNullOrWhiteSpace(p) && !paths.Contains(p, StringComparer.OrdinalIgnoreCase))
                            paths.Add(p);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hInfo);
        }
        return paths;
    }

    #endregion

    #region Minimal WinUSB CMSIS-DAP v2 Client

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint PIPE_TRANSFER_TIMEOUT = 0x03;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USB_INTERFACE_DESCRIPTOR
    {
        public byte bLength;
        public byte bDescriptorType;
        public byte bInterfaceNumber;
        public byte bAlternateSetting;
        public byte bNumEndpoints;
        public byte bInterfaceClass;
        public byte bInterfaceSubClass;
        public byte bInterfaceProtocol;
        public byte iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINUSB_PIPE_INFORMATION
    {
        public int PipeType; // 2 = Bulk
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData, ref Guid InterfaceClassGuid, uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, out uint RequiredSize, IntPtr DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Initialize(IntPtr DeviceHandle, out IntPtr InterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Free(IntPtr InterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryInterfaceSettings(IntPtr InterfaceHandle, byte AlternateSettingNumber, out USB_INTERFACE_DESCRIPTOR UsbAltInterfaceDescriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_QueryPipe(IntPtr InterfaceHandle, byte AlternateInterfaceNumber, byte PipeIndex, out WINUSB_PIPE_INFORMATION PipeInformation);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_SetPipePolicy(IntPtr InterfaceHandle, byte PipeID, uint PolicyType, uint ValueLength, ref uint Value);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_WritePipe(IntPtr InterfaceHandle, byte PipeID, byte[] Buffer, uint BufferLength, out uint LengthTransferred, IntPtr Overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ReadPipe(IntPtr InterfaceHandle, byte PipeID, byte[] Buffer, uint BufferLength, out uint LengthTransferred, IntPtr Overlapped);

    private sealed class CmsisDapV2Client : IDisposable
    {
        private IntPtr _file = INVALID_HANDLE_VALUE;
        private IntPtr _winusb = IntPtr.Zero;
        private byte _epOut;
        private byte _epIn;
        private int _mps = 512;

        public void Open(string path)
        {
            _file = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (_file == INVALID_HANDLE_VALUE)
                throw new InvalidOperationException($"无法打开 CMSIS-DAP 设备 (Win32={Marshal.GetLastWin32Error()})");

            if (!WinUsb_Initialize(_file, out _winusb))
                throw new InvalidOperationException($"WinUsb_Initialize 失败 (Win32={Marshal.GetLastWin32Error()})");

            if (!WinUsb_QueryInterfaceSettings(_winusb, 0, out var desc))
                throw new InvalidOperationException("无法查询 WinUSB 接口描述符");

            for (byte i = 0; i < desc.bNumEndpoints; i++)
            {
                if (WinUsb_QueryPipe(_winusb, 0, i, out var pipe) && pipe.PipeType == 2)
                {
                    if ((pipe.PipeId & 0x80) != 0 && _epIn == 0)
                    {
                        _epIn = pipe.PipeId;
                        _mps = Math.Max(64, (int)pipe.MaximumPacketSize);
                    }
                    else if ((pipe.PipeId & 0x80) == 0 && _epOut == 0)
                    {
                        _epOut = pipe.PipeId;
                    }
                }
            }

            if (_epIn == 0 || _epOut == 0)
                throw new InvalidOperationException("未找到 CMSIS-DAP v2 Bulk IN/OUT 管道");

            uint timeout = 600;
            WinUsb_SetPipePolicy(_winusb, _epOut, PIPE_TRANSFER_TIMEOUT, 4, ref timeout);
            WinUsb_SetPipePolicy(_winusb, _epIn, PIPE_TRANSFER_TIMEOUT, 4, ref timeout);
        }

        private byte[] Exchange(byte[] req)
        {
            if (!WinUsb_WritePipe(_winusb, _epOut, req, (uint)req.Length, out _, IntPtr.Zero))
                throw new InvalidOperationException($"WinUsb_WritePipe 失败 (Win32={Marshal.GetLastWin32Error()})");
            var rx = new byte[_mps];
            if (!WinUsb_ReadPipe(_winusb, _epIn, rx, (uint)rx.Length, out uint got, IntPtr.Zero))
                throw new InvalidOperationException($"WinUsb_ReadPipe 失败 (Win32={Marshal.GetLastWin32Error()})");
            Array.Resize(ref rx, (int)got);
            return rx;
        }

        public string GetInfoString(byte id)
        {
            byte[] r = Exchange([0x00, id]);
            if (r.Length < 2 || r[0] != 0x00 || r[1] == 0) return string.Empty;
            int len = Math.Min((int)r[1], r.Length - 2);
            return Encoding.ASCII.GetString(r, 2, len).TrimEnd('\0').Trim();
        }

        public bool ConnectSwd()
        {
            byte[] r = Exchange([0x02, 0x01]);
            return r.Length >= 2 && r[0] == 0x02 && r[1] == 0x01;
        }

        public void Disconnect() => Exchange([0x03]);

        public void SetClock(uint hz) =>
            Exchange([0x11, (byte)hz, (byte)(hz >> 8), (byte)(hz >> 16), (byte)(hz >> 24)]);

        public void TransferConfigure(byte idle, ushort waitRetry, ushort matchRetry) =>
            Exchange([0x04, idle, (byte)waitRetry, (byte)(waitRetry >> 8), (byte)matchRetry, (byte)(matchRetry >> 8)]);

        public void SwdConfigure(byte cfg) => Exchange([0x13, cfg]);

        public void SetPins(byte output, byte select, uint waitUs) =>
            Exchange([0x10, output, select, (byte)waitUs, (byte)(waitUs >> 8), (byte)(waitUs >> 16), (byte)(waitUs >> 24)]);

        public void SwjSequence(byte bitCount, params byte[] data)
        {
            var buf = new byte[2 + data.Length];
            buf[0] = 0x12;
            buf[1] = bitCount;
            Array.Copy(data, 0, buf, 2, data.Length);
            Exchange(buf);
        }

        public void SwjLineResetAndSwitch()
        {
            SwjSequence(56, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);
            SwjSequence(16, 0x9E, 0xE7);
            SwjSequence(56, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);
            SwjSequence(8, 0x00);
        }

        public void SwjDormantToSwd()
        {
            SwjSequence(8, 0xFF);
            SwjSequence(128,
                0x92, 0xF3, 0x09, 0x62, 0x95, 0x2D, 0x85, 0x86,
                0xE9, 0xAF, 0xDD, 0xE3, 0xA2, 0x0E, 0xBC, 0x19);
            SwjSequence(4, 0x00);
            SwjSequence(8, 0x58); // SWD activation code
            SwjSequence(56, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);
            SwjSequence(8, 0x00);
        }

        public bool ReadDp(byte regAddr, out uint value)
        {
            value = 0;
            byte reqByte = (byte)(0x02 | (regAddr & 0x0C));
            byte[] r = Exchange([0x05, 0x00, 0x01, reqByte]);
            if (r.Length < 7 || r[0] != 0x05 || (r[2] & 0x07) != 0x01) return false;
            value = (uint)(r[3] | (r[4] << 8) | (r[5] << 16) | (r[6] << 24));
            return true;
        }

        public bool WriteDp(byte regAddr, uint value)
        {
            byte reqByte = (byte)(regAddr & 0x0C);
            byte[] r = Exchange([0x05, 0x00, 0x01, reqByte, (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)]);
            return r.Length >= 3 && r[0] == 0x05 && (r[2] & 0x07) == 0x01;
        }

        public void WriteDpIgnoreAck(byte regAddr, uint value)
        {
            byte reqByte = (byte)(regAddr & 0x0C);
            Exchange([0x05, 0x00, 0x01, reqByte, (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)]);
        }

        public bool WriteAp(byte regAddr, uint value)
        {
            byte reqByte = (byte)(0x01 | (regAddr & 0x0C));
            byte[] r = Exchange([0x05, 0x00, 0x01, reqByte, (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)]);
            return r.Length >= 3 && r[0] == 0x05 && (r[2] & 0x07) == 0x01;
        }

        public bool ReadAp(byte regAddr, out uint value)
        {
            value = 0;
            byte apReq = (byte)(0x03 | (regAddr & 0x0C));
            // Per CMSIS-DAP spec, a single AP read in DAP_Transfer automatically issues DP_RDBUFF
            // at the end of the transfer and returns the 32-bit result in bytes [3..6].
            byte[] r = Exchange([0x05, 0x00, 0x01, apReq]);
            if (r.Length < 7 || r[0] != 0x05 || (r[2] & 0x07) != 0x01) return false;
            value = (uint)(r[3] | (r[4] << 8) | (r[5] << 16) | (r[6] << 24));
            return true;
        }

        public void Dispose()
        {
            if (_winusb != IntPtr.Zero) { WinUsb_Free(_winusb); _winusb = IntPtr.Zero; }
            if (_file != INVALID_HANDLE_VALUE) { CloseHandle(_file); _file = INVALID_HANDLE_VALUE; }
        }
    }

    #endregion
}
