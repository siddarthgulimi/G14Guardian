"""
sensors.py - temperatures, fans, GPU mode and battery for the Zephyrus G14.

Reads the ASUS firmware through the ATKACPI device, the same read-only way
G-Helper does (DSTS "get device status" calls only - nothing is ever written).
Needs the "ASUS System Control Interface" driver, which G-Helper also uses.
"""

from __future__ import annotations

import ctypes
import struct
import sys
from dataclasses import dataclass

import psutil

IS_WINDOWS = sys.platform == "win32"

CONTROL_CODE = 0x0022240C
DSTS = 0x53545344
TEMP_CPU = 0x00120094
TEMP_GPU = 0x00120097
FAN_CPU = 0x00110013
FAN_GPU = 0x00110014
GPU_ECO = 0x00090020
GPU_MUX = 0x00090016
FAIL = -(2 ** 31)


@dataclass
class SensorReading:
    cpu_temp: int = -1      # deg C, -1 = not available
    gpu_temp: int = -1      # deg C, -1 = asleep / not available
    cpu_fan: int = -1       # rpm (approximate, firmware reports hundreds)
    gpu_fan: int = -1
    gpu_mode: str = "?"     # Eco / Standard / Ultimate
    battery: int = -1       # percent
    plugged: bool = True
    available: bool = False  # ASUS firmware reachable


class AsusSensors:
    def __init__(self):
        self.handle = None
        if not IS_WINDOWS:
            return
        from ctypes import wintypes
        self._k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        self._k32.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p,
                                          wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
        self._k32.CreateFileW.restype = wintypes.HANDLE
        self._k32.DeviceIoControl.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD,
                                              ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
        self._k32.DeviceIoControl.restype = wintypes.BOOL
        self._k32.CloseHandle.argtypes = [wintypes.HANDLE]
        self._dword = wintypes.DWORD
        try:
            h = self._k32.CreateFileW(r"\\.\ATKACPI", 0xC0000000, 3, None, 3, 0x80, None)
            if h and h != ctypes.c_void_p(-1).value:
                self.handle = h
        except Exception:
            self.handle = None

    @property
    def available(self) -> bool:
        return self.handle is not None

    def get(self, device_id: int) -> int:
        if self.handle is None:
            return FAIL
        inbuf = ctypes.create_string_buffer(struct.pack("<IIII", DSTS, 8, device_id, 0), 16)
        outbuf = ctypes.create_string_buffer(16)
        ret = self._dword(0)
        try:
            if not self._k32.DeviceIoControl(self.handle, CONTROL_CODE, inbuf, 16, outbuf, 16, ctypes.byref(ret), None):
                return FAIL
        except Exception:
            return FAIL
        return struct.unpack_from("<i", outbuf.raw, 0)[0] - 65536

    def read(self) -> SensorReading:
        r = SensorReading(available=self.available)
        if self.available:
            t = self.get(TEMP_CPU)
            r.cpu_temp = t if 0 < t < 120 else -1
            t = self.get(TEMP_GPU)
            r.gpu_temp = t if 0 < t < 120 else -1
            r.cpu_fan = fan_rpm(self.get(FAN_CPU))
            r.gpu_fan = fan_rpm(self.get(FAN_GPU))
            r.gpu_mode = gpu_mode(self.get(GPU_ECO), self.get(GPU_MUX))
        try:
            b = psutil.sensors_battery()
            if b is not None:
                r.battery = int(round(b.percent))
                r.plugged = bool(b.power_plugged)
        except Exception:
            pass
        return r

    def close(self) -> None:
        if self.handle is not None:
            self._k32.CloseHandle(self.handle)
            self.handle = None


def fan_rpm(raw: int) -> int:
    if raw == FAIL or raw < 0 or raw > 150:
        return -1
    return raw * 100


def gpu_mode(eco: int, mux: int) -> str:
    if eco == 1:
        return "Eco"
    if mux == 0:
        return "Ultimate"
    if mux == 1 or eco == 0:
        return "Standard"
    return "?"


_shared = None


def shared() -> AsusSensors:
    global _shared
    if _shared is None:
        _shared = AsusSensors()
    return _shared
