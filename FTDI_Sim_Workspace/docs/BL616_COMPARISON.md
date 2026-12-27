# Tang Primer 25K BL616 (`tangdbg-v1.0`) vs CH32V305 (`XLink A7`) 实测对比报告

> **测试日期**：2026-12-26  
> **测试环境**：同机 Windows + `ftd2xx.dll` (`0x00030221` / `v3.2.21.1`) + `ftdibus.sys` (`v2.12.36.20`)  
> **测试脚本**：`d:\MyProjects\1_MySpace\GW_FPGA\TangPrimer25K\compare_bl616_vs_ch32.py`（全部采用非破坏性 JTAG 操作：`TLR` / `RTI` / `IDCODE` / `IR=BYPASS` / `DR=BYPASS`）  
> **被测设备**：
> - **BL616 `tangdbg-v1.0` (`20261113`)**：Tang Primer 25K Dock 板载调试器，`SN=B4C2E0B3108BA` / `B4C2E0B3108BB`（`COM47`/`COM48`），目标芯片 `GW5A-25`（`IDCODE=0x0001281B`）。
> - **CH32V305 `XLink A7`**：自制 A7 板载仿真器，`SN=19E80DA` / `19E80DB`（`COM17`），`App V1.6.0` / `BL V2.1.1`，`SPI3 + DMA2` @ 144 MHz（`PCLK1 = HCLK`），目标芯片 `XC7A35T`（`IDCODE=0x0362D093`）。

---

## 1. 固件版本演进对比（BL616 旧版 `2023112818` vs 新版 `20261113`）

| 对比项 | 旧版 BL616（出厂 `2023112818`） | 新版 BL616 `tangdbg-v1.0`（`20261113`） |
| :--- | :--- | :--- |
| **USB 枚举 / 速度** | `HighSpeed 480M`, `0403:6010`, `bcdDev=0x0700` | `HighSpeed 480M`, `0403:6010`, `bcdDev=0x0700` |
| **描述符规范性** | `bInterval=1`、`iIf=2`、固定 SN `2023112818`、`iProd='USB Debugger'` | `bInterval=0`、`iIf=0`、MAC 派生唯一 SN `B4C2E0B3108B`、`iProd='Tang Primer 25K Debugger'` |
| **Windows `ftdibus.sys v2.12.36.20` 兼容** | **严重故障**：`FT_CreateDeviceInfoList` 与 Vivado `hw_server` 均将宿主线程卡死在内核态 `Wait / Executive`（`HasExited=True`，只能拔线释放） | **彻底修复**：D2XX 秒枚举为 `Flags=0x2 HS` / `Type=6 FT_DEVICE_2232H`，双 VCP 口 `COM47`/`COM48` 正常 |

---

## 2. 同口径性能对比（无 `FT_Purge` 竞态，fair run）

> 以下数据为使用 `0xAA + 0x87` 同步替代 `FT_Purge(h, 3)` 后的同脚本连续实测结果（原因见 §4）。

| 指标 | **BL616 `tangdbg-v1.0`** (`20261113`) | **CH32V305 `XLink A7`** (`19E80DA`) | **CH32 / BL616 倍率** |
| :--- | ---: | ---: | ---: |
| **`TX 0x19` @ 30 MHz（32 KiB 块，1 MiB）** | `1,814.9 KiB/s` (`14.87 Mbps`) | **`4,116.9 KiB/s`** (`33.73 Mbps`) | **2.27×** |
| **`TX 0x19` @ 15 MHz（32 KiB 块，1 MiB）** | `1,301.0 KiB/s` (`10.66 Mbps`) | **`2,127.2 KiB/s`** (`17.43 Mbps`) | **1.64×** |
| **`TX 0x19` @ 10 MHz（32 KiB 块，1 MiB）** | `1,016.5 KiB/s` (`8.33 Mbps`) | **`1,080.4 KiB/s`** (`8.85 Mbps`) | **1.06×** |
| **`TX 0x19` @ 6 MHz（32 KiB 块，1 MiB）** | `625.7 KiB/s` (`5.13 Mbps`) | **`1,080.3 KiB/s`** (`8.85 Mbps`) | **1.73×** |
| **`TX 0x19` @ 1 MHz（32 KiB 块，1 MiB）** | `119.7 KiB/s` (`0.98 Mbps`) | **`137.0 KiB/s`** (`1.12 Mbps`) | **1.14×** |
| **`TX 0x19` @ 30 MHz（512 B 块，1 MiB）** | `1,474.3 KiB/s` (`12.08 Mbps`) | **`3,542.5 KiB/s`** (`29.02 Mbps`) | **2.40×** |
| **`TX 0x19` @ 30 MHz（64 KiB 块，1 MiB）** | `1,816.3 KiB/s` (`14.88 Mbps`) | **`4,121.3 KiB/s`** (`33.76 Mbps`) | **2.27×** |
| **`BYPASS 0x39` @ 30 MHz（32 KiB 块，256 KiB）** | `1,315.6 KiB/s` (`10.78 Mbps`, `0/8`) | **`3,237.7 KiB/s`** (`26.52 Mbps`, `0/8`) | **2.46×** |
| **`BYPASS 0x39` @ 15 MHz（32 KiB 块，256 KiB）** | `1,042.3 KiB/s` (`8.54 Mbps`, `0/8`) | **`1,853.2 KiB/s`** (`15.18 Mbps`, `0/8`) | **1.78×** |
| **`BYPASS 0x39` @ 10 MHz（32 KiB 块，256 KiB）** | `866.6 KiB/s` (`7.10 Mbps`, `0/8`) | **`1,007.4 KiB/s`** (`8.25 Mbps`, `0/8`) | **1.16×** |
| **`BYPASS 0x39` @ 6 MHz（32 KiB 块，256 KiB）** | `563.7 KiB/s` (`4.62 Mbps`, `0/8`) | **`1,007.8 KiB/s`** (`8.26 Mbps`, `0/8`) | **1.79×** |
| **`BYPASS 0x39` @ 1 MHz（32 KiB 块，256 KiB）** | `117.1 KiB/s` (`0.96 Mbps`, `0/8`) | **`135.8 KiB/s`** (`1.11 Mbps`, `0/8`) | **1.16×** |
| **`BYPASS 0x39` @ 30 MHz（1 KiB 块，256 KiB）** | `973.8 KiB/s` (`7.98 Mbps`, `0/256`) | **`2,571.6 KiB/s`** (`21.07 Mbps`, `0/256`) | **2.64×** |
| **小包交互 `0x39+0x87`（64 B × 200）** | `192.6 KiB/s` (`0.303 ms`) | **`972.1 KiB/s`** (`0.062 ms`) | **5.05×** |
| **小包交互 `0x39+0x87`（256 B × 200）** | `590.5 KiB/s` (`0.400 ms`) | **`1,965.1 KiB/s`** (`0.125 ms`) | **3.33×** |
| **小包交互 `0x39+0x87`（512 B × 200）** | `740.9 KiB/s` (`0.658 ms`) | **`2,128.8 KiB/s`** (`0.233 ms`) | **2.87×** |
| **位级发 `0x1B` @ 30 MHz（16 KiB / 131k bits）** | `1.78 Mbps` (`73.5 ms`) | **`5.87 Mbps`** (`22.3 ms`) | **3.29×** |
| **RTT `0xAA+0x87`（100× 中位数，越小越好）** | `0.249 ms`（min `0.185` / max `0.427`） | **`0.037 ms`**（min `0.034` / max `0.072`） | **快 6.7×** |
| **RTT `IDCODE 8B` @ 15 MHz（100× 中位数）** | `0.299 ms`（min `0.269` / max `0.489`） | **`0.053 ms`**（min `0.047` / max `0.076`） | **快 5.6×** |
| **Latency Timer（无 `0x87`，`1/2/4/16 ms`）** | `1.20 / 2.19 / 4.20 / 16.20 ms` | **`1.00 / 2.00 / 4.00 / 16.00 ms`** | CH32 几乎零抖动 |

---

## 3. 协议与兼容度矩阵

| 测试项 | **BL616 `tangdbg-v1.0`** (`20261113`) | **CH32V305 `XLink A7`** (`19E80DA`) |
| :--- | :--- | :--- |
| **坏命令 `0xAA / 0xAB / 0x00`** | PASS (`faaa` / `faab` / `fa00`) | PASS |
| **精确包边界（`512 / 1024 / 2048 B`）** | PASS | PASS |
| **时钟/参数命令 `0x8E/8F/9C/9D/9E`** | **FAIL**（未实现 `0x9E`，返回 `fa 9e`） | **PASS** (`fa aa`) |
| **内部环回 `0x84/0x85`（独立绕开 `0x9E` 复测）** | **PASS**（LSB/MSB `8/512/4096 B` + `0x3B` 位级 + 无 Purge 退出均通过） | **PASS** |
| **GPIO `0x80–0x83`** | `ADBUS` `0x08→0x58` / `ACBUS` `0x00→0xa5`（无 Vivado 兼容掩码） | `ADBUS` `0xdc→0x5c` / `ACBUS` `0xff→0xa5`（含 Vivado 兼容掩码） |
| **EEPROM `FT_ReadEE[0..15]`** | 全 **`0xFFFF`**（未仿真） | **完整 FTDI EEPROM**（`0801 0403 6010 0700 ...`） |
| **3× Reset / Purge / BitMode 恢复** | PASS | PASS |
| **Channel B UART 打开 & 波特率（`115k~6M`）** | PASS（`COM48`） | PASS（`COM17`） |

---

## 4. 核查结论：为何首轮测试 `19E80DA` 看似锁死在 `8.85 Mbps`

**不是固件编译成了固定 9 MHz，而是 `FT_Purge(h, 3)` 触发了 `mpsse_reset()`。**

### 根因代码定位
1. **`App/User/usbd_ftdi/usbd_ftdi.c:783–785`**：
   ```c
   if (mask & CTRL_PEND_JTAG_PURGE_TX) {
       mpsse_reset();
   }
   ```
2. **`App/User/usbd_ftdi/ftdi_mpsse.c:524–538`**：
   `mpsse_reset()` 将 `m_ctrl` 重置为 `CTRL_DIV5`、`m_div = 0`、`adbus_val/dir = 0x0B`、`acbus_val/dir = 0xFF/0x00`，并调用 `jtag_set_delay(0)` → `req_hz = 6 MHz` → **`SPI_BaudRatePrescaler_16`** → `144 MHz / 16 = 9.0 MHz`。
3. **验证实验**（`19E80DA`、`128 KiB` `0x19`）：
   - 发送 `0x8A/0x86` 后立即调用 `FT_Purge(h, 3)`：所有挡位（`30M/15M/6M/1M/200k`）全部变为 **`118.5–118.7 ms`（`8.84–8.85 Mbps`）**。
   - 不调用 `FT_Purge(h, 3)`（改为 `0xAA+0x87` 同步）：立即恢复 **`30M→33.65 Mbps`、`15M→17.40 Mbps`、`6M→8.85 Mbps`、`1M→1.12 Mbps`**。

### 对比与改进建议（未改动源码，仅登记）
- **与 BL616 的行为差异**：在 BL616 `tangdbg-v1.0` 上，`FT_Purge(h, 3)` **不会**重置 `m_ctrl` / `m_div`（但若紧跟在 `enter_bypass` 未排空命令后执行，会导致前序 `1M/6M` `BYPASS 0x39` 大块测试出现 `8/8` 错位）。
- **建议排查点 1（`usbd_ftdi.c:784`）**：评估 `CTRL_PEND_JTAG_PURGE_TX` 是否应仅清空缓冲/挂起态，而**保留** `m_ctrl`、`m_div` 与 GPIO 方向/电平（与真 FT2232H 行为对齐）。
- **建议排查点 2（`ftdi_mpsse.c:598–613`）**：当前 `spi1_update_prescaler()` 的阈值会让实际 TCK **略高于** 请求频率（如 `req=6M/10M → 9 MHz`、`req=15M → 18 MHz`、`req=30M → 36 MHz`、`req=1M → 1.125 MHz`），若需严格 `<= req_hz` 钳位（面向长杜邦线/慢目标芯片），可按需收紧比较阈值。

---

## 5. `FT_Purge` 修复验收与速度回归（`19E80DA`，2026-12-26）

修复 `usbd_ftdi.c`（拆分 `mpsse_purge_tx()` + `jtag_out_purge_gen` 代数计数 + `PURGE_RX` 原子保护 + `RESET_SIO` 安全复位 + `USBD_EVENT_CLR_HALT`）后复测结果：

### 5.1 `FT_Purge` 专项验收（7/7 PASS）

| 用例 | 实测结果 | 结论 |
| :--- | :--- | :---: |
| **T1** `30 MHz` + 同步 → `PURGE_BOTH(3)` / `PURGE_TX(2)` / `PURGE_RX(1)` | `33.63 / 33.65 / 33.66 Mbps`（`4,105~4,109 KiB/s`） | **PASS** |
| **T2** `1 MHz` + 同步 → `PURGE_BOTH(3)` | `1.12 Mbps`（`136.9 KiB/s`） | **PASS** |
| **T3** `GPIO` (`0x58/0xFB`, `0xA5/0xFF`) → `PURGE_BOTH(3)` | `ADBUS=0x5c`、`ACBUS=0xa5` | **PASS** |
| **T4** `Loopback 0x84` → `PURGE_BOTH(3)` | `rx=11 22 33 44 55 66 77 88` | **PASS** |
| **T5** 半截指令（`0x86 0x00`）→ `PURGE_TX(2)` 恢复 | `rx=5e a5 fa aa`（解析复位、GPIO/时钟保留） | **PASS** |
| **T6** `FT_ResetDevice`（`wValue=0`）完整复位 | `ADBUS=0xdf`、`ACBUS=0xff`、`0x19=8.84 Mbps` | **PASS** |
| **T7** `PURGE_RX(1)` 清掉未读旧 IN 回包 | 丢弃旧 `fa aa`，准确读到新 `fa ab` | **PASS** |

### 5.2 速度回归对比（修复前 vs 修复后，`19E80DA`）

| 指标 | 修复前 | 修复后 | 变化 |
| :--- | ---: | ---: | :---: |
| **`TX 0x19` @ 30 MHz（32 KiB / 64 KiB）** | `4,116.9 / 4,121.3 KiB/s` | **`4,113.4 / 4,118.7 KiB/s`** | 基本一致（-0.08%） |
| **`BYPASS 0x39` @ 30 MHz（32 KiB）** | `3,237.7 KiB/s` (`0/8`) | **`3,203.3 KiB/s`** (`0/8`) | 基本一致（-1%） |
| **小包 `0x39+0x87`（64 B × 200）** | `972.1 KiB/s` (`0.062 ms`) | **`989.0 KiB/s`** (`0.062 ms`) | **+1.7%** |
| **小包 `0x39+0x87`（256 B × 200）** | `1,965.1 KiB/s` (`0.125 ms`) | **`1,969.0 KiB/s`** (`0.124 ms`) | +0.2% |
| **位级发 `0x1B` @ 30 MHz（16 KiB）** | `5.87 Mbps` | **`5.94 Mbps`** | **+1.2%** |
| **RTT `0xAA+0x87`（100× 中位数）** | `0.037 ms` | **`0.035 ms`** | **略快** |
| **RTT `IDCODE 8B` @ 15 MHz（100× 中位数）** | `0.053 ms` | **`0.051 ms`** | **略快** |

---

## 6. `Gowin Programmer V1.9.11.03 Education` 实机全功能对比（`GW5A-25A`）

> 测试比特流：官方例程 `examples/pmod_led/pmod_led.fs.7z` 解压得到的 `pmod_led.fs`（`5,958,557 B`，`UserCode=0x00004346`，`LoadingRate=2.500MHz`，`SecurityBit: ON`）。全程走官方 **`FT2XX` / `FTDIBUS`**，免换驱动。

| 测试项（`--cable-index 4`） | **BL616 `tangdbg-v1.0`**<br>(`loc:2233137`) | **CH32V307 `1549C1A`**<br>(`loc:140081`) | 备注 |
| :--- | :---: | :---: | :--- |
| **`--scan`（2.5 MHz）** | `0.17 s` | `0.20 s` | 均 PASS（`0x0001281B`） |
| **`--run 0` Read Codes（15 MHz）** | `0.14~0.16 s` | **`0.14 s`** | 均 PASS（`0x00004346 / 0x70026020`） |
| **`--run 51` exFlash Detect ID（15 MHz）** | `0.57 s` | **`0.53 s`** | 均 PASS（`0x0B4017`） |
| **`--run 2` SRAM Program（15 MHz）** | `2.55 s` | **`2.31 s`** | **CH32 快 9.4%**，PASS |
| **`--run 2` SRAM Program（传 `--freq 30MHz`）** | — | `2.49 s` | **`programmer_cli` 自动钳位到 `15MHz`**，PASS |
| **`--run 4` SRAM Program & Verify（15 MHz）** | 写入 PASS / `Verify Failed` | — | 因 `pmod_led.fs` 开启 `SecurityBit: ON`（读回全 0） |
| **`--run 54` exFlash 擦写校验（15 MHz）** | `13.42 s` | **`12.09 s`** | **CH32 快 9.9%**，PASS（`0x000000..0x0B5300`） |
| **`--run 54` exFlash 擦写校验（传 `--freq 30MHz`）** | — | **`12.05 s`** | 内部仍按 `15MHz` 档执行，PASS |
| **`--run 54` exFlash 擦写校验（2.5 MHz）** | **`17.60 s`** | `18.85 s` | 均 PASS |
| **`--run 1` Reprogram + 等 4s + `--run 0`** | **`0x00004346 / 0x70026020`** | **`0x00004346 / 0x70026020`** | 均 PASS（外部 Flash 2.5 MHz 加载需 ~2.5~3 s） |

> **关于 `30 MHz` 编程**：`Gowin Programmer V1.9.11.03 Education` 命令行与内部配置对 `USB Debugger A` / `GW5A-25A` 仅开放最高 `15MHz`（传入 `--freq 30MHz` 会显示 `Target Cable ... @30MHz` 但在 `SRAM Program` 中自动输出 `Frequency Updated: "15MHz"`）。而在 `CH32V307` 上请求 `15 MHz` 时实际硬件 `SPI1` 运行于 `18 MHz`（`144 MHz / 8`），`15 MHz` 全套 `SRAM` + `exFlash` 擦写校验 + `Reprogram` 启动全部稳定通过。

