#ifndef _FTDI_USB_PORT_H_
#define _FTDI_USB_PORT_H_

#include "main.h"

/* GD32F350G8 仅有 EP0~EP3: MI_00 JTAG 占 0x81/0x02, MI_01 哑巴占位 0x83/0x04, MI_02 WinUSB 占 0x01/0x82 */
#define FTDI_EXTRA_IN_EP                0x82
#define FTDI_EXTRA_OUT_EP               0x01
#define FTDI_JTAG_IN_BUF_SIZE           256

/* 平台能力宏 */
#define FTDI_USB_SINGLE_PORT_FIFO_GUARD 1
#define FTDI_HAS_BKP_DIAG               0
#define FTDI_HAS_USBHS_REG_SNAP         0
#define FTDI_HAS_DAP_WINUSB_NOTIFY      1

static inline void ftdi_usb_irq_lock(void)
{
    NVIC_DisableIRQ(USB_IRQ_NUM);
}

static inline void ftdi_usb_irq_unlock(void)
{
    NVIC_EnableIRQ(USB_IRQ_NUM);
}

static inline void ftdi_port_read_uid(uint32_t uid[3])
{
    /* GD32F350 96-bit 硬件唯一 ID (0x1FFFF7AC..0x1FFFF7B4) */
    uid[0] = *(volatile uint32_t *)0x1FFFF7ACU;
    uid[1] = *(volatile uint32_t *)0x1FFFF7B0U;
    uid[2] = *(volatile uint32_t *)0x1FFFF7B4U;
}

static inline void ftdi_port_init_bkp(void)
{
}

static inline void ftdi_port_set_bl_flag(uint16_t magic)
{
    extern void gd32_bkp_write(uint8_t idx, uint16_t val);
    gd32_bkp_write(0U, magic);
}

static inline uint16_t ftdi_port_read_bkp_diag(uint8_t idx)
{
    (void)idx;
    return 0U;
}

static inline void ftdi_port_clear_bkp_diag(void)
{
}

#endif /* _FTDI_USB_PORT_H_ */
