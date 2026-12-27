#ifndef _FTDI_USB_PORT_H_
#define _FTDI_USB_PORT_H_

#include "main.h"
#include "flash.h"
#include "iap.h"

/* CH32V30x USBHS 端点与缓冲配置 */
#define FTDI_EXTRA_IN_EP                0x85
#define FTDI_EXTRA_OUT_EP               0x05
#define FTDI_JTAG_IN_BUF_SIZE           1024

/* 平台能力宏 */
#define FTDI_USB_SINGLE_PORT_FIFO_GUARD 0
#define FTDI_HAS_BKP_DIAG               1
#define FTDI_HAS_USBHS_REG_SNAP         1
#define FTDI_HAS_DAP_WINUSB_NOTIFY      0

/* 直接写 PFIC->IRER/IENR 屏蔽 USBHS 中断，避免 NVIC_DisableIRQ 内置 fence.i 冲刷 I-Cache */
static inline void usbhs_irq_mask_fast(void)
{
    PFIC->IRER[(uint32_t)USBHS_IRQn >> 5] = (1U << ((uint32_t)USBHS_IRQn & 0x1FU));
    __asm volatile ("" ::: "memory");
}

static inline void usbhs_irq_unmask_fast(void)
{
    __asm volatile ("" ::: "memory");
    PFIC->IENR[(uint32_t)USBHS_IRQn >> 5] = (1U << ((uint32_t)USBHS_IRQn & 0x1FU));
}

static inline void ftdi_usb_irq_lock(void)
{
    usbhs_irq_mask_fast();
}

static inline void ftdi_usb_irq_unlock(void)
{
    usbhs_irq_unmask_fast();
}

static inline void ftdi_port_read_uid(uint32_t uid[3])
{
    /* CH32V30x 96-bit 硬件唯一 ID (0x1FFFF7E8..0x1FFFF7F0) */
    uid[0] = *(volatile uint32_t *)0x1FFFF7E8U;
    uid[1] = *(volatile uint32_t *)0x1FFFF7ECU;
    uid[2] = *(volatile uint32_t *)0x1FFFF7F0U;
}

static inline void ftdi_port_init_bkp(void)
{
    /* 预先使能 PWR/BKP 时钟，确保 EP0 扩展诊断读取 BKP_DR3..DR6 时无需在 ISR 中改写 RCC */
    RCC_APB1PeriphClockCmd(RCC_APB1Periph_PWR | RCC_APB1Periph_BKP, ENABLE);
}

static inline void ftdi_port_set_bl_flag(uint16_t magic)
{
    RCC_APB1PeriphClockCmd(RCC_APB1Periph_PWR | RCC_APB1Periph_BKP, ENABLE);
    PWR_BackupAccessCmd(ENABLE);
    BKP_WriteBackupRegister(BKP_DR1, magic);
}

static inline uint16_t ftdi_port_read_bkp_diag(uint8_t idx)
{
    switch (idx) {
        case 0U: return BKP_ReadBackupRegister(BKP_DR3);
        case 1U: return BKP_ReadBackupRegister(BKP_DR4);
        case 2U: return BKP_ReadBackupRegister(BKP_DR5);
        case 3U: return BKP_ReadBackupRegister(BKP_DR6);
        default: return 0U;
    }
}

static inline void ftdi_port_clear_bkp_diag(void)
{
    RCC_APB1PeriphClockCmd(RCC_APB1Periph_PWR | RCC_APB1Periph_BKP, ENABLE);
    PWR_BackupAccessCmd(ENABLE);
    BKP_WriteBackupRegister(BKP_DR3, 0U);
    BKP_WriteBackupRegister(BKP_DR4, 0U);
    BKP_WriteBackupRegister(BKP_DR5, 0U);
    BKP_WriteBackupRegister(BKP_DR6, 0U);
}

#endif /* _FTDI_USB_PORT_H_ */
