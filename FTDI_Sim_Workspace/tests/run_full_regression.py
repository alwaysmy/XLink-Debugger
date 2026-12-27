#!/usr/bin/env python3
"""
XLink Full-Coverage Regression & Stress Test Suite (CH32V30x + GD32F350)

Covers:
  T01: EEPROM 64-word CRC16, SN match, XLink Ext Info (0x80..0x87), Diag counters
  T02: MPSSE full opcode matrix (bad cmd, byte/bit RW LSB/MSB, WO/RO, TMS, CLK, GPIO)
  T03: USB MPS boundary packets (64/512/1024/2048B) + Latency Timer auto-flush
  T04: Purge TX/RX + ResetDevice + BitMode toggle recovery stress (20 cycles)
  T05: Real FPGA JTAG IDCODE + BYPASS PRBS bit-exact sweep (1..30 MHz) + 30MHz BER stress
  T06: Sustained MPSSE throughput & data-integrity stress (0x19 TX-only + 0x39 loopback RW)
  T07: CMSIS-DAP v2 SWD stress (CPUID/DBG_ID, repeated Flash readback CRC, session cycling)
  T08: Concurrent JTAG + CMSIS-DAP v2 SWD dual-interface stress
"""

import argparse
import ctypes
import hashlib
import random
import subprocess
import sys
import threading
import time

FT_OK = 0
ftd2xx = ctypes.WinDLL("ftd2xx.dll")


def ftdi_crc16(words):
    crc = 0xAAAA
    for w in words:
        crc ^= (w & 0xFFFF)
        crc = ((crc << 1) | (crc >> 15)) & 0xFFFF
    return crc


class FtdiSession:
    def __init__(self, sn: str, timeout_ms: int = 2000):
        self.sn = sn
        self.h = ctypes.c_void_p()
        rc = ftd2xx.FT_OpenEx(sn.encode("ascii"), 1, ctypes.byref(self.h))
        if rc != FT_OK:
            raise RuntimeError(f"FT_OpenEx({sn}) failed: rc={rc}")
        self.timeout_ms = timeout_ms
        self.init_mpsse()

    def _chk(self, rc: int, op: str):
        if rc != FT_OK:
            raise RuntimeError(f"{op} failed: rc={rc}")

    def init_mpsse(self, latency_ms: int = 2):
        self._chk(ftd2xx.FT_SetTimeouts(self.h, self.timeout_ms, self.timeout_ms), "FT_SetTimeouts")
        self._chk(ftd2xx.FT_ResetDevice(self.h), "FT_ResetDevice")
        self._chk(ftd2xx.FT_SetLatencyTimer(self.h, ctypes.c_ubyte(latency_ms)), "FT_SetLatencyTimer")
        self._chk(ftd2xx.FT_SetBitMode(self.h, ctypes.c_ubyte(0x00), ctypes.c_ubyte(0x00)), "FT_SetBitMode(reset)")
        self._chk(ftd2xx.FT_SetBitMode(self.h, ctypes.c_ubyte(0x00), ctypes.c_ubyte(0x02)), "FT_SetBitMode(MPSSE)")
        self._chk(ftd2xx.FT_Purge(self.h, ctypes.c_uint32(3)), "FT_Purge")

    def lock_tap_tlr(self):
        """Force TMS=1 and clock 6 cycles to lock any attached JTAG target in Test-Logic-Reset."""
        self.write(bytes([0x80, 0x08, 0x0B, 0x4B, 0x05, 0x7F]))

    def write(self, data: bytes):
        w = ctypes.c_uint32(0)
        rc = ftd2xx.FT_Write(self.h, data, len(data), ctypes.byref(w))
        if rc != FT_OK or w.value != len(data):
            raise RuntimeError(f"FT_Write failed: rc={rc}, written={w.value}/{len(data)}")

    def read(self, n: int) -> bytes:
        buf = ctypes.create_string_buffer(n)
        r = ctypes.c_uint32(0)
        rc = ftd2xx.FT_Read(self.h, buf, n, ctypes.byref(r))
        if rc != FT_OK:
            raise RuntimeError(f"FT_Read failed: rc={rc}")
        return buf.raw[: r.value]

    def read_exact(self, n: int) -> bytes:
        data = self.read(n)
        if len(data) != n:
            raise AssertionError(f"Short read: expected {n}B, got {len(data)}B ({data[:16].hex()})")
        return data

    def xfer(self, tx: bytes, expect_rx: int) -> bytes:
        self.write(tx)
        return self.read_exact(expect_rx) if expect_rx > 0 else b""

    def read_ee(self, addr: int) -> int:
        val = ctypes.c_ushort(0)
        rc = ftd2xx.FT_ReadEE(self.h, ctypes.c_uint32(addr), ctypes.byref(val))
        if rc != FT_OK:
            raise RuntimeError(f"FT_ReadEE(0x{addr:X}) failed: rc={rc}")
        return val.value

    def set_tck_mhz(self, mhz: float):
        # 60MHz / ((1 + div) * 2) = 30MHz / (1 + div)
        div = max(0, int(round(30.0 / mhz)) - 1)
        self.write(bytes([0x8A, 0x86, div & 0xFF, (div >> 8) & 0xFF]))
        return 30.0 / (1 + div)

    def close(self):
        if self.h:
            ftd2xx.FT_Close(self.h)
            self.h = ctypes.c_void_p()


def t01_eeprom_and_ext_info(ft: FtdiSession):
    words = [ft.read_ee(i) for i in range(64)]
    calc_crc = ftdi_crc16(words[:63])
    assert calc_crc == words[63], f"EEPROM CRC mismatch: calc=0x{calc_crc:04X} stored=0x{words[63]:04X}"
    ee_sn = "".join(chr(w & 0xFF) for w in words[30:36])
    assert ft.sn.startswith(ee_sn), f"EEPROM SN {ee_sn!r} != USB SN {ft.sn!r}"

    # Extended XLink info words 0x5A00..0x5A07 (16 bytes)
    ext = bytearray()
    for w_idx in range(0x5A00, 0x5A08):
        v = ft.read_ee(w_idx)
        ext.append(v & 0xFF)
        ext.append((v >> 8) & 0xFF)
    assert ext[0] == 0xAC and ext[1] == 0xF0 and ext[15] == 0x55, f"Ext info magic invalid: {ext.hex()}"
    app_ver = f"{ext[2]}.{ext[3]}.{ext[4]}"
    bl_ver = f"{ext[5]}.{ext[6]}.{ext[7]}"
    speed = "HS(512B)" if ext[14] == 1 else "FS(64B)"
    wdg_cnt = ft.read_ee(0x5A10)
    spi_tmo = ft.read_ee(0x5A14)
    assert spi_tmo == 0, f"SPI timeout counter non-zero: {spi_tmo}"
    return f"CRC=0x{calc_crc:04X} SN={ee_sn} App=v{app_ver} BL=v{bl_ver} USB={speed} WDG={wdg_cnt} SPI_TMO={spi_tmo}"


def t02_mpsse_opcode_matrix(ft: FtdiSession):
    # Bad command sync
    for bad in (0xAA, 0xAB, 0x00):
        resp = ft.xfer(bytes([bad, 0x87]), 2)
        assert resp == bytes([0xFA, bad]), f"Bad cmd 0x{bad:02X} got {resp.hex()}"

    # Lock any attached JTAG target in Test-Logic-Reset (TMS=1) before loopback tests
    ft.write(bytes([0x8A, 0x86, 0x04, 0x00, 0x80, 0x08, 0x0B, 0x4B, 0x05, 0x7F, 0x84]))
    rng = random.Random(20261227)

    # Byte RW: 0x31(MSB -/+), 0x34(MSB +/-), 0x39(LSB -/+), 0x3C(LSB +/-)
    for op in (0x31, 0x34, 0x39, 0x3C):
        for length in (1, 7, 63, 64, 510, 512, 1024, 4096):
            payload = bytes(rng.getrandbits(8) for _ in range(length))
            n = length - 1
            cmd = bytes([op, n & 0xFF, (n >> 8) & 0xFF]) + payload + bytes([0x87])
            got = ft.xfer(cmd, length)
            assert got == payload, f"Op 0x{op:02X} len={length} loopback mismatch"

    # Bit RW: 0x33(MSB), 0x36(MSB), 0x3B(LSB), 0x3E(LSB) for 1..8 bits
    for op in (0x33, 0x36, 0x3B, 0x3E):
        for nbits in range(1, 9):
            val = 0xA5
            got = ft.xfer(bytes([op, nbits - 1, val, 0x87]), 1)[0]
            if op in (0x33, 0x36):  # MSB first: shifted into low nbits
                expect = (val >> (8 - nbits)) & ((1 << nbits) - 1)
                actual = got & ((1 << nbits) - 1)
            else:  # LSB first: shifted into high nbits
                expect = val & ((1 << nbits) - 1)
                actual = got >> (8 - nbits)
            assert actual == expect, f"Bit op 0x{op:02X} nbits={nbits}: got 0x{got:02X} (actual=0x{actual:X} expect=0x{expect:X})"

    # Write-only / Read-only / Clock-only / TMS (keep TMS=1 so attached FPGA stays in TLR)
    ft.write(bytes([0x10, 0x01, 0x00, 0xAA, 0x55, 0x11, 0x01, 0x00, 0x55, 0xAA,
                    0x18, 0x01, 0x00, 0x12, 0x34, 0x19, 0x01, 0x00, 0x56, 0x78]))
    ro = ft.xfer(bytes([0x20, 0x01, 0x00, 0x24, 0x01, 0x00, 0x28, 0x01, 0x00, 0x2C, 0x01, 0x00, 0x87]), 8)
    assert len(ro) == 8
    ft.write(bytes([0x8E, 0x07, 0x8F, 0x01, 0x00, 0x4B, 0x05, 0x7F]))
    r6b = ft.xfer(bytes([0x6B, 0x03, 0x7F, 0x87]), 1)
    assert len(r6b) == 1

    # GPIO shadow 0x80-0x83 + Vivado compat mask
    ft.write(bytes([0x85]))  # loopback off
    r = ft.xfer(bytes([0x80, 0x08, 0x0B, 0x81, 0x87]), 1)[0]
    assert (r & 0xF0) == 0xD0, f"ADBUS default mask expected 0xD0, got 0x{r:02X}"
    r = ft.xfer(bytes([0x80, 0x58, 0xFB, 0x81, 0x87]), 1)[0]
    assert (r & 0xF0) == 0x50, f"ADBUS out shadow expected 0x50, got 0x{r:02X}"
    r = ft.xfer(bytes([0x80, 0x08, 0x0B, 0x81, 0x87]), 1)[0]
    assert (r & 0xF0) == 0xD0
    assert ft.xfer(bytes([0x83, 0x87]), 1)[0] == 0xFF
    assert ft.xfer(bytes([0x82, 0xA5, 0xFF, 0x83, 0x87]), 1)[0] == 0xA5
    assert ft.xfer(bytes([0x82, 0x00, 0x00, 0x83, 0x87]), 1)[0] == 0xFF
    return "32 byte-RW + 32 bit-RW + WO/RO/TMS/CLK/GPIO all PASS"


def t03_usb_boundary_and_latency(ft: FtdiSession):
    for total in (64, 512, 1024, 2048):
        pkt = bytes([0x85] * (total - 2) + [0xAA, 0x87])
        resp = ft.xfer(pkt, 2)
        assert resp == b"\xFA\xAA", f"Exact {total}B boundary failed: {resp.hex()}"

    # Latency timer auto-flush without 0x87
    assert ftd2xx.FT_SetLatencyTimer(ft.h, ctypes.c_ubyte(8)) == FT_OK
    t0 = time.perf_counter()
    ft.write(bytes([0xAA]))  # no 0x87!
    resp = ft.read_exact(2)
    dt_ms = (time.perf_counter() - t0) * 1000.0
    assert resp == b"\xFA\xAA", f"Latency flush bad resp: {resp.hex()}"
    assert dt_ms < 200.0, f"Latency flush too slow: {dt_ms:.1f}ms"
    assert ftd2xx.FT_SetLatencyTimer(ft.h, ctypes.c_ubyte(2)) == FT_OK
    return f"64/512/1024/2048B boundaries OK, 8ms auto-flush={dt_ms:.1f}ms"


def t04_purge_reset_recovery(ft: FtdiSession):
    for i in range(20):
        # Push a partial/unread response, then purge TX+RX
        ft.write(bytes([0x84, 0x39, 0x0F, 0x00] + [0xA5] * 16 + [0x87]))
        assert ftd2xx.FT_Purge(ft.h, ctypes.c_uint32(3)) == FT_OK
        if i % 5 == 4:
            ft.init_mpsse()
        else:
            ft.write(bytes([0x85]))
        # Immediate sync check
        marker = 0xA0 + (i % 10)
        resp = ft.xfer(bytes([marker, 0x87]), 2)
        assert resp == bytes([0xFA, marker]), f"Cycle {i} post-purge sync failed: got {resp.hex()}"
    return "20x mid-stream Purge/Reset/BitMode recovery cycles PASS"


def jtag_read_idcodes(ft: FtdiSession, max_taps: int = 4):
    # TLR -> RTI -> Select-DR -> Capture-DR -> Shift-DR
    cmd = bytes([0x80, 0x08, 0x0B, 0x4B, 0x05, 0x7F, 0x4B, 0x03, 0x02,
                 0x39, (max_taps * 4 - 1) & 0xFF, 0x00] + [0x00] * (max_taps * 4) +
                [0x4B, 0x05, 0x7F, 0x87])
    raw = ft.xfer(cmd, max_taps * 4)
    ids = []
    for i in range(0, len(raw), 4):
        val = int.from_bytes(raw[i:i + 4], "little")
        if val in (0x00000000, 0xFFFFFFFF):
            break
        ids.append(val)
    return ids


def jtag_bypass_prbs(ft: FtdiSession, n_taps: int, n_bytes: int, seed: int = 12345):
    rng = random.Random(seed)
    tx = bytes(rng.getrandbits(8) for _ in range(n_bytes))
    # 1. TLR -> Shift-IR (5 TMS bits: 0,1,1,0,0 -> 0x06)
    # 2. Shift 32 bits of 1s into IR (all TAPs -> BYPASS)
    # 3. Final IR bit=1 + Exit1-IR, Update-IR, Select-DR, Capture-DR, Shift-DR (5 TMS bits: 1,1,1,0,0 -> 0x07, TDI=1 -> 0x87)
    # 4. Shift n_bytes + 1 trailing byte through DR via 0x39
    # 5. Return to TLR
    total = n_bytes + 1
    cmd = bytearray([
        0x80, 0x08, 0x0B,
        0x4B, 0x05, 0x7F,
        0x4B, 0x04, 0x06,
        0x19, 0x03, 0x00, 0xFF, 0xFF, 0xFF, 0xFF,
        0x4B, 0x04, 0x87,
        0x39, (total - 1) & 0xFF, ((total - 1) >> 8) & 0xFF,
    ])
    cmd.extend(tx)
    cmd.append(0x00)
    cmd.extend([0x4B, 0x05, 0x7F, 0x87])
    rx = ft.xfer(bytes(cmd), total)

    # Compare bit-by-bit shifted by n_taps bits (LSB-first)
    tx_int = int.from_bytes(tx, "little")
    rx_int = int.from_bytes(rx, "little")
    mask = (1 << (n_bytes * 8)) - 1
    shifted_rx = (rx_int >> n_taps) & mask
    if shifted_rx != tx_int:
        diff = shifted_rx ^ tx_int
        bit_errs = diff.bit_count()
        raise AssertionError(f"BYPASS PRBS mismatch: {bit_errs}/{n_bytes*8} bit errors (n_taps={n_taps})")


def t05_jtag_real_target_sweep(ft: FtdiSession, ber_kb: int = 32):
    ft.write(bytes([0x85]))  # loopback OFF
    ft.lock_tap_tlr()
    ft.set_tck_mhz(6.0)
    base_ids = jtag_read_idcodes(ft)
    if len(base_ids) < 1:
        raise AssertionError("No JTAG TAP detected at 6 MHz")
    n_taps = len(base_ids)

    # Distinct FTDI divisors: div=29,9,4,2,1,0 -> 1,3,6,10,15,30 MHz requested
    freqs = [1, 3, 6, 10, 15, 30]
    passed_freqs = []
    try:
        for f in freqs:
            ft.set_tck_mhz(f)
            ids = jtag_read_idcodes(ft)
            if ids != base_ids:
                raise AssertionError(f"IDCODE mismatch at req={f} MHz: got {[hex(x) for x in ids]} != {[hex(x) for x in base_ids]}")
            jtag_bypass_prbs(ft, n_taps, 512, seed=100 + f)
            passed_freqs.append(f)

        # 30 MHz requested sustained IDCODE (200x) + real HW-SPI BYPASS PRBS BER & throughput
        ft.set_tck_mhz(30.0)
        for i in range(200):
            ids = jtag_read_idcodes(ft)
            if ids != base_ids:
                raise AssertionError(f"req=30 MHz IDCODE iter {i} mismatch: {[hex(x) for x in ids]}")
        chunks = max(1, ber_kb // 4)
        t_ber = time.perf_counter()
        for c in range(chunks):
            jtag_bypass_prbs(ft, n_taps, 4096, seed=9000 + c)
        dt_ber = time.perf_counter() - t_ber
        ber_kibs = (chunks * 4096) / 1024.0 / dt_ber
    finally:
        ft.lock_tap_tlr()

    total_bits = chunks * 4096 * 8
    id_str = ",".join(f"0x{x:08X}" for x in base_ids)
    return f"TAPs=[{id_str}] sweep {passed_freqs[0]}..{passed_freqs[-1]}MHz(req) OK + 200x IDCODE + 0/{total_bits} bit errs @ req=30MHz ({ber_kibs:.1f} KiB/s HW-BYPASS)"


def t06_mpsse_throughput_stress(ft: FtdiSession, stress_kb: int = 512):
    ft.lock_tap_tlr()  # Keep attached target safely in TLR while loopback toggles TCK/TDI
    ft.set_tck_mhz(30.0)
    ft.write(bytes([0x84]))  # internal SW loopback ON (tests USB+MPSSE path, bypasses HW SPI)
    chunk = 4096
    n_chunks = max(1, stress_kb * 1024 // chunk)
    rng = random.Random(42)
    pattern = bytes(rng.getrandbits(8) for _ in range(chunk))

    try:
        # 1. 0x19 TX-only sustained throughput
        tx_cmd = bytes([0x19, (chunk - 1) & 0xFF, ((chunk - 1) >> 8) & 0xFF]) + pattern
        t0 = time.perf_counter()
        for _ in range(n_chunks):
            ft.write(tx_cmd)
        if ft.xfer(bytes([0xAA, 0x87]), 2) != b"\xFA\xAA":
            raise AssertionError("0x19 post-stress 0xAA sync failed")
        t_tx = time.perf_counter() - t0
        tx_kibs = (n_chunks * chunk) / 1024.0 / t_tx
        tx_mbps = (n_chunks * chunk * 8) / 1e6 / t_tx

        # 2. 0x39 Loopback RW sustained integrity & throughput
        rw_cmd = bytes([0x39, (chunk - 1) & 0xFF, ((chunk - 1) >> 8) & 0xFF]) + pattern + bytes([0x87])
        t0 = time.perf_counter()
        for i in range(n_chunks):
            got = ft.xfer(rw_cmd, chunk)
            if got != pattern:
                diffs = [(k, hex(pattern[k]), hex(got[k])) for k in range(chunk) if pattern[k] != got[k]]
                raise AssertionError(f"0x39 stress chunk {i} mismatch ({len(diffs)}B, first4={diffs[:4]})")
        t_rw = time.perf_counter() - t0
        rw_kibs = (n_chunks * chunk) / 1024.0 / t_rw
        rw_mbps = (n_chunks * chunk * 8) / 1e6 / t_rw
    finally:
        ft.write(bytes([0x85]))
        ft.lock_tap_tlr()

    spi_tmo = ft.read_ee(0x5A14)
    if spi_tmo != 0:
        raise AssertionError(f"Post-stress SPI_TMO={spi_tmo}")
    return f"{stress_kb}KB(SW-loopback): 0x19 TX={tx_kibs:.1f} KiB/s ({tx_mbps:.2f} Mbps), 0x39 RW={rw_kibs:.1f} KiB/s ({rw_mbps:.2f} Mbps), 0 err"


def t07_swd_dap_stress(dap_uid: str, cycles: int = 5):
    from pyocd.core.helpers import ConnectHelper

    ref_hash = None
    cpuid = 0
    for c in range(cycles):
        with ConnectHelper.session_with_chosen_probe(
            unique_id=dap_uid,
            options={"target_override": "cortex_m", "frequency": 4000000, "connect_mode": "attach"},
        ) as session:
            target = session.target
            cpuid = target.read32(0xE000ED00)
            if (cpuid >> 24) != 0x41:
                raise AssertionError(f"Unexpected CPUID=0x{cpuid:08X}")
            for _ in range(4):
                blob = bytes(target.read_memory_block8(0x08000000, 4096))
                if len(blob) != 4096:
                    raise AssertionError(f"SWD short Flash read: {len(blob)}B")
                h = hashlib.sha256(blob).hexdigest()
                if ref_hash is None:
                    ref_hash = h
                elif h != ref_hash:
                    raise AssertionError(f"SWD Flash readback mismatch on cycle {c}")
    return f"UID={dap_uid} CPUID=0x{cpuid:08X} {cycles}x session + {cycles*4}x4KB Flash SHA256={ref_hash[:12]} PASS"


def t08_concurrent_jtag_swd(ft: FtdiSession, dap_uid: str, duration_s: float = 10.0):
    from pyocd.core.helpers import ConnectHelper

    ft.write(bytes([0x85]))
    ft.lock_tap_tlr()
    ft.set_tck_mhz(30.0)
    base_ids = jtag_read_idcodes(ft)
    if len(base_ids) < 1:
        raise AssertionError("No JTAG TAP detected before concurrent test")
    n_taps = len(base_ids)

    stop_evt = threading.Event()
    errors = []
    stats = {"jtag_ops": 0, "swd_ops": 0}

    def jtag_worker():
        try:
            seed = 777
            while not stop_evt.is_set():
                ids = jtag_read_idcodes(ft)
                if ids != base_ids:
                    raise AssertionError(f"Concurrent JTAG IDCODE mismatch: {ids}")
                jtag_bypass_prbs(ft, n_taps, 1024, seed=seed)
                seed += 1
                stats["jtag_ops"] += 1
        except Exception as e:
            errors.append(f"JTAG: {e}")
            stop_evt.set()
        finally:
            try:
                ft.lock_tap_tlr()
            except Exception:
                pass

    def swd_worker():
        try:
            with ConnectHelper.session_with_chosen_probe(
                unique_id=dap_uid,
                options={"target_override": "cortex_m", "frequency": 4000000, "connect_mode": "attach"},
            ) as session:
                target = session.target
                ref = target.read32(0xE000ED00)
                ref_flash = hashlib.sha256(bytes(target.read_memory_block8(0x08000000, 1024))).hexdigest()
                while not stop_evt.is_set():
                    v = target.read32(0xE000ED00)
                    if v != ref:
                        raise AssertionError(f"Concurrent SWD CPUID mismatch: 0x{v:08X} != 0x{ref:08X}")
                    blob = bytes(target.read_memory_block8(0x08000000, 1024))
                    if len(blob) != 1024 or hashlib.sha256(blob).hexdigest() != ref_flash:
                        raise AssertionError("Concurrent SWD 1KB Flash readback mismatch")
                    stats["swd_ops"] += 1
        except Exception as e:
            errors.append(f"SWD: {e}")
            stop_evt.set()

    t1 = threading.Thread(target=jtag_worker)
    t2 = threading.Thread(target=swd_worker)
    t1.start()
    t2.start()
    time.sleep(duration_s)
    stop_evt.set()
    t1.join(timeout=15)
    t2.join(timeout=15)
    if t1.is_alive() or t2.is_alive():
        raise AssertionError(f"Concurrent worker hung (jtag_alive={t1.is_alive()}, swd_alive={t2.is_alive()})")
    if errors:
        raise AssertionError(f"Concurrent errors: {errors}")
    if stats["jtag_ops"] <= 0 or stats["swd_ops"] <= 0:
        raise AssertionError(f"Starvation detected: {stats}")
    return f"{duration_s:.0f}s concurrent: JTAG={stats['jtag_ops']} ops (IDCODE+1KB BYPASS@req=30MHz), SWD={stats['swd_ops']} ops (verified), 0 err"


def main():
    ap = argparse.ArgumentParser(description="XLink Full-Coverage Regression & Stress Suite")
    ap.add_argument("--sn", required=True, help="FTDI Channel A serial number (e.g. 71CCCBA, 1549C1A, 19E80DA)")
    ap.add_argument("--dap-uid", default=None, help="Optional CMSIS-DAP v2 Unique ID (e.g. GD71CCCBW, XL1549C1W)")
    ap.add_argument("--stress-kb", type=int, default=512, help="Sustained loopback/TX stress size in KB (default 512)")
    ap.add_argument("--ber-kb", type=int, default=32, help="Real FPGA 30MHz BYPASS PRBS BER test size in KB (default 32)")
    ap.add_argument("--concurrent-sec", type=float, default=10.0, help="Concurrent JTAG+SWD duration in seconds")
    args = ap.parse_args()

    print(f"=== XLink Full Regression Suite | FTDI={args.sn} | DAP={args.dap_uid or 'N/A'} ===")
    ft = FtdiSession(args.sn)
    tests = [
        ("T01_eeprom_ext_diag", lambda: t01_eeprom_and_ext_info(ft)),
        ("T02_mpsse_opcodes", lambda: t02_mpsse_opcode_matrix(ft)),
        ("T03_usb_boundary_lat", lambda: t03_usb_boundary_and_latency(ft)),
        ("T04_purge_reset_20x", lambda: t04_purge_reset_recovery(ft)),
        ("T05_jtag_sweep_ber", lambda: t05_jtag_real_target_sweep(ft, ber_kb=args.ber_kb)),
        ("T06_mpsse_stress", lambda: t06_mpsse_throughput_stress(ft, stress_kb=args.stress_kb)),
    ]
    if args.dap_uid:
        tests.append(("T07_swd_dap_stress", lambda: t07_swd_dap_stress(args.dap_uid, cycles=5)))
        tests.append(("T08_concurrent_stress", lambda: t08_concurrent_jtag_swd(ft, args.dap_uid, duration_s=args.concurrent_sec)))

    failed = 0
    t_all = time.perf_counter()
    try:
        for name, fn in tests:
            t0 = time.perf_counter()
            try:
                info = fn()
                dt = time.perf_counter() - t0
                print(f"[PASS] {name:<22} ({dt:5.2f}s) | {info}")
            except Exception as e:
                dt = time.perf_counter() - t0
                print(f"[FAIL] {name:<22} ({dt:5.2f}s) | {e}")
                failed += 1
    finally:
        ft.close()

    total_dt = time.perf_counter() - t_all
    print(f"=== SUMMARY: {len(tests) - failed}/{len(tests)} PASS in {total_dt:.2f}s ===")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
