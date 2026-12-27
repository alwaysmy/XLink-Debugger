# GD32F350 USBFS 1.25 KB 单口 FIFO 并发冲突问题交接文档

> **创建日期**：2026-12-27  
> **适用目标**：`GD32F350_FT2232H_DAP`（`GD32F350G8`, USB Full-Speed 12 Mbps, 64 B MPS）  
> **关联基线提交**：`e0514e4`（含统一回归套件 `tests/run_full_regression.py`）  
> **现状定性**：日常 Vivado `0x19` 纯写烧录、短包 `0x39` 读回、单跑 JTAG（T05）及单跑 SWD（T07）均 **100% PASS**；但在**持续大块全双工 `0x39` 压测（T06）**与 **JTAG + SWD 双接口并发（T08）**下稳定复现数据完整性错误，交由独立线程专项排查修复。

## 1. 现象与实测证据

在 `71CCCBA` / `GD71CCCBW`（GD32F350G8 连接 Zynq-7020 + 另一颗 GD32F350 SWD 目标）上运行统一回归套件：

- **单独功能全部正常**：
  - `T01`–`T04`（EEPROM/扩展诊断、MPSSE 全指令矩阵、64–2048 B USB 边界与 Latency Timer、20× Purge/Reset）：全部 **PASS**。
  - `T05_jtag_sweep_ber`：Zynq-7020 (`0x23727093` + `0x4BA00477`) 1–30 MHz 扫频 + 200× IDCODE + 30 MHz 下 32–64 KB BYPASS PRBS：**`0 / 262,144`（及 Opt 1 下 `0 / 524,288`）位错，PASS**。
  - `T07_swd_dap_stress`：CMSIS-DAP v2 (`GD71CCCBW`) 5× 会话重连 + 20×4 KB Flash 读回 CRC (`d09cc89bb968`)：**PASS**。
- **两类并发压力场景稳定复现错误**：
  1. **`T06_mpsse_stress`（单接口持续 4 KB 全双工 `0x39` 回环）**：
     - `0x19` 纯写阶段稳定通过（`927.0 KiB/s` / `7.59 Mbps`）。
     - 进入 `0x39` 连续 4 KB 读写回环后，偶发在若干 chunk 处出现**精确 4 字节（1 个 32-bit DWC2 FIFO word）错位/重复**。典型实测输出：
       ```text
       [FAIL] T06_mpsse_stress ( 0.22s) | 0x39 stress chunk 8 mismatch (4B, first4=[(185, '0xae', '0x6'), (186, '0x6c', '0xbd'), (187, '0x98', '0x46'), (188, '0x10', '0x3e')])
       ```
       实测核对过该 4 字节（`0x06 0xBD 0x46 0x3E`）在同包邻近偏移处原样重复出现，高度符合 32-bit FIFO word 读写竞争特征。
  2. **`T08_concurrent_stress`（JTAG 30 MHz + CMSIS-DAP v2 SWD 并发）**：
     - JTAG 侧出现短读（例如 `Short read: expected 1025B, got 965B`）或 `12–19 / 8192` 位错。
     - 对照组：同一套脚本在 CH32V307 USB HS（`1549C1A` / `XL1549C1W`）上 `T01`–`T08` **8/8 全部 PASS**（6 s 并发 JTAG 7653 ops + SWD 256 ops，0 错），说明测试脚本本身无假阳性。

## 2. 一键复现与环境信息

### 2.1 在线测试台拓扑
- **被测板**：`71CCCBA`（FTDI JTAG） / `GD71CCCBW`（CMSIS-DAP v2），主控 `GD32F350G8`（120 MHz）。
- **烧录探头**：通过 `XL1549C1W`（PMODMASTER 板载 DAP）连接至被测 GD32F350 的 SWD 口，可直接免拆线刷写。
- **目标链**：被测 GD32F350 的 JTAG 接 Zynq-7020（`0x23727093` + `0x4BA00477`），SWD 接另一颗 GD32F350（`CPUID=0x410FC241`）。

### 2.2 编译、刷写与复现命令
```powershell
# 1. 编译默认 GD32 固件
cmake --build GD32F350_FT2232H_DAP/build -j8

# 2. 通过 XL1549C1W 刷入被测 GD32 板
pyocd load -u XL1549C1W -t gd32f350g8 -f 4M GD32F350_FT2232H_DAP/build/GD32F350_FT2232H_DAP.elf
Start-Sleep -Seconds 2

# 3. 复现场景 A（T06 持续 0x39 全双工，~1.1s 即可稳定命中）
python tests/run_full_regression.py --sn 71CCCBA --stress-kb 128 --ber-kb 32

# 4. 复现场景 B（T08 JTAG + SWD 并发，含 T07 约 25-35s）
python tests/run_full_regression.py --sn 71CCCBA --dap-uid GD71CCCBW --stress-kb 128 --ber-kb 32 --concurrent-sec 10
```

## 3. 硬件约束与代码现场分析

### 3.1 GD32F350 USBFS 控制器与 FIFO 静态划分
- 文件：`GD32F350_FT2232H_DAP/User/usbd_ftdi/usb_config.h`（L11–24）
- GD32F350 内置 Synopsys DWC2 USBFS 核，片上仅 **1.25 KB（1,280 B = 320 × 32-bit word）单口 FIFO SRAM**，且仅有 4 个双向端点（`EP0`–`EP3`）：
  - `CONFIG_USB_DWC2_RXALL_FIFO_SIZE = 512 / 4`（128 words，所有 OUT 端点共用）
  - `CONFIG_USB_DWC2_TX0_FIFO_SIZE   = 128 / 4`（32 words，`EP0 IN`）
  - `CONFIG_USB_DWC2_TX1_FIFO_SIZE   = 320 / 4`（80 words，`EP1 IN`，JTAG `0x81`）
  - `CONFIG_USB_DWC2_TX2_FIFO_SIZE   = 320 / 4`（80 words，`EP2 IN`，WinUSB DAP `0x82`）
  - `CONFIG_USB_DWC2_TX3_FIFO_SIZE   = 0`
  - 合计：`512 + 128 + 320 + 320 = 1,280 B`（100% 占满）。
- 端点映射（`GD32F350_FT2232H_DAP/User/usbd_ftdi/ftdi_usb_port.h` L6–9）：
  - `MI_00` JTAG/MPSSE：`IN = 0x81`（`TX1`）、`OUT = 0x02`（共用 `RXALL`），`FTDI_JTAG_IN_BUF_SIZE = 256`（4×64 B）。
  - `MI_02` WinUSB DAP：`OUT = 0x01`（共用 `RXALL`）、`IN = 0x82`（`TX2`）。

### 3.2 为什么现有规避措施只覆盖了部分路径
1. **DAP 单跑已规避**：`GD32F350_FT2232H_DAP/User/board_cfg.h`（L34–40）已将 `DAP_PACKET_COUNT` 设为 `1U`，强制 DAP 自身严格 1-in-flight 半双工（收到 1 包后不提前 arm 下一次 OUT，直到回复发完）。
2. **JTAG 纯写 `0x19` 已规避**：`ftdi_usb_port.h` 启用了 `FTDI_USB_SINGLE_PORT_FIFO_GUARD = 1`，在 `common/usbd_ftdi/usbd_ftdi.c`（L744–752）中，当 `jtag_resp_size <= 2` 且有待处理 OUT 包或 MPSSE 忙时，推迟 Latency Timer 发送空 2 B 状态包，避免纯写流被空 IN 包打断。
3. **尚未覆盖的两条真实并发路径**：
   - **路径 1（T06）**：`common/usbd_ftdi/usbd_ftdi.c` 对 `JTAG_OUT_EP (0x02)` 使用 2-slot 乒乓双缓冲（`jtag_req_buf[0/1]`，`jtag_out_start()` 在主循环消费槽位前已预装下一笔 OUT 接收）。在 `0x39` 全双工模式下，主循环每产出 256 B TDO 数据即调用 `jtag_in_submit()` 向 `EP1 IN (0x81)` 写 TX FIFO，同时主机仍在持续下发 `EP2 OUT (0x02)`，导致 DWC2 SIE 写 `RXALL` 与 CPU/SIE 读写 `TX1` 在单口 SRAM 上重叠。
   - **路径 2（T08）**：`usbd_ftdi.c`（JTAG `0x81/0x02`）与 `GD32F350_FT2232H_DAP/User/dap/dap_transport_usb.c`（DAP `0x82/0x01`）各自独立调用 `usbd_ep_start_read()` / `usbd_ep_start_write()`，彼此无互斥感知；并发运行时双方同时抢占同一块 1.25 KB 单口 FIFO 与 `RXALL`。

## 4. 已验证的尝试与结论（避免重复踩坑）

- **尝试：在 `usbd_ftdi.c` 禁用 GD32 的 JTAG OUT 乒乓双缓冲（强制单槽半双工）**
  - **结果**：`T06` 的 `0x39` 压测报错消失（**0 错**），但 `0x19` 纯写吞吐从 **`927 KiB/s` 暴跌至 `492 KiB/s`（-47%）**，且 **`T08` 跨接口并发仍会出错**。
  - **结论**：一刀切关双缓冲性价比太低，已回退，未合入主线。

## 5. 给独立线程的排查与修复建议（按优先级）

1. **核查 CherryUSB DWC2 底层 FIFO 读写与中断临界区**：
   - 检查 `third_party/CherryUSB/port/dwc2/usb_dc_dwc2.c` 在 GD32F350 上的 `dwc2_ep_write_fifo()` / `dwc2_ep_read_fifo()` 实现：
     - 写 `TX FIFO`（主循环 `usbd_ep_start_write`）期间是否被 `USBFS_IRQn` 的 `RXFLVL`（读 `RXALL FIFO`）打断？虽然 `jtag_in_submit()` 外层加了 `ftdi_usb_irq_lock()`，但 `usbd_ep_start_write` 若使用 `TXFE` 中断分段填 FIFO（256 B = 4×64 B），后续 3 包是在 ISR 中写的，需核对 `RXFLVL` 与 `TXFE` 同时置位时的处理顺序，以及 `dap_transport_usb.c` 中 `usbd_ep_start_write` 是否与 `jtag_in_submit` 存在竞争。
     - 检查 `GRXFSIZ` / `DIEPTXFx`（`512 / 128 / 320 / 320`）是否满足 GD32F350 手册对 DWC2 最小/对齐要求，以及 `FTDI_JTAG_IN_BUF_SIZE` 改为 `64 B`（单包直发，彻底消除 `TXFE` 分段中断）对 T06 正确性与吞吐的影响。
2. **动态半双工（仅在带读指令活跃时抑制 OUT 预装）**：
   - 纯写指令（`0x10/11/18/19` 等）保留 OUT 乒乓双缓冲以维持 `~927 KiB/s` 满速；
   - 仅当当前或刚处理的指令产生实际 IN 响应（`jtag_resp_size > 2` 或 `jtag_write_busy == 1`）时，暂缓 `jtag_out_start()` 直到 `EP1 IN` 完成回调（`jtag_in_done`）再重新 arm OUT。这样既不伤 `0x19` 吞吐，又能彻底消除 `0x39` 的 IN/OUT 重叠。
3. **跨接口轻量化调度（解决 T08）**：
   - 在 `GD32F350` 平台上引入极简全局 USBFS 活跃状态标志（如 `g_usbfs_in_busy_mask` / `g_usbfs_rx_hold`），当 `MI_00 (JTAG)` 或 `MI_02 (DAP)` 任一方正在进行硬件 FIFO 搬运或 IN 传输时，另一方延迟至当前包完成中断后再提交，避免双接口同时撞击单口 FIFO。
   - 若实测证实是 GD32F350 硅片 DWC2 SIE 层在单口 SRAM 上无法同时承接“主机发 OUT + 主机拉 IN”，则方案 2 + 方案 3（按需半双工门控）即为最稳妥的软件闭环。

## 6. 验收标准

修复完成后需在同一块 GD32F350 板（`71CCCBA` / `GD71CCCBW`）上满足全部指标：
1. `python tests/run_full_regression.py --sn 71CCCBA --dap-uid GD71CCCBW --stress-kb 512 --ber-kb 32 --concurrent-sec 10`：**8/8 全部 PASS，0 误码、0 短包**。
2. `T06` 中 `0x19` 纯写吞吐保持在 **`>= 850 KiB/s`**（不因修复牺牲主路径下载速度）。
3. CH32V30x（`App/`）所有 6 个编译变体与 GD32 默认构建零警告通过，且 CH32 端行为零退化。

## 7. 独立代码审核补充提示（供排查线程优先核对）

1. **`T06` 走的是内部回环（`0x84`）**：`T06` 的 4 B 错位完全绕过了外部 SPI/TDO 电气链路，因此可 100% 排除外部电平/信号完整性因素，问题必定出在 **GD32 USBFS DWC2 FIFO/驱动层或 `usbd_ftdi.c` 缓冲管理层**。
2. **排查竞争假设**：关闭 OUT 双缓冲虽然能消除 T06 报错，但同时改变了 USB OUT 中断节奏与前后台槽位切换。建议在定论为硅片级单口 FIFO 冲突前，同步排查：
   - `GD32F350_FT2232H_DAP/gd32_bsp/dwc2/usb_dc_dwc2.c` 中 `RXFLVL` 读 FIFO 与 `TXFE`/主循环写 FIFO 的并发/中断重入；
   - `common/usbd_ftdi/usbd_ftdi.c` 中 `g_usb_session_gen`（`USBD_EVENT_SUSPEND`/`RESUME` 自增但未清槽）与 `USBD_EVENT_CLR_HALT`（双槽满时清空非消费槽）是否被意外触发。

---

## 8. 根因定案、修复与实测验收（2026-12-27 已闭环）

### 8.1 硅片级根因实证
1. **数据字单口 SRAM 冲突（`T08` 12–19 bit 错码 / `T06` 4 B 错位）**：
   - 在基线固件上连续抓取 5 次 `T08` 失败样本，**5/5 均为精确连续 4 字节（1 个 32-bit FIFO word）被改写**；加上 22 B MPSSE 命令头后，错位偏移位于 USB OUT（`EP2 OUT` / `RXALL`）的 `732 / 924 / 508 / 908 / 572`，**全部精确 4 字节对齐（`% 4 == 0`）**，而被篡改的 4 字节内容来自并发的 `TX2`（DAP SWD Flash 读回数据）。
   - 机理：GD32F350 USBFS 的 1.25 KB FIFO 为**单口 SRAM**。当 CPU 通过 `USB_OTG_FIFO` 读 `RXALL` 或写 TX FIFO 时，若 USB SIE 同时为 IN token 读取 `TX1`/`TX2`，单口 SRAM 发生读写冲突，导致当次 32-bit word 损坏。`0x19` 纯写不出错是因为 `EP1/EP2 IN` 此时 `EPENA=0`，不存在 SIE 读 TX FIFO。
2. **状态字 `GRXSTSP` 冲突（30 s 重压下 `Short read: expected 1025B, got 965B`）**：
   - 仅保护 `dwc2_ep_read()` / `dwc2_ep_write()` 后，30 s 并发压测下 `g_out_discard_bytes` 仍出现 `0x2E4`（740 B），证实 `USBD_IRQHandler` 读取 `USB_OTG_GLB->GRXSTSP`（同样位于 RxFIFO 单口 SRAM）也会与 SIE 读 TX FIFO 冲突，导致 `BCNT`/`EPNUM` 被破坏而丢包。
3. **`CGINAK` → `SGINAK` 跨时钟域（120 MHz AHB / 48 MHz PHY）吞脉冲**：
   - `RXFLVL` 处理 `STS_DATA_UPDT` 刚执行 `CGINAK` 退出后约 200 ns，NVIC tail-chain 立即进入 `STS_XFER_COMP` 再次置位 `SGINAK`；前一次 `CGINAK` 尚未同步完会覆盖新 `SGINAK`，导致 `GINAKEFF` 超时并拖慢 `0x39` 全双工速率。

### 8.2 驱动层最小修复
仅修改 `GD32F350_FT2232H_DAP/gd32_bsp/dwc2/usb_dc_dwc2.c`（+48 行，以 `dwc2_is_gd32_no_hwcfg(busid)` 严格门控，零改动 `common/` 与 CH32 `App/`）：
- 新增 `dwc2_gd32_fifo_lock_in()` / `dwc2_gd32_fifo_unlock_in()`：
  - **快路径零开销**：当 `EP0–EP3 IN` 的 `DIEPCTL_EPENA` 均为 `0`（如 `0x19` 纯写下载）或 `GINTSTS.GINAKEFF` 已置位（嵌套调用）时直接返回。
  - **IN 互斥与 CDC 同步**：置位 `DCTL |= SGINAK` 并轮询等待 `GINTSTS.GINAKEFF`（每 16 次迭代重申 `SGINAK` 规避 48 MHz CDC 吞脉冲，上限 1000 次 ≈ 100 µs > 单包最大 60 µs）；释放时写 `DCTL |= CGINAK` 并等待 `GINAKEFF` 清零。
- 包裹全部 CPU 访问单口 FIFO SRAM 的路径：`USBD_IRQHandler` 中整个 `RXFLVL` 块（`GRXSTSP` + `dwc2_ep_read()` + 丢弃读循环）、`dwc2_ep_write()` 与 `dwc2_ep_read()`。

### 8.3 实板验收与压测结果（`71CCCBA` / `GD71CCCBW`）
- **标准 §6 验收**（`--stress-kb 512 --ber-kb 32 --concurrent-sec 10`）：**8/8 PASS（35.72 s）**
  - `T05_jtag_sweep_ber`：`0 / 262,144` bit err @ 30 MHz（`258.6 KiB/s`）
  - `T06_mpsse_stress`（512 KB）：`0x19 TX = 914.3 KiB/s`（`7.49 Mbps`）、`0x39 RW = 259.5 KiB/s`（`2.13 Mbps`），`0 err`
  - `T07_swd_dap_stress`：5× 会话 + 20×4 KB Flash `SHA256=d09cc89bb968` PASS
  - `T08_concurrent_stress`（10 s）：`JTAG = 1980 ops` + `SWD = 405 ops`，`0 err`
- **扩展重压**（`--stress-kb 2048 --ber-kb 64 --concurrent-sec 30`）：**8/8 PASS（63.45 s）**
  - `T05_jtag_sweep_ber`：`0 / 524,288` bit err @ 30 MHz（`258.8 KiB/s`）
  - `T06_mpsse_stress`（2048 KB）：`0x19 TX = 918.3 KiB/s`（`7.52 Mbps`）、`0x39 RW = 262.5 KiB/s`（`2.15 Mbps`），`0 err`
  - `T08_concurrent_stress`（30 s）：`JTAG = 5134 ops` + `SWD = 1651 ops`，`0 err`
  - 压测后实时 SRAM 诊断计数器：`g_out_discard_bytes = 0`、`g_out_recov = 0`、`g_in_recov = 0`、`dbg_cnt_in_fail = 0`、`dbg_cnt_flush_to = 0`。
- **构建矩阵**：GD32 默认构建（App `30,060 B` + BL `14,024 B`，合并 `50,632 / 65,536 B = 77.3%`）及 CH32V30x `App/` 全部 6 个变体（`build`, `build_a7`, `build_fs`, `build_ft232h`, `build_spi1_usart3`, `build_strict`）均零 C 编译警告通过。
