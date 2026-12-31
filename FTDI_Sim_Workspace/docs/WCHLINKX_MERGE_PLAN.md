# XLink × WCH-LinkX 合入与统一物理拓扑实施计划（v2.0）

> **文档状态**：实施基线 v2.0（已按 `WCH_Debuggger_Reverse` `feat/cherryusb-usbhs` @ `05b4343` 最新进展同步更新）  
> **日期**：2027-01-01（v1.0 初稿 2026-12-27）  
> **涉及仓库**：
> - XLink 主线：`D:\MyProjects\2_MyDesigns\MCU_JTAG_Simulator\FTDI_Sim_Workspace`（`v1.9.0` @ `d5bf8c1`）
> - WCH-LinkX 源分支：`D:\MyProjects\2_MyDesigns\WCH_Debuggger_Reverse\firmware\CH32V_WCH_LINKE_RE\.worktree\cherryusb-usbhs`（`05b4343`）
>
> **核心前提与架构对齐**：
> 1. XLink 保留 FT2232H (`0403:6010`) + CMSIS-DAP v2 (`MI_02`) + WCH-LinkX HS (`MI_03`) 四接口同时在线共存（均免驱）。
> 2. **DAP SWD 与 WCH 2-wire SWD 关系：默认复用（共享 `SPI2` + 会话级互斥仲裁），同时通过编译宏支持“独立双口可选配置”（`WCH_SWD_SHARED_WITH_DAP = 1 / 0`）**，详见 §1.0。
> 3. **物理拓扑已统一为 `MOSI --[330Ω]--> SWDIO <-- MISO`（MOSI 侧串阻、MISO 直连目标）**：`wlinkx` 侧已在提交 `4531b95` 默认启用 `WIRE_SPI_MISO_DIRECT = 1` 并改用开漏 `NRST`（`7276d0b`）。
> 4. **WCH 单线（1-wire SDI，如 CH32V003）**：`wlinkx` 已在 `959c76c` 实片打通并在 `a0e9e18` / `93b3588` 提供 `LINK_ENABLE_1WIRE` 与 `SDIO_1W_SEPARATE_PIN` 编译期分离宏，**Phase 1 即可直接带入 1-wire 支持**（自研新板可独立引出单线脚）。

---

## 1. 物理口复用 vs 独立 vs 可配置对齐，与 WCH-LinkX 侧适配清单

### 1.0 DAP SWD 与 WCH 2-wire SWD：复用 vs 分开 vs 可选可配置

| 维度 | 方案 A：复用同一组 `SPI2` 口（**默认推荐**） | 方案 B：物理分开（DAP 走 `SPI2`，WCH 走 `SPI3`） | 方案 C：编译期宏可配置（**软件架构目标**） |
|---|---|---|---|
| **硬件接口 & BOM** | 共用 1 组 4 线调试口（`PB12..15`），**零新增电平转换器/排针**，现有 `PMODMaster` 老板直接刷固件就能用 | 需 2 组独立调试排针 + 2 套高速宽压 `SN74AXC` 电平转换器，多占 4 个 MCU 引脚 | 同一套源码用 `WCH_SWD_SHARED_WITH_DAP`（`1`=复用 `SPI2`，`0`=独立 `SPI3`）切换，老板/新板通吃 |
| **并发能力** | 会话级互斥（同时只连 ARM 或 WCH，空闲可抢占），不要求双口并发 | 可真正同时插着 ARM + WCH 双目标板并发调试 | 复用模式走 `debug_bus_owner` 互斥；独立模式跳过互斥（或仅保留 RAM 缓冲仲裁） |
| **外设与引脚约束** | **零新增引脚冲突**（`SPI2` 固定 `PB12..15`，不碰 `SPI3`/`UART4`/`UART5`） | `SPI3` 默认映射 `PB3/PB4/PB5` 需 `GPIO_Remap_SWJ_Disable` 释放 JTDO/JNTRST（不能与 MCU 自身 JTAG 共用，仅保留 SWD `PA13/14`）；若重映射到 `PC10/11/12` 则**与 `UART4/UART5` 直接冲突** | 复用模式零冲突；独立模式默认绑 `SPI3` (`PB3/4/5`) + 独立 `WCH_NRST` 脚，与 `UART4/5` 零冲突 |
| **实现难度** | **低~中**：`wire_phy.c` 迁到 `SPI2` + 加 8 步 `debug_bus_owner` 仲裁（约 150 行） | **低（外设侧）**：`wire_phy.c` 迁到 `SPI3`，外设免仲裁；但若 64 KB RAM 下仍共享 8 KB 缓冲池，仍需缓冲互斥或各自独立 | **仅比方案 A 多 ~30 行宏抽象**：只要把 `wire_phy.c` 的 SPI 外设/GPIO 抽成 `WCH_SPI` 宏，复用和独立就天然同时支持 |
| **适用场景** | 现有 `PMODMaster`、紧凑版、三域 VREF 满血版（省 1 路电平域） | 专用多路测试台 / 需要 ARM+WCH 同时在线不拔线的治具 | **最终落地形态**：默认 `WCH_SWD_SHARED_WITH_DAP=1`，新板有需要时一行 `-D` 切独立口 |

### 1.1 统一拓扑 `MOSI --[330Ω]--> SWDIO <-- MISO`（`wlinkx` 侧已原生对齐）

```text
统一双线调试口 (复用模式默认 SPI2: PB13/14/15；独立模式可选 SPI3: PB3/4/5)：

  MCU SCK  (PB13) ─────────────────────────────► Target SWCLK
  MCU MOSI (PB15) ──[ 330 Ω ]──┬───────────────► Target SWDIO
                               │
  MCU MISO (PB14) ─────────────┘  (直连采样，永不推挽输出!)
  MCU nRST (PB12) ──(Open-Drain)───────────────► Target nRST
```

### 1.2 `wlinkx` (`05b4343`) 现状核对与剩余合入改造项

相比 v1.0（2026-12-27），`wlinkx` 侧已经完成了大量前置铺垫，剩余改造大幅收敛：

| 原规划项 | `wlinkx` (`05b4343`) 当前状态 | 合入 XLink 时仍需做的事 |
|---|---|---|
| **正拓扑 `WIRE_SPI_MISO_DIRECT=1`** | **已完成**（`4531b95` 设为默认，已移除 `TX_PP6` 与直连 `MISO` 推挽拉高） | 保持 `WIRE_SPI_MISO_DIRECT=1`，直接复用 |
| **开漏 `NRST` (`PB12`)** | **已完成**（`7276d0b` 默认 `PB12` 开漏，避开 `PC6..9`） | 复用模式与 DAP 共用 `PB12`；独立模式另配 `WCH_NRST` 脚 |
| **`SPI1` → `WCH_SPI` (`SPI2`/`SPI3`) 抽象** | **待做**（`wire_phy.c` 仍硬编码 `SPI1`、`GPIOA->CFGLR`） | 抽象为 `WCH_SPI` + `WCH_SWD_CFG_REG`（`SPI2` 走 `GPIOB->CFGHR`，`SPI3` 走 `GPIOB->CFGLR`），显式配 `CTLR1/CTLR2/HSCR` 与 `SSM/SSI=1` |
| **无 `fence.i` 的临界区锁** | `usb_transport_irq_lock` 仍调 SDK `NVIC_DisableIRQ()` | 替换为 XLink 同款 `PFIC->IRER/IENR` 宏（`dap_phy_ch32v30x.c:285-295`） |
| **18 MHz 串阻边沿实板回归** | 已在 `CH32V307V-R1` 跑通正拓扑，尚未在 `PMODMaster` (`SPI2` + 实际板载串阻) 实测 | 合入后在 `PMODMaster` 上实测 `9 MHz / 18 MHz` 64 KB 读写与 10 分钟 soak |

### 1.3 1-wire SWIO（CH32V003 等）与多串口引脚冲突约束

`wlinkx` 已在 `959c76c` 实片打通 CH32V003 1-wire SWIO（Mode 0 & Mode 1），并在 `a0e9e18` / `93b3588` 提供 `LINK_ENABLE_1WIRE` 与 `SDIO_1W_SEPARATE_PIN` 编译宏，因此 **Phase 1 即可直接带入 1-wire 支持**：

- **老板 / 复用单线模式（`SDIO_1W_SEPARATE_PIN=0`）**：注意原 `wlinkx` 复用单线走的是 `PA7 (TIM3_CH2 / DMA1_Ch3)`，与 XLink `SPI1 (JTAG)` 冲突；若要在 `SPI2 (PB15)` 上复用单线，`PB15` 仅有 `TIM1_CH3N` 互补通道，硬件折腾成本高。
- **新板推荐独立单线脚（`SDIO_1W_SEPARATE_PIN=1`）**：
  - 默认推荐 `PA9`（`TIM1_CH2`，`DMA1_Ch5`）+ 外部 1 kΩ 上拉（或可选独立上拉脚 `SDIO_1W_HAS_PULLUP=1`），与 XLink `SPI1` (`DMA1_Ch2/3`) 和 `USART2` (`DMA1_Ch6/7`) 零冲突。
  - **多串口引脚冲突提醒**：`PA9` 同时是 `USART1_TX`（`FT4232H` 三串口方案里的 UART2，`DMA1_Ch4`），且 `PB6/PB7` 已被 USBHS 占用无法重映射 `USART1`。因此若新板同时需要 **独立 1-wire + 多路 UART**：
    - **2 串口版**：UART1=`USART2 (PA2/3)`、UART2=`UART4 (PC10/11)`，完全空出 `PA9` 给 1-wire；
    - **3 串口版**：UART1=`USART2 (PA2/3)`、UART2=`UART4 (PC10/11)`、UART3=`UART5 (PC12/PD2)`（或 `UART7`），同样空出 `PA9` 给 1-wire（或将 1-wire 改至 `PA8 / TIM1_CH1`）。

---

## 2. USB 接口、端点与 SDI printf 路由方案

### 2.1 四接口免驱布局（`0403:6010`, `bcdDevice=0x0700`, `bcdUSB=0x0210`）

- 保持设备描述符 `bDeviceClass/SubClass/Protocol = 00/00/00`（不改 `EF/02/01`、不加 IAD），100% 保证 Windows `ftdibus.sys` 零回归风险。
- 端点全部落在 `EP0..EP7`（8 组以内）；若未来叠加 `FT4232H`（`PID=0x6011`）则按 `EXTENSIONS_ROADMAP.md` 顺延至 `EP9..EP11`（CH32V307 16 组双向端点 `EP9` 已实板验证通过）：

| 接口 | 功能 | 端点 | 驱动绑定 |
|---|---|---|---|
| `MI_00` | FTDI JTAG (MPSSE) | `0x81 IN` / `0x02 OUT` | 官方 `ftdibus.sys`（端点硬编码，不动） |
| `MI_01` | FTDI UART (6 Mbps) | `0x83 IN` / `0x04 OUT` | 官方 `ftdibus.sys`（端点硬编码，不动） |
| `MI_02` | CMSIS-DAP v2.1 | `0x85 IN` / `0x05 OUT` | MS OS 2.0 Function Subset (`bFirstInterface=2`) → `WINUSB` + DAP GUID |
| `MI_03` | WCH-LinkX HS | CMD: `0x86 IN / 0x06 OUT`<br>DATA: `0x87 IN / 0x07 OUT` | MS OS 2.0 Function Subset (`bFirstInterface=3`) → `WINUSB` + `{9F4A2C10-7B3E-4D85-A612-80F01A860001}` |

> **关键约束**：MS OS 2.0 描述符含两个 Function Subset 后总长约 `338 B`，XLink 当前 `CONFIG_USBDEV_REQUEST_BUFFER_LEN = 512` 已足够（合并时切勿被 WCH 侧的 256 覆盖）；且开发期需更换序列号后缀避开 Windows `usbflags` 缓存。

### 2.2 SDI printf 路由与操作码更新（**已修正 `0x28` 冲突**）

当前 `wlinkx` (`05b4343`) 的 `hs_proto_defs.h` 已分配至：
- `0x27`：`HS_OP_SPI_DIAG`
- `0x28`：`HS_OP_POWER_CTRL`（新增，原计划 `HS_OP_SDI_READ` 撞号）
- `0x29`：`HS_OP_CLEAR_FLASH`（新增，救砖清片）

因此 Phase 1 裁掉独立 CDC-ACM 后，新增的批量拉取 SDI 命令顺延为 **`HS_OP_SDI_READ = 0x2Au`**（单次从 `cdc_ring[512]` 拉取 `≤ 504 B` + 返回溢出计数，保留 `sdi_printf.c` 采集层与背压语义，USB 侧零新增接口/IAD/驱动风险）。备选方案 C（Channel B 软切复用）与方案 B（独立 CDC-ACM + IAD）保留为后续可选项。

---

## 3. 总线所有权仲裁与防呆设计（DAP ↔ WCH-LinkX 共用 SPI2）

因为不要求同时使用 DAPLink 与 WCH-LinkX，采用**会话级独占 + 空闲可抢占**仲裁器 `debug_bus_owner`：

- **状态**：`OWNER_NONE` / `OWNER_DAP` / `OWNER_WCH`
- **切换铁律（8 步）**：
  1. 拒收旧所有者新事务，强制 `sdi_printf_set_enable(0)`（严禁 WCH 后台 SDI 轮询在 DAP 会话中偷偷动 SPI/GPIO）；
  2. 等待在途原子操作完成、SPI `BSY == 0`（带硬件 `TIM2` 超时）；
  3. 停 TIM/DMA/SPI (`SPE=0`)，清 `RXNE`/`OVR`；
  4. 释放 `SCK/MOSI/MISO/nRST` 到安全空闲态（`nRST` 开漏释放高阻，避免误复位目标）；
  5. 复位旧协议状态机（`dap_core_reset()` 或 `hs_proto_reset() + flash_prog_reset()`）并递增 `session_gen` 废弃迟到 USB 回调；
  6. 完整重写 `SPI2->CTLR1 / CTLR2 / HSCR`（DAP：`8b LSB CPOL1 CPHA2`；WCH：`16b MSB CPOL0 CPHA1 + SSM/SSI=1`）；
  7. 预置 GPIO `ODR` 空闲电平后再切 `AF_PP`；
  8. 切换 `owner` 为新所有者，允许新协议执行 `Connect/Attach`。
- **异常退出防死锁**：若对方处于空闲态（无在途 Flash 写流 / 无在途 `TransferBlock`），新协议收到 `DAP_Connect` 或 `HS_OP_ATTACH` 允许直接抢占；USB Bus Reset 统一归零至 `OWNER_NONE`。

---

## 4. SRAM / Flash 资源账本与安全复用边界

基于两边最新 `.map` 实测数据：
- **XLink (`App/build`, 64 KB 链接脚本)**：`.text 39.5 KB`，静态 RAM `27.59 KiB` + 栈 `2 KiB` = **`29.59 KiB`**（大户：UART RX DMA `8 KB` + UART IN `4 KB` + **DAP RX/TX `8 KB`**）。
- **WCH-LinkX (`build_spi1_bl` @ `05b4343`)**：`.text 45.8 KB`（`0xB708`），`.data 10.5 KB`（`0x2A20`，含 `.highcode`）+ `.bss 14.3 KB`（`0x3908`）= **静态 RAM `24.8 KB`**（大户：`.highcode ~10 KB` + **`s_page_buf 4 KB + s_hs_slot1 4 KB = 8 KB`** + EP 缓冲 `3 KB`）。

### 分阶段资源策略
1. **默认目标平台（64 KB+ SRAM：`CH32V307RCT6` / `CH32V305CCT6`）**：
   - **必做**：`8 KB` 共享缓冲 `union`（DAP 8×512 RX/TX ↔ WCH `page_buf 4 KB + slot1 4 KB`），省 `8 KB`。
   - **P0 防护（USB DMA 踩踏防护）**：由于 `dap_transport_usb.c` 会预先把 OUT 端点 arm 到 `s_rx_buf`，**严禁裸 union 直接暴露给未静默的 USB DMA**！必须在以下二选一落防呆：
     - **推荐**：为 DAP OUT / WCH DATA OUT 各保留独立 `512 B` USB DMA 暂存区（共多花 1 KB），经 `owner` 校验后再拷入 `8 KB` 共享池；
     - 或在释放 `owner` 时严格撤销/NAK 对方 OUT 端点并等待 DMA 完全停止后再切换。
   - **`.highcode` (~10 KB) 处理**：64 KB SRAM 下，做完 8 KB union + 合并单份 CherryUSB 后，总占用约 **~44–46 KiB / 64 KiB**（余量 ~18–20 KiB）。**Phase 1 先保留 `.highcode` 在 SRAM 确保 18 MHz 时序零回归；Phase 2 再单独做移回零等待 Flash + 去 `fence.i` 的 A/B 回归测试**。
2. **32 KB SRAM 平台（如 `CH32V305GBU6`）**：
   - 四合一默认不开启；若强行适配 32 KB，除 8 KB union + `.highcode` 移回 Flash 外，还必须裁剪 `UART_RX_DMA_SIZE` `8K→4K`（-4 KB）+ `DAP_PACKET_COUNT` `8→4`（-4 KB）并关闭 1-wire。

---

## 5. 其他已核实的跨仓库冲突清单（合并必改）

| 冲突项 | XLink 现状 | WCH-LinkX (`05b4343`) 现状 | 合入处置 |
|---|---|---|---|
| **CherryUSB 栈** | `third_party/CherryUSB`（含 ch32hs 修复 + 16 端点） | `third_party/cherryusb`（旧配置 5 端点） | 统一收敛到 **XLink 一份 CherryUSB**，端点表统一 16 端点 |
| **`hs_proto` 操作码 `0x28`** | 原计划分配给 `HS_OP_SDI_READ` | 已分配给 `HS_OP_POWER_CTRL`（`0x29` 为 `HS_OP_CLEAR_FLASH`） | **`HS_OP_SDI_READ` 顺延至 `0x2A`** |
| **备份寄存器 `BKP_DR3`** | `BKP_DR3..DR5` 用于 USBHS SOF 看门狗跨复位取证 | `BKP_DR3` 存 Mode 0/1 切换魔数 (`USB_MODE_BKP_REG`) | 合入版走 `MI_03` 共存不切 Mode 0/1，**屏蔽 WCH 的 `BKP_DR3` 读写**（若保留则迁至 `BKP_DR6+`） |
| **引脚 `PC8` / `PB12`** | `PC8` 为状态 LED，`PB12` 为 SWD 开漏 `nRST` | `7276d0b` 已改为 `PB12` 开漏 `NRST`（不再占 `PC8`） | 直接对齐；启用 `TIM1` 单线时确保 `BDTR.BKE = 0` 且 `PB12` 保持 GPIO 开漏 |
| **引脚 `PA9`（1-wire vs UART2）** | `FT4232H` 三串口规划曾列 `USART1 (PA9/PA10)` | `SDIO_1W_SEPARATE_PIN=1` 默认 `PA9 (TIM1_CH2 / DMA1_Ch5)` | 多串口板改用 `USART2 + UART4 + UART5`，空出 `PA9` 给独立 1-wire |
| **定时资源** | 未使用 `TIM2` / `TIM4` | `TIM2` 做超时/tick、`TIM1`+`TIM4` 做 1-wire TX/RX | 零冲突，直接保留 |

---

## 6. 合入前仅剩的 4 项工程核对（原 6 项中的拓扑与 1-wire 均已在 `05b4343` 闭环）

1. **`SPI1 → WCH_SPI (SPI2 / SPI3)` 迁移检查**：`wire_phy.c` 迁到 `SPI2`（APB1 = 144 MHz）或 `SPI3`（APB1 = 144 MHz）时，确认 `SPI2/SPI3` 的 `HSCR`、16-bit 双半字 `TXE` 流水及 `GPIOB->CFGHR/CFGLR` 掩码无硅片差异。
2. **`PMODMaster` 实板 18 MHz 串阻回归**：合入后在 `PMODMaster` (`SPI2` `PB15` 串阻) 上实测 WCH 2-wire `9 MHz / 18 MHz` 64 KB 读写与 10 分钟 soak。
3. **上位机 `wlinkx.exe` 动态接口/管道发现**：从硬编码 `VID=1A86&PID=80F0` + `EP1/EP2` 改为按 `HS_WINUSB_GUID_STR` 枚举接口并通过 `WinUsb_QueryPipe` 动态识别 CMD/DATA 管道（同时兼容独立版和 XLink 合入版），并对接 `HS_OP_SDI_READ (0x2A)`。
4. **`wlinkx` 源分支同步**：`feat/cherryusb-usbhs` 当前领先远端 26 个提交，合入前建议先在 `WCH_Debuggger_Reverse` 侧 `push` 并打基线 tag 锁定版本。
