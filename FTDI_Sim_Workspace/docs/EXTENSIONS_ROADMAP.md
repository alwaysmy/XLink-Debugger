# XLink 硬件与软件扩展评估及演进路线图

> **更新日期**: 2026-12-24  
> **适用基线**: `FTDI_Sim_Workspace` (CH32V305 / CH32V307, FT2232H + CMSIS-DAP v2.1, `XLinkStudio` V1.7.1)  
> **核实依据**: 官方数据手册 `CH32V307DS0.PDF` V3.8、官方例程 `CH32V307EVT_V3_0`、当前工程 `.map` 与源码实查。

---

## 1. 多串口扩展（双串口 / 三串口：FT4232H vs FT2232H + CDC-ACM）

### 1.1 USBHS 硬件端点与驱动兼容性
- **硬件端点实锤**：根据 `CH32V307DS0.PDF` V3.8（第 2.5.22 节）与 `CH32V307EVT_V3_0` (`DEF_UEP_NUM = 16`)，CH32V305/307 的 USBHS 设备模式提供 **16 组双向端点（`UEP0..UEP15`）**（注：旧版 V2.x 手册及早期文档误写为 8 组；`App/User/usbd_ftdi/usb_config.h` 已在提交 `611414e` 恢复 `USB_NUM_BIDIR_ENDPOINTS = 16`，且 `CH32V307RCT6` `XL1549C1W` 已实板将 CMSIS-DAP v2 挂到 `EP9 (0x09/0x89, MPS=512)` 连续 500 次 Bulk 双向收发 `46.1 ms` 零错误通过，同时 `EP1/EP2` MPSSE 回归全绿）。
- **FT4232H 五接口端点规划**（`VID=0x0403, PID=0x6011, bcdDevice=0x0800`，Vivado `hw_server` 原生支持）：
  - `MI_00`（Ch A — JTAG/MPSSE）：`EP1 IN (0x81)` / `EP2 OUT (0x02)`
  - `MI_01`（Ch B — UART1）：`EP3 IN (0x83)` / `EP4 OUT (0x04)`
  - `MI_02`（Ch C — UART2）：`EP5 IN (0x85)` / `EP6 OUT (0x06)`
  - `MI_03`（Ch D — UART3）：`EP7 IN (0x87)` / `EP8 OUT (0x08)`
  - `MI_04`（CMSIS-DAP v2 WinUSB）：`EP9 IN (0x89)` / `EP9 OUT (0x09)`（MS OS 2.0 Function Subset 指向 `bFirstInterface = 4`）
- **JTAG + 2 路串口（双串口形态）两条路线对照**：

| 对比维度 | 方案 A：FT4232H (`PID=0x6011`)，屏蔽 Port D | 方案 B：FT2232H (`PID=0x6010`) + 标准 USB CDC-ACM |
|---|---|---|
| **接口布局** | `MI_00` JTAG、`MI_01` UART1、`MI_02` UART2、`MI_03` 空置、`MI_04` DAP v2 | `MI_00` JTAG、`MI_01` UART1、`MI_02+03` CDC-ACM (UART2)、`MI_04` DAP v2 |
| **USB 端点占用** | `EP0..EP9`（10 端点，`EP9` 已在 CH32V307 实板通过 500× Bulk 零误码验证） | `EP0..EP7`（**刚好 8 端点**，也兼容仅 8 端点的 MCU 如 AT32F405） |
| **是否多出假 COM 口** | 不会（FT4232H EEPROM 关闭 Port D VCP 标志，Windows 仅出 2 个 COM） | 不会（物理与描述符均仅 2 路串口） |
| **驱动与适用场景** | 两路同构（同为 FTDI VCP / D2XX），适合 **LQFP48/64 满血版**（2/3 串口无缝切换） | UART1 走 FTDI VCP，UART2 走 Win10/11 原生免驱 `usbser.sys`，最适合 **QFN28 / 固定 2 串口版** |

- **动态模式切换（免重编译）**：在内部 Flash 配置页保存 `dev_mode`（`FT2232H+DAP` / `FT4232H+DAP` / `FT232H`），上电按配置动态加载对应描述符与 EEPROM 模板，配合 `XLinkStudio` 一键切换并软重启。

### 1.2 外设与零冲突 DMA 通道分配
- **时钟与波特率上限核实**：`SetSysClockTo144_HSE()` 中 **APB1 (`PCLK1`) 与 APB2 (`PCLK2`) 均为 `144 MHz`（DIV1）**；CH32V30x 所有 USART 固定 16 倍过采样（`BRR >= 16`），因此**所有串口理论上限均为 `9.0 Mbps`，精确无误差工程上限为 `6.0 Mbps` (`BRR=24`)**，标称 144 MHz 下无法达到 `12 Mbps`。
- **严禁使用 `USART3` 做 DMA 串口**：`USART3` 的 `DMA1_Ch2/Ch3` 与 `SPI1 (JTAG)` 直接冲突。
- **推荐 3 路全 DMA 零冲突组合（LQFP48 / LQFP64 适用）**：

| 通道 | 外设 | 引脚 | TX / RX DMA | 备注 |
|---|---|---|---|---|
| **JTAG (Ch A)** | `SPI1` | `PA4/5/6/7` | `DMA1_Ch3 / Ch2` | 最高 36 MHz |
| **SWD (MI_04)** | `SPI2` | `PB12/13/14/15` | CPU 2B 流水线 | 双线加速 36~48 MHz |
| **UART1 (Ch B)** | `USART2` | `PA2 / PA3` | `DMA1_Ch7 / Ch6` | 现有主力串口 |
| **UART2 (Ch C)** | `USART1` | `PA9 / PA10` | `DMA1_Ch4 / Ch5` | 独立 DMA 通道 |
| **UART3 (Ch D)** | `UART4`（或 `UART5` / `UART7`） | `PC10 / PC11`（或 `PC12 / PD2`） | `DMA2_Ch5 / Ch3` | 独立挂在 DMA2，与 DMA1 零竞争 |

- **软件重构方向**：将 `cdc_uart.c` 的静态全局变量抽象为面向实例的 `ftdi_uart_ctx_t uarts[3]` 结构体数组，1/2/3 路串口共用同一套引擎。

### 1.3 封装与 SRAM 约束评估（含 QFN28 `CH32V305GBU6` 专项结论）
- **当前基线占用**：单串口 + JTAG + DAP 实测静态 RAM `27.25 KB`（+ 2 KB 栈 = `29.25 KB`），单路高吞吐串口缓冲约占 `13.5 KB`。
- **推荐主控**：新画满血版（FT4232H 三路高速串口 + VREF 控制）首选 **`CH32V307RCT6` (LQFP64)** 或 **`CH32V305CCT6` (LQFP48)**，均支持 Option Bytes 配置 `64K / 96K / 128K SRAM`，且引脚充裕。
- **QFN28 (`CH32V305GBU6`) 专项评估**：
  - **引脚极限**：扣除 11 个必占脚（`VDD/VIO/VSS×2`、`OSC_IN/OUT`、`NRST`、`PB6/PB7 USBHS`、`PA13/PA14` 烧录口）、4 个 JTAG (`PA4..7`)、4 个 SWD (`PB12..15`)，仅剩 9 个 IO：`PC10/11 (UART4)`、`PC12/PD2 (UART5)`、`PC2/3 (UART7/ADC12-13)`、`PB10/11 (USART3/I2C2)`、`PC8`、`PA8/PC9`（注 6：`PA8` 与 `PC9` 内部短接合封，不可同时配置为输出）。物理引脚勉强能凑出 3 路串口，但存在三重硬伤：
    1. **SRAM 固定 32 KB（不可扩容）**：强塞 3 路串口 + JTAG + DAP 必须把每路串口缓冲压到 ~2.5~3 KB，高速并发抗抖动大幅下降；
    2. **UART7 规格风险**：手册注 4 标称 CH32V305 不支持 UART6~8（虽当前批次 A7 板实测可用，量产无保障），若改用 `USART3` 又与 `SPI1` 抢 DMA1_Ch2/Ch3；
    3. **无 ADC 脚留给 VREF 监测**：`PC2/PC3` 若做 UART7，则 QFN28 再无空闲 ADC 引脚。
  - **结论**：QFN28 若做超小体积版，建议定位为 **JTAG + SWD + 2 路串口 (`UART4` + `UART5`，配 FT2232H + CDC-ACM 方案 B)**，`PB10/11` 留给 `I2C2`（挂 IO 扩展），`PC2/3` 留给 ADC（PCB 可用 0 Ω 电阻预留 UART7 选配），不建议强上 3 路高速串口。

---

## 2. 三域独立外部 VREF 控制（1.8V / 2.5V / 3.3V / 外部引入）

### 2.1 为何不采用 CH32V305/307 独立 `VIO` 直连方案（手册硬约束核实）
经查 `CH32V307DS0.PDF` V3.8（P13、P50 表 4-2 与注 2），通过独立 `VIO` 直接让 MCU GPIO 跟踪目标电压存在 4 项硬约束，**明确不推荐**：
1. **`VDDA` 必须等于 `VIO`，且使用 ADC/DAC/OPA 时最低电压为 `2.4V`**：一旦 `VIO` 切至 `1.8V`，片内 ADC 即超规格不可用；且内部 PLL 模拟部分挂在 `VDDA` 上，动态切换 `VIO/VDDA` 存在 USBHS 掉线或系统复位风险。
2. **全片普通 IO 共用单一 `VIO` 域**：无法实现 JTAG / SWD / UART 三个端口分别运行在不同电平（且板载 LED、I2C、烧录口 `PA13/14` 均会被迫联动）。
3. **无断电高阻隔离（无 `Ioff`）**：外部目标板掉电（`VIO = 0V` 而 `VDD = 3.3V`）时直接违反供电约束，存在倒灌损伤风险。
4. **批次/位限制**：仅 `VLEVEL = 0` 芯片支持 `1.8V`（`VLEVEL = 1` 最低 `2.4V`），且 `CH32V305GBU6` 不支持 `1.2V`。

**定型原则**：MCU 本体恒定 `3.3V` 供电，各对外端口独立加定向双电源电平转换器。

### 2.2 硬件方案（含 `SWDIO_DIR` + `SN74AXC1T45` 高速宽压 SWD 方案）
- **电平转换器（严禁 TXB/TXS 自动双向芯片）**：TXB0108/TXS0108 在 15 MHz 以上或带上下拉负载时极易自激锁死，必须选用定向双电源、支持 `Ioff` 断电隔离、0.65V~3.6V 宽压高速器件：
  - **JTAG 域（36 MHz）**：1× `SN74AXC4T774`（TCK/TDI/TMS 正向，TDO 反向，带独立 OE）+ `nRST` 开漏 NMOS (`BSS138` / `2N7002`)。
  - **SWD 域（36~48 MHz，推荐 `SWDIO_DIR` 方向控制方案）**：
    - **`SWDIO`**：独立 1 颗 **`SN74AXC1T45`**（0.65V~3.6V、最高 380 Mbps、带 `DIR` 与 `Ioff`）。A 侧（MCU 3.3V 侧）按 `PB15 (MOSI) --[220~330Ω]--> A <-- PB14 (MISO)` 连接（串阻留在 MCU 侧防换向瞬间冲突），B 侧（目标 `VREF_SWD` 侧）直连目标 `SWDIO`（仅串 `22~33 Ω` 阻尼）；`DIR` 接 MCU 独立 `SWDIO_DIR` 引脚。
    - **`SWCLK` + `nRST`**：固定正向（如 `SN74AXC2T45` / `SN74AXC4T774` + `nRST` 开漏 NMOS）。
    - **优势（对比目标侧固定 470Ω 方案）**：1.2V/1.8V 目标芯片 IO 驱动能力仅 2~4 mA，读 ACK 阶段可能拉不动 470 Ω 推挽串阻；采用 `SWDIO_DIR` + `SN74AXC1T45` 后，读阶段 B 侧为纯高阻输入，目标板零负载且全压段波形干净。
    - **固件改动极轻**：`App/User/dap/dap_phy_ch32v30x.c` 中换向已集中在 `swd_pins_spi_tx/rx()`、`swd_pins_gpio_tx/rx()`、`swdio_out_pp/in_pu()`，仅需各补 1 条 `SWD_DIR_PORT->BSHR/BCR`（~7 ns），对 2 MB/s+ 吞吐几乎零损耗，同时兼容双线 SPI2 与单线 Bit-Bang。
  - **UART 域（6 Mbps）**：每路 1× `SN74AXC2T45`（或 2~3 路共用 `VREF_UART` 轨降 BOM）。
- **电压生成与内外切换（每域一套）**：
  - 可调 LDO（带 EN 脚）+ 2 颗小 NMOS 切分压电阻（生成 1.8V / 2.5V / 3.3V）+ 防倒灌理想二极管/背靠背开关切换外部 `VTREF`。
  - 通过 **I2C IO 扩展芯片（`XL9555` / `PCA9555`）** 集中控制 3 域的 `EN / SEL0 / SEL1 / EXT_SW / OE`，仅占 MCU 2 个脚。
  - 3 路 `VREF_x` 经 1:2 分压接入 CH32 内部 **ADC1 的 3 个通道**实时回读。

### 2.3 控制协议（私有扩展定位）与防烧板安全策略
- **协议属性核实**：FTDI 原生协议与 ARM CMSIS-DAP v2.1 标准规范**均不包含目标电压（mV）读取接口**（FTDI 线缆标准习惯仅用 `ADBUS7` 1-bit `VREF_DET` 判断是否上电）。因此 ADC 电压回读与 VREF 档位切换属于 **XLink 私有扩展**，采用双通道免驱暴露：
  1. 主力通道：扩展 `FT_ReadEE` / `FT_WriteEE` 虚拟地址（如 `0x5B00~0x5B0F`），支持读写 3 域模式、持久化到 Flash、以及读取 3 路 ADC 电压 (`mV`)。
  2. 备用通道：在 `dap_core.c` 新增 CMSIS-DAP v2 规范预留的 Vendor Command（`0x80~0x9F`）映射到同一控制接口，确保 `MI_00` 切到 WinUSB (OpenOCD) 时仍可控。
- **防呆与保护**：
  - 上电默认 `EXT`（外部引入），ADC 测得目标电压处于 `1.1V ~ 3.6V` 后才拉高 `SN74AXC` 的 `OE`，防止目标未上电时 IO 倒灌。
  - 切换内部输出前先关 LDO 测外部引脚电压；若检测到 `> 0.3V` 外部电源存在，默认拒绝开启内部输出并上报冲突错误码。

---

## 3. FTDI-JTAG 直接跑 SWD 模式评估

- **当前固件已原生支持（无需改固件代码）**：
  - `ftdi_mpsse.c` 的 `0x80` (`set_gpio`) 已真实按 `dir & 2` 切换 `TDI` 为 `DIR_OUT` 或 `DIR_IN (IN_FLOATING)` 浮空输入；
  - 纯读字节 `0x28` 走 `spi1_dma_burst(..., sck_only=1)`，只切 `SCK` 为 AF_PP，不改写 `TDI` 的输入模式；
  - 纯读位 `0x2A/0x2E` 在 `TDI` 为 `IN_FLOATING` 时不驱动引脚电平；写字节/写位 `0x19/0x1B` 完整支持。
- **硬件接线**：在 JTAG 口按 OpenOCD `swd-resistor-hack`（`TCK -> SWCLK`，`TDI --[330~470Ω]--> SWDIO <-- TDO`）接线，或启用扩展 MPSSE GPIO (`ADBUS4..7` / `ACBUS0..7`) 做外部三态缓冲器 `SWDIO_OE` 即可直接跑 OpenOCD `ftdi` SWD。
- **定位建议**：日常 SWD 仍优先走独立的 **CMSIS-DAP v2 (`MI_02/MI_04`)**（2 MB/s 吞吐且与 Vivado 驱动零冲突）；FTDI-SWD 作为兼容模式保留。

---

## 4. 其他高价值硬件与协议扩展清单

- [ ] **UART DTR/RTS 物理引出 + Break 信号**：在 `cdc_uart` 响应 `FTDI_SIO_MODEM_CTRL` 与 `SET_DATA` Break 位，UART1 引出 DTR/RTS 兼容 ESP32/STM32/CH32 一键下载与 Linux `SysRq`。
- [ ] **MPSSE 兼容 USB-SPI / USB-I2C**：核对 `ftdi_mpsse.c` 的 SPI Mode 0/2/3、MSB/LSB 与开漏指令 `0x9E` (`SET_DRIVE_ONLY_ZERO`)，直接兼容 `flashrom` / `pyftdi`。
- [ ] **硬件可靠性细节**：36~48 MHz 出口串 `22~33 Ω` 源端阻尼、USBHS/排针加低结电容 ESD、可选限流开关 (`SY6280`) 提供受控 3.3V/5V 目标供电、RGB LED 区分通信状态与 VREF 冲突红灯告警。

---

## 5. 上位机 `XLinkStudio` 演进路线

- [x] **V1.7.0 ~ V1.7.1（已落地并实机验证）**：
  - **JTAG 扫描链一键器件识别**（D2XX MPSSE + `0xAA` 同步握手 + `0x81` ADBUS 电平诊断，支持多探头下拉切换与一键全扫，自动解析 32-bit IDCODE / BYPASS、内置 Xilinx/ARM/Altera/Lattice/Gowin/STM32 字典与 JEP106 厂商解码）
  - **SWD 目标一键器件识别**（原生 WinUSB CMSIS-DAP v2，支持多探头切换与全扫、动态管道发现、DPIDR / AP0 IDR / CPUID 内核解析、支持 RP2040 Multi-drop 与复位下识别 Connect Under Reset、硬件复位 `nRST`）
  - **JTAG / SWD 链路最高稳定频率一键扫频体检**
  - **Windows 接口驱动与 COM 口映射一览**（按 `VID:PID + USB 序列号 + MI_xx` 精确关联每台设备的驱动 `FTDIBUS` / `WINUSB` / `libusb0` 与对应 `COMx`，告警 `libusb-win32` 冲突）
  - **Agent CLI 扩展**：`--probe jtag|swd|all [--sn <SN>|--all] [--freq <Hz>] [--under-reset] [--json]` 与 `--drivers [--json]`
- [ ] **后续版本**：
  - VREF 三域电源控制与实时电压仪表盘（D2XX + DAP 双通道）
  - FT2232H / FT4232H 运行时模式一键切换
  - 多串口自环一键吞吐/误码产测工具
  - 固件诊断计数器（看门狗 `BKP_DR3..6`、SPI 超时计数）可视化与一键清零
