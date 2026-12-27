using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using XLinkStudio.Services;

namespace XLinkStudio;

public partial class MainWindow : Window
{
    private readonly BoardBuildConfig _config = new();
    private bool _uiReady;

    public MainWindow()
    {
        InitializeComponent();
        InitConfiguratorUi();
        InitProbeUi();
        AutoFillDefaultFirmwarePath();
        RefreshDevices();
        RefreshProbeAndDrivers();
        UpdateConfigPreview();
        _uiReady = true;
    }

    private sealed record ClockOption(string Label, uint Hz)
    {
        public override string ToString() => Label;
    }

    private sealed record JtagProbeChoice(bool IsAll, string SerialNumber, string DisplayText)
    {
        public override string ToString() => DisplayText;
    }

    private sealed record DapProbeChoice(bool IsAll, string DevicePath, string SerialNumber, string DisplayText)
    {
        public override string ToString() => DisplayText;
    }

    private void InitProbeUi()
    {
        var jtagClks = new[]
        {
            new ClockOption("500 kHz", 500_000),
            new ClockOption("1 MHz", 1_000_000),
            new ClockOption("3 MHz", 3_000_000),
            new ClockOption("6 MHz", 6_000_000),
            new ClockOption("15 MHz", 15_000_000),
            new ClockOption("30 MHz", 30_000_000),
        };
        CmbJtagClock.ItemsSource = jtagClks;
        CmbJtagClock.SelectedIndex = 1;

        var swdClks = new[]
        {
            new ClockOption("500 kHz", 500_000),
            new ClockOption("1 MHz", 1_000_000),
            new ClockOption("4.5 MHz", 4_500_000),
            new ClockOption("9 MHz", 9_000_000),
            new ClockOption("18 MHz", 18_000_000),
            new ClockOption("36 MHz", 36_000_000),
        };
        CmbSwdClock.ItemsSource = swdClks;
        CmbSwdClock.SelectedIndex = 1;
    }

    private void RefreshProbeAndDrivers()
    {
        // Preserve JTAG probe selection
        string? prevJtagSn = (CmbJtagDevices.SelectedItem as JtagProbeChoice)?.IsAll == true
            ? "__ALL__"
            : (CmbJtagDevices.SelectedItem as JtagProbeChoice)?.SerialNumber;

        var chAList = D2xxNative.ListDevices()
            .Where(d => d.Vid == 0x0403 && (d.Pid == 0x6010 || d.Pid == 0x6011 || d.Pid == 0x6014) && d.IsChannelA)
            .ToList();

        var jtagChoices = new System.Collections.Generic.List<JtagProbeChoice>();
        if (chAList.Count > 1)
            jtagChoices.Add(new JtagProbeChoice(true, "", $"全部探头 (共 {chAList.Count} 台，依次全扫)"));
        foreach (var d in chAList)
            jtagChoices.Add(new JtagProbeChoice(false, d.SerialNumber, $"SN: {d.SerialNumber}  |  {d.Description} ({d.Vid:X4}:{d.Pid:X4})"));
        CmbJtagDevices.ItemsSource = jtagChoices;

        if (prevJtagSn == "__ALL__" && chAList.Count > 1)
            CmbJtagDevices.SelectedIndex = 0;
        else if (!string.IsNullOrEmpty(prevJtagSn))
            CmbJtagDevices.SelectedItem = jtagChoices.FirstOrDefault(c => !c.IsAll && c.SerialNumber.Equals(prevJtagSn, StringComparison.OrdinalIgnoreCase))
                                           ?? jtagChoices.FirstOrDefault();
        else
            CmbJtagDevices.SelectedIndex = jtagChoices.Count > 0 ? 0 : -1;

        // Preserve DAP probe selection
        string? prevDapKey = (CmbDapDevices.SelectedItem as DapProbeChoice)?.IsAll == true
            ? "__ALL__"
            : (CmbDapDevices.SelectedItem as DapProbeChoice)?.DevicePath;

        var dapList = TargetProbeService.ListCmsisDapV2Devices();
        var dapChoices = new System.Collections.Generic.List<DapProbeChoice>();
        if (dapList.Count > 1)
            dapChoices.Add(new DapProbeChoice(true, "", "", $"全部探头 (共 {dapList.Count} 台，依次全扫)"));
        foreach (var d in dapList)
            dapChoices.Add(new DapProbeChoice(false, d.DevicePath, d.SerialNumber, d.DisplayText));
        CmbDapDevices.ItemsSource = dapChoices;

        if (prevDapKey == "__ALL__" && dapList.Count > 1)
            CmbDapDevices.SelectedIndex = 0;
        else if (!string.IsNullOrEmpty(prevDapKey))
            CmbDapDevices.SelectedItem = dapChoices.FirstOrDefault(c => !c.IsAll && c.DevicePath.Equals(prevDapKey, StringComparison.OrdinalIgnoreCase))
                                         ?? dapChoices.FirstOrDefault();
        else
            CmbDapDevices.SelectedIndex = dapChoices.Count > 0 ? 0 : -1;

        var drvList = WindowsDriverInspect.InspectPresentXLinkInterfaces();
        GridDriverInspect.ItemsSource = drvList;
    }

    private void SetJtagStatus(string text, string level)
    {
        TxtJtagProbeStatus.Text = text;
        TxtJtagProbeStatus.ToolTip = text;
        BdrJtagStatus.ToolTip = text;
        switch (level)
        {
            case "OK":
                BdrJtagStatus.Background = new SolidColorBrush(Color.FromRgb(0xDA, 0xFB, 0xE1));
                BdrJtagStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xC2, 0x6B));
                TxtJtagProbeStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x63, 0x29));
                break;
            case "FAIL":
                BdrJtagStatus.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xEB, 0xE9));
                BdrJtagStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x81, 0x82));
                TxtJtagProbeStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xCF, 0x22, 0x2E));
                break;
            case "WARN":
                BdrJtagStatus.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF8, 0xC5));
                BdrJtagStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xA7, 0x2C));
                TxtJtagProbeStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x67, 0x00));
                break;
            default:
                BdrJtagStatus.Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF8, 0xFA));
                BdrJtagStatus.BorderBrush = new SolidColorBrush(Color.FromRgb(0xD0, 0xD7, 0xDE));
                TxtJtagProbeStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x09, 0x69, 0xDA));
                break;
        }
    }

    private void SetJtagButtonsEnabled(bool enabled)
    {
        BtnProbeJtag.IsEnabled = enabled;
        BtnProbeAllJtag.IsEnabled = enabled;
        BtnSweepJtag.IsEnabled = enabled;
    }

    private void SetSwdButtonsEnabled(bool enabled)
    {
        BtnProbeSwd.IsEnabled = enabled;
        BtnProbeAllSwd.IsEnabled = enabled;
        BtnResetSwd.IsEnabled = enabled;
        BtnSweepSwd.IsEnabled = enabled;
    }

    private void BtnRefreshProbe_Click(object sender, RoutedEventArgs e)
    {
        RefreshDevices();
        RefreshProbeAndDrivers();
    }

    private async void BtnProbeJtag_Click(object sender, RoutedEventArgs e)
    {
        if (CmbJtagDevices.SelectedItem is not JtagProbeChoice choice)
        {
            SetJtagStatus("未检测到 FTDI Channel A 设备，请检查连接后点击「刷新」。", "WARN");
            return;
        }

        if (choice.IsAll)
        {
            await RunJtagProbeAllAsync();
            return;
        }

        uint hz = (CmbJtagClock.SelectedItem as ClockOption)?.Hz ?? 1_000_000;
        SetJtagButtonsEnabled(false);
        SetJtagStatus($"正在扫描 JTAG 链 ({choice.SerialNumber} @ {TargetProbeService.FormatHz(hz)})...", "INFO");
        try
        {
            var res = await Task.Run(() => TargetProbeService.ProbeJtag(choice.SerialNumber, hz));
            GridJtagTaps.ItemsSource = TargetProbeService.BuildJtagDisplayRows([res]);
            SetJtagStatus($"[{res.SerialNumber}] {res.Message}", res.Ok ? "OK" : "FAIL");
            Log($"[JTAG Probe {res.SerialNumber}] {res.Message}");
        }
        finally
        {
            SetJtagButtonsEnabled(true);
        }
    }

    private async void BtnProbeAllJtag_Click(object sender, RoutedEventArgs e) => await RunJtagProbeAllAsync();

    private async Task RunJtagProbeAllAsync()
    {
        var sns = (CmbJtagDevices.ItemsSource as System.Collections.Generic.IEnumerable<JtagProbeChoice>)?
            .Where(c => !c.IsAll)
            .Select(c => c.SerialNumber)
            .ToList() ?? [];

        if (sns.Count == 0)
        {
            SetJtagStatus("未检测到任何 FTDI Channel A 设备。", "WARN");
            return;
        }

        uint hz = (CmbJtagClock.SelectedItem as ClockOption)?.Hz ?? 1_000_000;
        SetJtagButtonsEnabled(false);
        SetJtagStatus($"正在依次扫描全部 {sns.Count} 台 JTAG 探头 @ {TargetProbeService.FormatHz(hz)}...", "INFO");
        try
        {
            var results = await Task.Run(() => TargetProbeService.ProbeAllJtag(sns, hz));
            GridJtagTaps.ItemsSource = TargetProbeService.BuildJtagDisplayRows(results);

            int okProbes = results.Count(r => r.Ok);
            int totalTaps = results.Where(r => r.Ok).Sum(r => r.Taps.Count);
            string summary = okProbes > 0
                ? $"全扫完成：{okProbes}/{results.Count} 台探头识别到共 {totalTaps} 颗 JTAG 器件（悬停行可查看详细 ADBUS/Raw）"
                : $"全扫完成：0/{results.Count} 台探头检测到有效 JTAG 器件（请看表格每台诊断信息）";
            SetJtagStatus(summary, okProbes > 0 ? "OK" : "FAIL");
            foreach (var r in results)
                Log($"[JTAG Probe {r.SerialNumber}] {r.Message}");
        }
        finally
        {
            SetJtagButtonsEnabled(true);
        }
    }

    private async void BtnSweepJtag_Click(object sender, RoutedEventArgs e)
    {
        if (CmbJtagDevices.SelectedItem is not JtagProbeChoice choice)
        {
            SetJtagStatus("未检测到 FTDI Channel A 设备。", "WARN");
            return;
        }

        uint[] sweep = [1_000_000, 3_000_000, 6_000_000, 15_000_000, 30_000_000];
        SetJtagButtonsEnabled(false);
        try
        {
            if (choice.IsAll)
            {
                var sns = (CmbJtagDevices.ItemsSource as System.Collections.Generic.IEnumerable<JtagProbeChoice>)?
                    .Where(c => !c.IsAll).Select(c => c.SerialNumber).ToList() ?? [];
                SetJtagStatus($"正在探测并扫频所有在线 JTAG 目标 ({sns.Count} 台)...", "INFO");
                var lines = new System.Collections.Generic.List<string>();
                bool anyOk = false;
                await Task.Run(() =>
                {
                    foreach (var sn in sns)
                    {
                        var pts = TargetProbeService.SweepJtagSpeed(sn, sweep, 20);
                        if (pts.Any(p => p.Ok)) anyOk = true;
                        string s = string.Join(" | ", pts.Select(p => $"{p.ClockLabel}:{(p.Ok ? "PASS" : $"{p.Passed}/{p.Total}")}"));
                        lines.Add($"[{sn}] {s}");
                    }
                });
                SetJtagStatus(string.Join(Environment.NewLine, lines), anyOk ? "OK" : "FAIL");
                foreach (var l in lines) Log($"[JTAG Sweep] {l}");
            }
            else
            {
                SetJtagStatus($"正在对 {choice.SerialNumber} 执行 JTAG 阶梯扫频体检...", "INFO");
                var pts = await Task.Run(() => TargetProbeService.SweepJtagSpeed(choice.SerialNumber, sweep, 20));
                string summary = $"[{choice.SerialNumber}] " + string.Join("  |  ", pts.Select(p => $"{p.ClockLabel}:{(p.Ok ? "PASS" : $"{p.Passed}/{p.Total}")}"));
                SetJtagStatus(summary, pts.Any(p => p.Ok) ? "OK" : "FAIL");
                Log($"[JTAG Sweep] {summary}");
            }
        }
        finally
        {
            SetJtagButtonsEnabled(true);
        }
    }

    private async void BtnProbeSwd_Click(object sender, RoutedEventArgs e)
    {
        if (CmbDapDevices.SelectedItem is not DapProbeChoice choice)
        {
            TxtSwdProbeResult.Text = "未检测到 CMSIS-DAP v2 WinUSB 设备。";
            return;
        }
        if (choice.IsAll)
        {
            await RunSwdProbeAllAsync();
            return;
        }

        uint hz = (CmbSwdClock.SelectedItem as ClockOption)?.Hz ?? 1_000_000;
        bool underReset = ChkSwdUnderReset.IsChecked == true;
        SetSwdButtonsEnabled(false);
        TxtSwdProbeResult.Text = $"正在探测 SWD 目标 ({choice.SerialNumber} @ {TargetProbeService.FormatHz(hz)})...";
        try
        {
            var res = await Task.Run(() => TargetProbeService.ProbeSwd(choice.DevicePath, hz, underReset));
            TxtSwdProbeResult.Text = FormatSwdResultText(res);
            Log($"[SWD Probe {res.AdapterSerial}] {res.Message}");
        }
        finally
        {
            SetSwdButtonsEnabled(true);
        }
    }

    private async void BtnProbeAllSwd_Click(object sender, RoutedEventArgs e) => await RunSwdProbeAllAsync();

    private async Task RunSwdProbeAllAsync()
    {
        var choices = (CmbDapDevices.ItemsSource as System.Collections.Generic.IEnumerable<DapProbeChoice>)?
            .Where(c => !c.IsAll).ToList() ?? [];
        if (choices.Count == 0)
        {
            TxtSwdProbeResult.Text = "未检测到任何 CMSIS-DAP v2 WinUSB 设备。";
            return;
        }

        uint hz = (CmbSwdClock.SelectedItem as ClockOption)?.Hz ?? 1_000_000;
        bool underReset = ChkSwdUnderReset.IsChecked == true;
        SetSwdButtonsEnabled(false);
        TxtSwdProbeResult.Text = $"正在依次探测全部 {choices.Count} 台 CMSIS-DAP v2 探头 @ {TargetProbeService.FormatHz(hz)}...";
        try
        {
            var results = await Task.Run(() => choices.Select(c => TargetProbeService.ProbeSwd(c.DevicePath, hz, underReset)).ToList());
            int okCnt = results.Count(r => r.Ok);
            TxtSwdProbeResult.Text =
                $"全扫完成：{okCnt}/{results.Count} 台探头连接成功 @ {TargetProbeService.FormatHz(hz)}\n" +
                new string('─', 46) + "\n" +
                string.Join("\n" + new string('─', 46) + "\n", results.Select(FormatSwdResultText));
            foreach (var r in results)
                Log($"[SWD Probe {r.AdapterSerial}] {r.Message}");
        }
        finally
        {
            SetSwdButtonsEnabled(true);
        }
    }

    private static string FormatSwdResultText(SwdProbeResult res)
    {
        if (res.Ok)
        {
            return
                $"探头       : {res.AdapterProduct} (SN: {res.AdapterSerial}, FW: {res.AdapterFwVersion})\n" +
                $"状态       : {res.Message}\n" +
                $"DPIDR      : {res.DpIdrHex}  ({res.DpVersion}, {res.DpDesigner})\n" +
                $"AP[0] IDR  : {res.Ap0IdrHex}\n" +
                $"ARM CPUID  : {res.CpuIdHex}  →  {res.CoreName}" +
                (string.IsNullOrEmpty(res.MultiDropNote) ? "" : $"\nMulti-Drop : {res.MultiDropNote}");
        }
        string sn = string.IsNullOrEmpty(res.AdapterSerial) ? "DAP" : res.AdapterSerial;
        return $"[{sn}] 识别失败：{res.Message}";
    }

    private async void BtnResetSwd_Click(object sender, RoutedEventArgs e)
    {
        var choice = CmbDapDevices.SelectedItem as DapProbeChoice;
        if (choice is null || choice.IsAll)
        {
            TxtSwdProbeResult.Text = "请先在下拉框中选择单个 DAP 探头后再执行 nRST 硬件复位。";
            return;
        }
        SetSwdButtonsEnabled(false);
        try
        {
            string msg = await Task.Run(() =>
            {
                TargetProbeService.ResetSwdTarget(choice.DevicePath, 50, out string m);
                return m;
            });
            TxtSwdProbeResult.Text = $"[{choice.SerialNumber}] {msg}";
            Log($"[SWD nRST {choice.SerialNumber}] {msg}");
        }
        finally
        {
            SetSwdButtonsEnabled(true);
        }
    }

    private async void BtnSweepSwd_Click(object sender, RoutedEventArgs e)
    {
        var choice = CmbDapDevices.SelectedItem as DapProbeChoice;
        if (choice is null)
        {
            TxtSwdProbeResult.Text = "未检测到 CMSIS-DAP v2 WinUSB 设备。";
            return;
        }

        uint[] sweep = [1_000_000, 4_500_000, 9_000_000, 18_000_000, 36_000_000];
        SetSwdButtonsEnabled(false);
        try
        {
            if (choice.IsAll)
            {
                var choices = (CmbDapDevices.ItemsSource as System.Collections.Generic.IEnumerable<DapProbeChoice>)?
                    .Where(c => !c.IsAll).ToList() ?? [];
                TxtSwdProbeResult.Text = $"正在对全部 {choices.Count} 台 DAP 探头执行 SWD 扫频...";
                var blocks = await Task.Run(() => choices.Select(c =>
                {
                    var pts = TargetProbeService.SweepSwdSpeed(c.DevicePath, sweep, 20);
                    return $"[{c.SerialNumber}] SWD 扫频：\n" +
                           string.Join("\n", pts.Select(p => $"  {p.ClockLabel,-9}: {(p.Ok ? "PASS" : "FAIL")} ({p.Passed}/{p.Total}) {p.Note}"));
                }).ToList());
                TxtSwdProbeResult.Text = string.Join("\n\n", blocks);
                Log("[SWD Sweep] 已完成全部探头扫频");
            }
            else
            {
                TxtSwdProbeResult.Text = $"正在对 {choice.SerialNumber} 执行 SWD 阶梯扫频体检...";
                var pts = await Task.Run(() => TargetProbeService.SweepSwdSpeed(choice.DevicePath, sweep, 20));
                var lines = pts.Select(p => $"{p.ClockLabel,-9} : {(p.Ok ? "PASS" : "FAIL")} ({p.Passed}/{p.Total})  {p.Note}");
                TxtSwdProbeResult.Text = $"[{choice.SerialNumber}] SWD 链路频率扫频结果：\n" + string.Join("\n", lines);
                Log($"[SWD Sweep {choice.SerialNumber}] " + string.Join(" | ", pts.Select(p => $"{p.ClockLabel}:{(p.Ok ? "PASS" : $"{p.Passed}/{p.Total}")}")));
            }
        }
        finally
        {
            SetSwdButtonsEnabled(true);
        }
    }

    private void InitConfiguratorUi()
    {
        CmbFtdiDev.ItemsSource = new[] { "FT2232H", "FT232H" };
        CmbFtdiDev.SelectedItem = _config.FtdiDev;

        CmbExtraIntf.ItemsSource = new[] { "NONE", "HID", "WINUSB" };
        CmbExtraIntf.SelectedItem = _config.ExtraIntf;

        CmbLedPort.ItemsSource = CodeGenerator.AvailablePorts;
        CmbLedPort.SelectedItem = _config.LedPort;
        CmbLedPin.ItemsSource = CodeGenerator.AvailablePins;
        CmbLedPin.SelectedItem = _config.LedPin;

        CmbBtnPort.ItemsSource = CodeGenerator.AvailablePorts;
        CmbBtnPort.SelectedItem = _config.BootBtnPort;
        CmbBtnPin.ItemsSource = CodeGenerator.AvailablePins;
        CmbBtnPin.SelectedItem = _config.BootBtnPin;

        ColPort.ItemsSource = CodeGenerator.AvailablePorts;
        ColPin.ItemsSource = CodeGenerator.AvailablePins;
        ColInMode.ItemsSource = CodeGenerator.AvailableInputModes;
        GridMpssePins.ItemsSource = _config.MpssePins;

        TxtUsbManuf.Text = _config.UsbManufStr;
        TxtUsbProd.Text = _config.UsbProdStr;
        TxtUsbUart.Text = _config.UsbUartStr;
        TxtUsbDap.Text = _config.UsbDapStr;
        TxtDapVendor.Text = _config.DapVendorStr;
        TxtSnPrefix.Text = _config.UsbSnPrefix;
        ChkSwdDualWire.IsChecked = _config.SwdDualWire;
    }

    private void AutoFillDefaultFirmwarePath()
    {
        string? ws = FindWorkspaceRoot();
        if (ws is null) return;
        string candidate = Path.Combine(ws, "App", "build", "CH32V30x_JtagCable.hex");
        if (File.Exists(candidate))
            TxtFirmwarePath.Text = candidate;
    }

    private static string? FindWorkspaceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "App")) &&
                Directory.Exists(Path.Combine(dir.FullName, "Bootloader")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private void Log(string msg)
    {
        Dispatcher.Invoke(() =>
        {
            TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
            TxtLog.ScrollToEnd();
        });
    }

    private void SetBusy(bool busy)
    {
        Dispatcher.Invoke(() =>
        {
            BtnRefresh.IsEnabled = !busy;
            BtnQueryInfo.IsEnabled = !busy;
            BtnEnterBl.IsEnabled = !busy;
            BtnOneClickFlash.IsEnabled = !busy;
            BtnFlashBlOnly.IsEnabled = !busy;
        });
    }

    private void RefreshDevices()
    {
        var ftdiList = D2xxNative.ListDevices();
        CmbFtdiDevices.ItemsSource = ftdiList;
        var preferred = ftdiList.FirstOrDefault(d => d.Vid == 0x0403 && d.Pid == 0x6010 && d.IsChannelA)
                        ?? ftdiList.FirstOrDefault();
        CmbFtdiDevices.SelectedItem = preferred;

        var blList = WinUsbIapClient.FindBootloaderDevicePaths();
        if (blList.Count > 0)
        {
            TxtBlStatus.Text = $"已就绪 ({blList.Count} 台 WinUSB 4348:55E1)";
            TxtBlStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x63, 0x29));
            Log($"检测到 {blList.Count} 台 WinUSB Bootloader 设备 (4348:55E1)");
        }
        else
        {
            TxtBlStatus.Text = "未检测到 Bootloader 设备 (App 运行中属正常)";
            TxtBlStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x59, 0x63, 0x6E));
        }

        Log($"刷新完成：FTDI D2XX={ftdiList.Count}，WinUSB BL={blList.Count}");
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e) => RefreshDevices();

    private void BtnQueryInfo_Click(object sender, RoutedEventArgs e)
    {
        if (CmbFtdiDevices.SelectedItem is not FtdiDeviceItem dev)
        {
            Log("请先选择一个 FTDI 设备");
            return;
        }

        var info = D2xxNative.QueryAppInfo(dev.SerialNumber, out string err);
        if (info is null)
        {
            TxtAppStatus.Text = $"查询失败: {err}";
            Log($"[WARN] 查询 {dev.SerialNumber} 失败: {err}");
            return;
        }

        string summary = $"App {info.AppVersion}  |  BL {info.BootloaderVersion}  |  USB {(info.IsUsbHighSpeed ? "HS" : "FS")}  |  {info.ExtraIntfName}  |  UID {info.Uid32Hex}  |  [{info.HwFlagsSummary}]";
        TxtAppStatus.Text = summary;
        Log($"诊断成功 ({dev.SerialNumber}): {summary}");
    }

    private async void BtnEnterBl_Click(object sender, RoutedEventArgs e)
    {
        if (CmbFtdiDevices.SelectedItem is not FtdiDeviceItem dev)
        {
            Log("请先选择一个 FTDI 设备");
            return;
        }

        SetBusy(true);
        try
        {
            Log($"正在向 {dev.SerialNumber} 发送 0xF0 软触发 Bootloader 指令...");
            bool ok = await Task.Run(() => D2xxNative.TriggerBootloader(dev.SerialNumber, out string err)
                ? true
                : throw new InvalidOperationException(err));
            if (ok)
            {
                Log("ACK 收到，等待 WinUSB Bootloader (4348:55E1) 枚举...");
                string? blPath = await Task.Run(() => WinUsbIapClient.WaitForBootloader(6000));
                if (blPath is not null)
                    Log($"Bootloader 已上线: {blPath}");
                else
                    Log("[WARN] 6 秒内未检测到 WinUSB Bootloader，请检查驱动状态");
            }
            RefreshDevices();
        }
        catch (Exception ex)
        {
            Log($"[ERROR] {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BtnBrowseFirmware_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 CH32V30x App 固件",
            Filter = "固件文件 (*.hex;*.bin)|*.hex;*.bin|Intel HEX (*.hex)|*.hex|RAW BIN (*.bin)|*.bin|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
            TxtFirmwarePath.Text = dlg.FileName;
    }

    private async void BtnOneClickFlash_Click(object sender, RoutedEventArgs e) => await RunFlashAsync(triggerAppFirst: true);
    private async void BtnFlashBlOnly_Click(object sender, RoutedEventArgs e) => await RunFlashAsync(triggerAppFirst: false);

    private async Task RunFlashAsync(bool triggerAppFirst)
    {
        string fwPath = TxtFirmwarePath.Text.Trim();
        if (string.IsNullOrWhiteSpace(fwPath) || !File.Exists(fwPath))
        {
            MessageBox.Show("请先选择有效的 .hex 或 .bin 固件文件。", "FTLink Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        FtdiDeviceItem? selectedFtdi = CmbFtdiDevices.SelectedItem as FtdiDeviceItem;

        SetBusy(true);
        PrgFlash.Value = 0;
        try
        {
            FirmwareImage img = await Task.Run(() => HexParser.LoadFirmware(fwPath));
            Log($"已加载 {img.FormatName} 固件: {img.Data.Length} B @ 0x{img.BaseAddress:X8}");

            string? blPath = WinUsbIapClient.FindBootloaderDevicePaths().FirstOrDefault();
            if (blPath is null && triggerAppFirst)
            {
                if (selectedFtdi is null)
                    throw new InvalidOperationException("未找到 Bootloader 设备，且未选择 FTDI App 设备用于软触发");

                Log($"通过 D2XX ({selectedFtdi.SerialNumber}) 软触发进入 Bootloader...");
                await Task.Run(() =>
                {
                    if (!D2xxNative.TriggerBootloader(selectedFtdi.SerialNumber, out string err))
                        throw new InvalidOperationException(err);
                });

                Log("等待 WinUSB Bootloader (4348:55E1) 枚举...");
                blPath = await Task.Run(() => WinUsbIapClient.WaitForBootloader(8000));
            }

            if (blPath is null)
                throw new InvalidOperationException("未检测到 WinUSB Bootloader 设备 (VID 4348 : PID 55E1)");

            await Task.Run(() =>
            {
                using var client = new WinUsbIapClient();
                client.Open(blPath);
                var blInfo = client.QueryInfo();
                Log($"已连接 WinUSB Bootloader: {blInfo.Name} {blInfo.Version} (0x{blInfo.AppBase:X8}..0x{blInfo.FlashEnd:X8})");

                client.FlashAndVerify(img, (ratio, msg) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        PrgFlash.Value = Math.Clamp(ratio * 100.0, 0, 100);
                        TxtProgressState.Text = msg;
                    });
                });
            });

            Log("刷写与全片校验通过！等待新 App 重枚举...");
            await Task.Delay(2500);
            RefreshDevices();
            if (selectedFtdi is not null)
            {
                var post = D2xxNative.QueryAppInfo(selectedFtdi.SerialNumber, out _);
                if (post is not null)
                {
                    TxtAppStatus.Text = $"App {post.AppVersion}  |  BL {post.BootloaderVersion}  |  USB {(post.IsUsbHighSpeed ? "HS" : "FS")}  |  {post.ExtraIntfName}  |  UID {post.Uid32Hex}";
                    Log($"升级闭环验证通过: App {post.AppVersion} | BL {post.BootloaderVersion}");
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[ERROR] 升级失败: {ex.Message}");
            MessageBox.Show($"升级失败：\n{ex.Message}", "FTLink Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();

    // =========================================================================
    // Tab 2: Pin & Build Configurator
    // =========================================================================
    private void SyncConfigFromUi()
    {
        if (CmbFtdiDev.SelectedItem is string dev) _config.FtdiDev = dev;
        if (CmbExtraIntf.SelectedItem is string ext) _config.ExtraIntf = ext;
        _config.LedEnable = ChkLedEnable.IsChecked == true;
        if (CmbLedPort.SelectedItem is string lp) _config.LedPort = lp;
        if (CmbLedPin.SelectedItem is int lpin) _config.LedPin = lpin;
        _config.LedActiveHigh = ChkLedHigh.IsChecked == true;

        _config.BootBtnEnable = ChkBootBtn.IsChecked == true;
        if (CmbBtnPort.SelectedItem is string bp) _config.BootBtnPort = bp;
        if (CmbBtnPin.SelectedItem is int bpin) _config.BootBtnPin = bpin;

        _config.UseHwSpi = ChkHwSpi.IsChecked == true;
        _config.UidSerial = ChkUidSn.IsChecked == true;
        _config.SwdDualWire = ChkSwdDualWire.IsChecked == true;
        _config.ForceUsbFs = ChkForceFs.IsChecked == true;
        _config.DebugPrint = ChkDebugPrint.IsChecked == true;

        _config.UsbManufStr = TxtUsbManuf.Text.Trim();
        _config.UsbProdStr = TxtUsbProd.Text.Trim();
        _config.UsbUartStr = TxtUsbUart.Text.Trim();
        _config.UsbDapStr = TxtUsbDap.Text.Trim();
        _config.DapVendorStr = TxtDapVendor.Text.Trim();
        _config.UsbSnPrefix = TxtSnPrefix.Text.Trim();
    }

    private void UpdateConfigPreview()
    {
        SyncConfigFromUi();
        var conflicts = CodeGenerator.ValidatePinConflicts(_config);
        if (conflicts.Count == 0)
        {
            BdrConflict.Background = new SolidColorBrush(Color.FromRgb(0xDA, 0xFB, 0xE1));
            BdrConflict.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xC2, 0x6B));
            TxtConflictSummary.Foreground = new SolidColorBrush(Color.FromRgb(0x11, 0x63, 0x29));
            TxtConflictSummary.Text = "引脚检查通过：与 JTAG (PA4~7)、UART (PA2~3)、USB、SWD 预留均无冲突";
        }
        else
        {
            BdrConflict.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF8, 0xC5));
            BdrConflict.BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xA7, 0x2C));
            TxtConflictSummary.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x67, 0x00));
            TxtConflictSummary.Text = string.Join(Environment.NewLine, conflicts);
        }

        TxtPreviewHeader.Text = CodeGenerator.GenerateBoardCfgHeader(_config);
        TxtPreviewCmake.Text = CodeGenerator.GenerateBuildOptionsCmake(_config);
    }

    private void ConfigControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_uiReady) UpdateConfigPreview();
    }

    private void GridMpssePins_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(UpdateConfigPreview);
    }

    private void BtnRefreshPreview_Click(object sender, RoutedEventArgs e) => UpdateConfigPreview();

    private void BtnWriteConfigFiles_Click(object sender, RoutedEventArgs e)
    {
        UpdateConfigPreview();
        string? ws = FindWorkspaceRoot();
        if (ws is null)
        {
            MessageBox.Show("未能自动定位 FTDI_Sim_Workspace 根目录（需包含 App 与 Bootloader 目录）。", "FTLink Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var conflicts = CodeGenerator.ValidatePinConflicts(_config);
        if (conflicts.Any(c => c.StartsWith("[冲突]")))
        {
            var r = MessageBox.Show($"检测到引脚冲突：\n{string.Join("\n", conflicts)}\n\n仍要写入文件吗？",
                "引脚冲突警告", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
        }

        string hdrPath = Path.Combine(ws, "App", "User", "board_cfg.h");
        string cmakePath = Path.Combine(ws, "App", "build_options.cmake");
        File.WriteAllText(hdrPath, TxtPreviewHeader.Text);
        File.WriteAllText(cmakePath, TxtPreviewCmake.Text);

        MessageBox.Show($"已写入配置文件：\n- {hdrPath}\n- {cmakePath}\n\n重新编译 App 即可生效。",
            "写入成功", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
