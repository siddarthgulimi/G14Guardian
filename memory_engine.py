"""
memory_engine.py - the brain of G14 Memory Guard Pro.

* Reads RAM, commit charge, cache and pagefile numbers straight from Windows
  (GetPerformanceInfo, NtQuerySystemInformation).
* Lists processes by Private Working Set (the same number Task Manager shows)
  with one cheap system call per poll, and works out per-process CPU % from it.
* Trims working sets (EmptyWorkingSet), flushes the standby list
  (NtSetSystemInformation), lowers CPU/IO priority, closes runaway apps safely.
* Detects full-screen games and focused creative/dev apps.
* Runs the 3-tier watchdog on a background thread.

Everything Windows-specific sits behind IS_WINDOWS so the logic can also be
imported (and tested) on other systems, where it falls back to psutil.
"""

from __future__ import annotations

import collections
import ctypes
import json
import logging
import os
import queue
import sys
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, Dict, List, Optional

import psutil

import sensors

IS_WINDOWS = sys.platform == "win32"
APP_NAME = "G14MemoryGuard"
APP_TITLE = "G14 Memory Guard Pro"
DATA_DIR = Path(os.environ.get("LOCALAPPDATA") or Path.home() / ".local" / "share") / APP_NAME
CONFIG_PATH = DATA_DIR / "config.json"
MB = 1024 * 1024
GB = 1024 * MB

log = logging.getLogger("g14guard")


# =============================================================================
# Configuration
# =============================================================================

WHITELIST_ALWAYS = "always"        # never trimmed, never deprioritised, never closed
WHITELIST_TRIM_ONLY = "foreground" # protected while in front; in the background it may only be trimmed

DEFAULT_CONFIG: Dict = {
    "poll_seconds": 2,
    # Tier thresholds (percent)
    "tier1_ram": 75,
    "tier1_commit": 80,
    "tier2_ram": 85,
    "tier3_ram": 92,
    "tier3_commit": 92,
    # What each tier is allowed to do
    "tier1_enabled": True,
    "tier2_enabled": True,
    "tier2_flush_standby": True,
    "tier2_lower_priority": True,
    "tier3_alerts": True,
    "game_protection": True,
    # Tuning
    "heavy_process_mb": 500,        # Tier 2 lowers priority of background apps above this
    "trim_min_mb": 150,             # don't bother trimming apps smaller than this
    "trim_cooldown_s": 180,         # don't trim the same app again within this time
    "standby_flush_cooldown_s": 300,
    "alert_cooldown_s": 300,
    # Heat: a small toast if the CPU or GPU sits at its limit (at most once per cooldown)
    "heat_alerts": True,
    "cpu_hot": 95,
    "gpu_hot": 87,
    "heat_seconds": 60,
    "heat_cooldown_s": 1800,
    "theme": "dark",
    "run_on_startup": False,
    "whitelist": {
        "explorer.exe": WHITELIST_ALWAYS,
        "dwm.exe": WHITELIST_ALWAYS,
        "ghelper.exe": WHITELIST_ALWAYS,
        "csrss.exe": WHITELIST_ALWAYS,
        "svchost.exe": WHITELIST_ALWAYS,
        "code.exe": WHITELIST_ALWAYS,
        "brave.exe": WHITELIST_TRIM_ONLY,
    },
    # Apps that count as "focused creative/dev work": while one is in front,
    # Tier 1 and 2 pause exactly like they do for a full-screen game.
    "focus_apps": [
        "adobe premiere pro.exe", "afterfx.exe", "photoshop.exe", "fl64.exe", "fl.exe",
        "resolve.exe", "blender.exe", "obs64.exe", "code.exe", "devenv.exe", "idea64.exe",
        "pycharm64.exe", "unity.exe", "unrealeditor.exe",
    ],
}

# Never touched by any automatic or manual action. Not editable: these are Windows
# itself, drivers, security software, and anti-cheat (touching anti-cheat processes
# can get a game account flagged).
PROTECTED = {
    "system", "system idle process", "idle", "registry", "memory compression", "secure system",
    "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe", "lsass.exe", "lsaiso.exe",
    "svchost.exe", "dwm.exe", "fontdrvhost.exe", "sihost.exe", "ctfmon.exe", "conhost.exe",
    "audiodg.exe", "taskmgr.exe", "searchhost.exe", "startmenuexperiencehost.exe", "shellexperiencehost.exe",
    "msmpeng.exe", "nissrv.exe", "mssense.exe", "securityhealthservice.exe", "securityhealthsystray.exe",
    "smartscreen.exe", "wudfhost.exe", "dashost.exe", "spoolsv.exe",
    "nvcontainer.exe", "nvdisplay.container.exe", "atiesrxx.exe", "atieclxx.exe", "amdrsserv.exe",
    "asusoptimization.exe", "atkexcomsvc.exe", "asussystemanalysis.exe",
    "easyanticheat.exe", "easyanticheat_eos.exe", "eac_launcher.exe", "beservice.exe", "beservice_x64.exe",
    "vgc.exe", "vgtray.exe", "vgk.sys", "faceit.exe", "faceitclient.exe", "faceitservice.exe",
    "gameguard.des", "xigncode.exe", "mhyprot.sys", "nprotect.exe", "ace-tray.exe", "sguard64.exe",
}


# One-click presets for the quick panel (G-Helper style mode tiles)
MODES: Dict[str, Dict] = {
    "relaxed": {"tier1_ram": 85, "tier1_commit": 88, "tier2_ram": 90, "tier3_ram": 95, "tier3_commit": 95,
                "trim_min_mb": 300, "trim_cooldown_s": 600},
    "balanced": {"tier1_ram": 75, "tier1_commit": 80, "tier2_ram": 85, "tier3_ram": 92, "tier3_commit": 92,
                 "trim_min_mb": 150, "trim_cooldown_s": 180},
    "aggressive": {"tier1_ram": 65, "tier1_commit": 72, "tier2_ram": 78, "tier3_ram": 88, "tier3_commit": 90,
                   "trim_min_mb": 80, "trim_cooldown_s": 90},
}
MODE_INFO = {
    "relaxed": ("Relaxed", "Steps in only when RAM is really tight"),
    "balanced": ("Balanced", "Recommended for 16 GB"),
    "aggressive": ("Aggressive", "Keeps RAM low; trims more often"),
}


class Config:
    """config.json with defaults, thread-safe access and atomic saves."""

    def __init__(self, path: Path = CONFIG_PATH):
        self.path = path
        self._lock = threading.RLock()
        self.data: Dict = json.loads(json.dumps(DEFAULT_CONFIG))
        self.load()

    def load(self) -> None:
        with self._lock:
            try:
                if self.path.exists():
                    saved = json.loads(self.path.read_text(encoding="utf-8"))
                    for k, v in saved.items():
                        if k in DEFAULT_CONFIG:
                            self.data[k] = v
                    self.data["whitelist"] = {k.lower(): v for k, v in self.data.get("whitelist", {}).items()
                                              if v in (WHITELIST_ALWAYS, WHITELIST_TRIM_ONLY)}
                    self.data["focus_apps"] = [s.lower() for s in self.data.get("focus_apps", [])]
            except Exception:
                log.exception("config.json unreadable, using defaults")
            self.save()

    def save(self) -> None:
        with self._lock:
            try:
                self.path.parent.mkdir(parents=True, exist_ok=True)
                tmp = self.path.with_suffix(".tmp")
                tmp.write_text(json.dumps(self.data, indent=2), encoding="utf-8")
                os.replace(tmp, self.path)
            except Exception:
                log.exception("could not save config.json")

    def get(self, key: str):
        with self._lock:
            return self.data.get(key, DEFAULT_CONFIG.get(key))

    def set(self, key: str, value) -> None:
        with self._lock:
            self.data[key] = value
            self.save()

    def set_many(self, values: Dict) -> None:
        with self._lock:
            self.data.update(values)
            self.save()

    def current_mode(self) -> str:
        with self._lock:
            for name, preset in MODES.items():
                if all(self.data.get(k) == v for k, v in preset.items()):
                    return name
            return "custom"

    def apply_mode(self, name: str) -> None:
        if name in MODES:
            self.set_many(MODES[name])

    def whitelist_mode(self, name: str) -> Optional[str]:
        with self._lock:
            return self.data["whitelist"].get(name.lower())

    def set_whitelist(self, name: str, mode: Optional[str]) -> None:
        with self._lock:
            name = name.lower().strip()
            if not name:
                return
            if mode in (WHITELIST_ALWAYS, WHITELIST_TRIM_ONLY):
                self.data["whitelist"][name] = mode
            else:
                self.data["whitelist"].pop(name, None)
            self.save()


# =============================================================================
# Windows API layer
# =============================================================================

PROCESS_TERMINATE = 0x0001
PROCESS_SET_QUOTA = 0x0100
PROCESS_SET_INFORMATION = 0x0200
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
STATUS_INFO_LENGTH_MISMATCH = 0xC0000004
SYSTEM_PROCESS_INFORMATION_CLASS = 5
SYSTEM_PAGEFILE_INFORMATION_CLASS = 18
SYSTEM_MEMORY_LIST_INFORMATION_CLASS = 80
MEMORY_PURGE_STANDBY_LIST = 4
WM_CLOSE = 0x0010
WS_CAPTION = 0x00C00000
GWL_STYLE = -16
MONITOR_DEFAULTTONEAREST = 2

if IS_WINDOWS:
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    psapi = ctypes.WinDLL("psapi", use_last_error=True)
    ntdll = ctypes.WinDLL("ntdll")
    user32 = ctypes.WinDLL("user32", use_last_error=True)
    shell32 = ctypes.WinDLL("shell32")
    advapi32 = ctypes.WinDLL("advapi32", use_last_error=True)

    class PERFORMANCE_INFORMATION(ctypes.Structure):
        _fields_ = [
            ("cb", ctypes.c_uint32),
            ("CommitTotal", ctypes.c_size_t), ("CommitLimit", ctypes.c_size_t), ("CommitPeak", ctypes.c_size_t),
            ("PhysicalTotal", ctypes.c_size_t), ("PhysicalAvailable", ctypes.c_size_t), ("SystemCache", ctypes.c_size_t),
            ("KernelTotal", ctypes.c_size_t), ("KernelPaged", ctypes.c_size_t), ("KernelNonpaged", ctypes.c_size_t),
            ("PageSize", ctypes.c_size_t),
            ("HandleCount", ctypes.c_uint32), ("ProcessCount", ctypes.c_uint32), ("ThreadCount", ctypes.c_uint32),
        ]

    class UNICODE_STRING(ctypes.Structure):
        _fields_ = [("Length", ctypes.c_uint16), ("MaximumLength", ctypes.c_uint16), ("Buffer", ctypes.c_void_p)]

    class SYSTEM_PROCESS_INFORMATION(ctypes.Structure):
        _fields_ = [
            ("NextEntryOffset", ctypes.c_uint32), ("NumberOfThreads", ctypes.c_uint32),
            ("WorkingSetPrivateSize", ctypes.c_longlong),
            ("HardFaultCount", ctypes.c_uint32), ("NumberOfThreadsHighWatermark", ctypes.c_uint32),
            ("CycleTime", ctypes.c_ulonglong), ("CreateTime", ctypes.c_longlong),
            ("UserTime", ctypes.c_longlong), ("KernelTime", ctypes.c_longlong),
            ("ImageName", UNICODE_STRING), ("BasePriority", ctypes.c_int32),
            ("UniqueProcessId", ctypes.c_void_p), ("InheritedFromUniqueProcessId", ctypes.c_void_p),
            ("HandleCount", ctypes.c_uint32), ("SessionId", ctypes.c_uint32), ("UniqueProcessKey", ctypes.c_size_t),
            ("PeakVirtualSize", ctypes.c_size_t), ("VirtualSize", ctypes.c_size_t), ("PageFaultCount", ctypes.c_uint32),
            ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
            ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
            ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
            ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t),
            ("PrivatePageCount", ctypes.c_size_t),
        ]

    class SYSTEM_PAGEFILE_INFORMATION(ctypes.Structure):
        _fields_ = [("NextEntryOffset", ctypes.c_uint32), ("TotalSize", ctypes.c_uint32),
                    ("TotalInUse", ctypes.c_uint32), ("PeakUsage", ctypes.c_uint32), ("PageFileName", UNICODE_STRING)]

    class SYSTEM_MEMORY_LIST_INFORMATION(ctypes.Structure):
        _fields_ = [("ZeroPageCount", ctypes.c_size_t), ("FreePageCount", ctypes.c_size_t),
                    ("ModifiedPageCount", ctypes.c_size_t), ("ModifiedNoWritePageCount", ctypes.c_size_t),
                    ("BadPageCount", ctypes.c_size_t), ("PageCountByPriority", ctypes.c_size_t * 8),
                    ("RepurposedPagesByPriority", ctypes.c_size_t * 8), ("ModifiedPageCountPageFile", ctypes.c_size_t)]

    class LUID(ctypes.Structure):
        _fields_ = [("LowPart", wintypes.DWORD), ("HighPart", wintypes.LONG)]

    class LUID_AND_ATTRIBUTES(ctypes.Structure):
        _fields_ = [("Luid", LUID), ("Attributes", wintypes.DWORD)]

    class TOKEN_PRIVILEGES(ctypes.Structure):
        _fields_ = [("PrivilegeCount", wintypes.DWORD), ("Privileges", LUID_AND_ATTRIBUTES * 1)]

    class MONITORINFO(ctypes.Structure):
        _fields_ = [("cbSize", wintypes.DWORD), ("rcMonitor", wintypes.RECT), ("rcWork", wintypes.RECT), ("dwFlags", wintypes.DWORD)]

    ntdll.NtQuerySystemInformation.argtypes = [wintypes.ULONG, ctypes.c_void_p, wintypes.ULONG, ctypes.POINTER(wintypes.ULONG)]
    ntdll.NtQuerySystemInformation.restype = ctypes.c_ulong
    ntdll.NtSetSystemInformation.argtypes = [wintypes.ULONG, ctypes.c_void_p, wintypes.ULONG]
    ntdll.NtSetSystemInformation.restype = ctypes.c_ulong
    kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel32.K32EmptyWorkingSet.argtypes = [wintypes.HANDLE]
    kernel32.K32EmptyWorkingSet.restype = wintypes.BOOL
    kernel32.K32GetPerformanceInfo.argtypes = [ctypes.POINTER(PERFORMANCE_INFORMATION), wintypes.DWORD]
    kernel32.K32GetPerformanceInfo.restype = wintypes.BOOL
    kernel32.GetCurrentProcess.restype = wintypes.HANDLE
    advapi32.OpenProcessToken.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.POINTER(wintypes.HANDLE)]
    advapi32.LookupPrivilegeValueW.argtypes = [wintypes.LPCWSTR, wintypes.LPCWSTR, ctypes.POINTER(LUID)]
    advapi32.AdjustTokenPrivileges.argtypes = [wintypes.HANDLE, wintypes.BOOL, ctypes.POINTER(TOKEN_PRIVILEGES),
                                               wintypes.DWORD, ctypes.c_void_p, ctypes.c_void_p]
    user32.GetForegroundWindow.restype = wintypes.HWND
    user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
    user32.GetWindowRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
    user32.MonitorFromWindow.argtypes = [wintypes.HWND, wintypes.DWORD]
    user32.MonitorFromWindow.restype = wintypes.HANDLE
    user32.GetMonitorInfoW.argtypes = [wintypes.HANDLE, ctypes.POINTER(MONITORINFO)]
    user32.GetShellWindow.restype = wintypes.HWND
    user32.GetDesktopWindow.restype = wintypes.HWND
    user32.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
    user32.GetWindowLongW.argtypes = [wintypes.HWND, ctypes.c_int]
    user32.GetWindowLongW.restype = wintypes.LONG
    user32.IsWindowVisible.argtypes = [wintypes.HWND]
    user32.PostMessageW.argtypes = [wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM]
    WNDENUMPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    user32.EnumWindows.argtypes = [WNDENUMPROC, wintypes.LPARAM]
    shell32.SHQueryUserNotificationState.argtypes = [ctypes.POINTER(ctypes.c_int)]


def is_admin() -> bool:
    if not IS_WINDOWS:
        return hasattr(os, "geteuid") and os.geteuid() == 0
    try:
        return bool(shell32.IsUserAnAdmin())
    except Exception:
        return False


@dataclass
class MemoryLists:
    """How physical RAM is split right now (like Task Manager's memory composition bar)."""
    exact: bool = False     # True = read from Windows' memory lists (admin); False = estimate
    total: int = 0
    in_use: int = 0         # used by apps, drivers and Windows
    modified: int = 0       # changed data waiting to be written to disk/pagefile, then it becomes cache/free
    standby: int = 0        # cache: old data kept in case it's needed again; instantly reusable
    free: int = 0           # completely empty

    @property
    def cached(self) -> int:
        return self.standby + self.modified

    @property
    def available(self) -> int:
        return self.standby + self.free

    def as_dict(self) -> Dict[str, int]:
        return {"in_use": self.in_use, "modified": self.modified, "standby": self.standby, "free": self.free}


_list_privilege: Optional[bool] = None


def read_memory_lists(total: int = 0, available: int = 0, system_cache: int = 0) -> MemoryLists:
    """Exact numbers need administrator rights; otherwise a close estimate from GetPerformanceInfo."""
    global _list_privilege
    ml = MemoryLists(total=total)
    if IS_WINDOWS:
        if _list_privilege is None:
            _list_privilege = _enable_privilege("SeProfileSingleProcessPrivilege")
        if _list_privilege:
            info = SYSTEM_MEMORY_LIST_INFORMATION()
            ret = wintypes.ULONG(0)
            if ntdll.NtQuerySystemInformation(SYSTEM_MEMORY_LIST_INFORMATION_CLASS, ctypes.byref(info),
                                              ctypes.sizeof(info), ctypes.byref(ret)) == 0:
                page = 4096
                ml.exact = True
                ml.free = (info.ZeroPageCount + info.FreePageCount) * page
                ml.modified = (info.ModifiedPageCount + info.ModifiedNoWritePageCount) * page
                ml.standby = sum(info.PageCountByPriority) * page
        if not total:
            pi = PERFORMANCE_INFORMATION()
            pi.cb = ctypes.sizeof(pi)
            if kernel32.K32GetPerformanceInfo(ctypes.byref(pi), pi.cb):
                total, available, system_cache = (pi.PhysicalTotal * pi.PageSize, pi.PhysicalAvailable * pi.PageSize,
                                                  pi.SystemCache * pi.PageSize)
    if not total:
        vm = psutil.virtual_memory()
        total, available = vm.total, vm.available
        system_cache = getattr(vm, "cached", 0) or 0
    ml.total = total
    if not ml.exact:
        ml.standby = min(system_cache, available)
        ml.free = max(0, available - ml.standby)
        ml.modified = 0
    ml.in_use = max(0, total - ml.free - ml.standby - ml.modified)
    return ml


@dataclass
class Metrics:
    time: float = 0.0
    ram_total: int = 0
    ram_used: int = 0
    ram_available: int = 0
    ram_percent: float = 0.0
    cached: int = 0
    commit_used: int = 0
    commit_limit: int = 0
    commit_percent: float = 0.0
    pagefile_total: int = 0
    pagefile_used: int = 0
    pagefile_percent: float = 0.0
    cpu_percent: float = 0.0
    # From the ASUS firmware (sensors.py)
    cpu_temp: int = -1
    gpu_temp: int = -1
    cpu_fan: int = -1
    gpu_fan: int = -1
    gpu_mode: str = "?"
    battery: int = -1
    plugged: bool = True
    sensors_ok: bool = False
    lists: "MemoryLists" = field(default_factory=lambda: MemoryLists())


@dataclass
class ProcInfo:
    pid: int
    ppid: int
    name: str
    private_ws: int          # Private Working Set (bytes) - Task Manager's "Memory" column
    working_set: int
    private_bytes: int       # commit charged to the process
    cpu_time: int            # 100 ns units (user + kernel)
    create_time: int         # FILETIME
    session_id: int
    cpu_percent: float = 0.0


def read_metrics() -> Metrics:
    m = Metrics(time=time.time())
    if IS_WINDOWS:
        pi = PERFORMANCE_INFORMATION()
        pi.cb = ctypes.sizeof(pi)
        if kernel32.K32GetPerformanceInfo(ctypes.byref(pi), pi.cb):
            ps = pi.PageSize
            m.ram_total = pi.PhysicalTotal * ps
            m.ram_available = pi.PhysicalAvailable * ps
            m.ram_used = m.ram_total - m.ram_available
            m.cached = pi.SystemCache * ps
            m.commit_used = pi.CommitTotal * ps
            m.commit_limit = pi.CommitLimit * ps
        total, used = _pagefile_usage()
        m.pagefile_total, m.pagefile_used = total, used
    if m.ram_total == 0:   # fallback (non-Windows or API failure)
        vm = psutil.virtual_memory()
        sw = psutil.swap_memory()
        m.ram_total, m.ram_available = vm.total, vm.available
        m.ram_used = vm.total - vm.available
        m.cached = getattr(vm, "cached", 0) or 0
        m.commit_used = m.ram_used + sw.used
        m.commit_limit = vm.total + sw.total
        if not m.pagefile_total:
            m.pagefile_total, m.pagefile_used = sw.total, sw.used
    m.lists = read_memory_lists(m.ram_total, m.ram_available, m.cached)
    if m.lists.exact:
        m.cached = m.lists.cached
    m.ram_percent = 100.0 * m.ram_used / m.ram_total if m.ram_total else 0.0
    m.commit_percent = 100.0 * m.commit_used / m.commit_limit if m.commit_limit else 0.0
    m.pagefile_percent = 100.0 * m.pagefile_used / m.pagefile_total if m.pagefile_total else 0.0
    m.cpu_percent = psutil.cpu_percent(interval=None)
    try:
        r = sensors.shared().read()
        m.cpu_temp, m.gpu_temp, m.cpu_fan, m.gpu_fan = r.cpu_temp, r.gpu_temp, r.cpu_fan, r.gpu_fan
        m.gpu_mode, m.battery, m.plugged, m.sensors_ok = r.gpu_mode, r.battery, r.plugged, r.available
    except Exception:
        log.exception("sensor read failed")
    return m


def _pagefile_usage():
    try:
        buf = ctypes.create_string_buffer(4096)
        ret = wintypes.ULONG(0)
        if ntdll.NtQuerySystemInformation(SYSTEM_PAGEFILE_INFORMATION_CLASS, buf, len(buf), ctypes.byref(ret)) != 0:
            raise OSError("NtQuerySystemInformation(pagefile) failed")
        page = 4096
        total = used = 0
        offset = 0
        base = ctypes.addressof(buf)
        while True:
            info = SYSTEM_PAGEFILE_INFORMATION.from_address(base + offset)
            if info.TotalSize == 0 and offset == 0:
                break
            total += info.TotalSize * page
            used += info.TotalInUse * page
            if info.NextEntryOffset == 0:
                break
            offset += info.NextEntryOffset
        return total, used
    except Exception:
        sw = psutil.swap_memory()
        return sw.total, sw.used


_spi_buffer_size = 512 * 1024


def list_processes() -> List[ProcInfo]:
    """All processes, with Private Working Set, in one system call on Windows."""
    if not IS_WINDOWS:
        return _list_processes_psutil()
    global _spi_buffer_size
    for _ in range(6):
        buf = ctypes.create_string_buffer(_spi_buffer_size)
        ret = wintypes.ULONG(0)
        status = ntdll.NtQuerySystemInformation(SYSTEM_PROCESS_INFORMATION_CLASS, buf, _spi_buffer_size, ctypes.byref(ret))
        if status == STATUS_INFO_LENGTH_MISMATCH:
            _spi_buffer_size = max(_spi_buffer_size * 2, ret.value + 64 * 1024)
            continue
        if status != 0:
            log.warning("NtQuerySystemInformation returned 0x%08X, using psutil", status)
            return _list_processes_psutil()
        return parse_process_buffer(buf)
    return _list_processes_psutil()


def parse_process_buffer(buf) -> List[ProcInfo]:
    out: List[ProcInfo] = []
    base = ctypes.addressof(buf)
    offset = 0
    while True:
        spi = SYSTEM_PROCESS_INFORMATION.from_address(base + offset)
        pid = spi.UniqueProcessId or 0
        if spi.ImageName.Buffer and spi.ImageName.Length:
            name = ctypes.string_at(spi.ImageName.Buffer, spi.ImageName.Length).decode("utf-16-le", "replace")
        else:
            name = "System Idle Process" if pid == 0 else "System"
        out.append(ProcInfo(
            pid=pid, ppid=spi.InheritedFromUniqueProcessId or 0, name=name,
            private_ws=max(0, spi.WorkingSetPrivateSize), working_set=spi.WorkingSetSize,
            private_bytes=spi.PagefileUsage, cpu_time=spi.UserTime + spi.KernelTime,
            create_time=spi.CreateTime, session_id=spi.SessionId))
        if spi.NextEntryOffset == 0:
            break
        offset += spi.NextEntryOffset
    return out


def _list_processes_psutil() -> List[ProcInfo]:
    out = []
    for p in psutil.process_iter(["pid", "ppid", "name", "memory_info", "cpu_times", "create_time"]):
        try:
            mi = p.info["memory_info"]
            ct = p.info["cpu_times"]
            if mi is None or ct is None:
                continue
            out.append(ProcInfo(pid=p.info["pid"], ppid=p.info["ppid"] or 0, name=p.info["name"] or "?",
                                private_ws=mi.rss, working_set=mi.rss, private_bytes=getattr(mi, "private", mi.rss),
                                cpu_time=int((ct.user + ct.system) * 1e7),
                                create_time=int((p.info["create_time"] or 0) * 1e7), session_id=1))
        except (psutil.Error, KeyError):
            continue
    return out


def trim_working_set(pid: int) -> bool:
    """EmptyWorkingSet: moves the app's idle pages out of RAM. It keeps running normally."""
    if not IS_WINDOWS:
        return False
    h = kernel32.OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
    if not h:
        return False
    try:
        return bool(kernel32.K32EmptyWorkingSet(h))
    finally:
        kernel32.CloseHandle(h)


def _enable_privilege(name: str) -> bool:
    TOKEN_ADJUST_PRIVILEGES, TOKEN_QUERY, SE_PRIVILEGE_ENABLED = 0x20, 0x8, 0x2
    token = wintypes.HANDLE()
    if not advapi32.OpenProcessToken(kernel32.GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, ctypes.byref(token)):
        return False
    try:
        luid = LUID()
        if not advapi32.LookupPrivilegeValueW(None, name, ctypes.byref(luid)):
            return False
        tp = TOKEN_PRIVILEGES(1, (LUID_AND_ATTRIBUTES * 1)(LUID_AND_ATTRIBUTES(luid, SE_PRIVILEGE_ENABLED)))
        if not advapi32.AdjustTokenPrivileges(token, False, ctypes.byref(tp), 0, None, None):
            return False
        return ctypes.get_last_error() == 0   # ERROR_NOT_ALL_ASSIGNED = not admin
    finally:
        kernel32.CloseHandle(token)


def flush_standby_list() -> bool:
    """Empties the standby (cached) list. Needs administrator rights."""
    if not IS_WINDOWS:
        return False
    if not _enable_privilege("SeProfileSingleProcessPrivilege"):
        log.info("standby flush skipped: not running as administrator")
        return False
    cmd = ctypes.c_int(MEMORY_PURGE_STANDBY_LIST)
    status = ntdll.NtSetSystemInformation(SYSTEM_MEMORY_LIST_INFORMATION_CLASS, ctypes.byref(cmd), ctypes.sizeof(cmd))
    if status != 0:
        log.warning("standby flush failed: NTSTATUS 0x%08X", status)
    return status == 0


def close_windows_of(pid: int) -> int:
    """Politely asks every top-level window of a process to close (like clicking X). Returns how many."""
    if not IS_WINDOWS:
        return 0
    found = []

    def cb(hwnd, _):
        p = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(p))
        if p.value == pid and user32.IsWindowVisible(hwnd):
            found.append(hwnd)
        return True

    user32.EnumWindows(WNDENUMPROC(cb), 0)
    for hwnd in found:
        user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
    return len(found)


@dataclass
class Foreground:
    pid: int = 0
    name: str = ""
    fullscreen: bool = False
    quns_state: int = 5
    focus_app: bool = False

    @property
    def protect(self) -> bool:
        return self.fullscreen or self.focus_app


def foreground_state(focus_apps: List[str]) -> Foreground:
    fg = Foreground()
    if not IS_WINDOWS:
        return fg
    try:
        state = ctypes.c_int(5)
        if shell32.SHQueryUserNotificationState(ctypes.byref(state)) == 0:
            fg.quns_state = state.value
        hwnd = user32.GetForegroundWindow()
        if hwnd:
            pid = wintypes.DWORD()
            user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
            fg.pid = pid.value
            try:
                fg.name = psutil.Process(fg.pid).name()
            except psutil.Error:
                fg.name = ""
            fg.fullscreen = fg.quns_state in (2, 3, 4, 7) or _covers_monitor(hwnd)
            fg.focus_app = fg.name.lower() in focus_apps
    except Exception:
        log.exception("foreground detection failed")
    return fg


def _covers_monitor(hwnd) -> bool:
    if hwnd in (user32.GetShellWindow(), user32.GetDesktopWindow()):
        return False
    cls = ctypes.create_unicode_buffer(64)
    user32.GetClassNameW(hwnd, cls, 64)
    if cls.value in ("Progman", "WorkerW", "Shell_TrayWnd"):
        return False
    if user32.GetWindowLongW(hwnd, GWL_STYLE) & WS_CAPTION == WS_CAPTION:
        return False   # normal or maximised window with a title bar
    rect = wintypes.RECT()
    if not user32.GetWindowRect(hwnd, ctypes.byref(rect)):
        return False
    mi = MONITORINFO()
    mi.cbSize = ctypes.sizeof(mi)
    if not user32.GetMonitorInfoW(user32.MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ctypes.byref(mi)):
        return False
    m = mi.rcMonitor
    return rect.left <= m.left and rect.top <= m.top and rect.right >= m.right and rect.bottom >= m.bottom


def pagefile_health(commit_limit: int, ram_total: int) -> Dict:
    """Reads how the pagefile is configured. A disabled or small fixed pagefile is the
    usual cause of 'out of memory' crashes and hard stalls on 16 GB laptops."""
    result = {"mode": "unknown", "max_mb": 0, "ok": True, "advice": ""}
    if not IS_WINDOWS:
        return result
    try:
        import winreg
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management") as k:
            value, _ = winreg.QueryValueEx(k, "PagingFiles")
        entries = [v.strip() for v in (value or []) if v.strip()]
        if not entries:
            result.update(mode="disabled", ok=False,
                          advice="The pagefile is turned OFF. With 16 GB, big games plus a browser can run out of memory and stall. "
                                 "Set it to 'System managed size' (System > About > Advanced system settings > Performance > Advanced > Virtual memory).")
            return result
        system_managed, max_mb = False, 0
        for e in entries:
            parts = e.split()
            if parts[0].startswith("?:") or len(parts) == 1 or (len(parts) >= 3 and parts[1] == "0" and parts[2] == "0"):
                system_managed = True
            elif len(parts) >= 3:
                max_mb += int(parts[2])
        result["max_mb"] = max_mb
        if system_managed:
            result.update(mode="system managed", ok=True, advice="Pagefile is system managed. Good.")
        else:
            result["mode"] = "custom (%d MB max)" % max_mb
            if max_mb < 16384:
                result.update(ok=False, advice="The pagefile is capped at %d MB. Commit charge can hit the limit and freeze apps. "
                                               "Set it to 'System managed size' or at least 16384 MB maximum." % max_mb)
            else:
                result["advice"] = "Custom pagefile with a %d MB maximum. That's fine." % max_mb
    except Exception as exc:
        result["advice"] = "Couldn't read the pagefile setting (%s)." % exc
    return result


def fmt_bytes(n: float) -> str:
    n = float(n)
    if abs(n) >= GB:
        return "%.1f GB" % (n / GB)
    return "%d MB" % round(n / MB)


@dataclass
class CleanupResult:
    """What one 'Free RAM now' / 'Trim apps' / 'Flush standby' click actually did."""
    kind: str = "boost"
    started: float = 0.0
    finished: float = 0.0
    before: MemoryLists = field(default_factory=MemoryLists)
    after: MemoryLists = field(default_factory=MemoryLists)
    apps: List[tuple] = field(default_factory=list)   # (name, bytes trimmed)
    flush_tried: bool = False
    flushed: bool = False

    @property
    def trimmed(self) -> int:
        return sum(b for _, b in self.apps)

    def delta(self, key: str) -> int:
        return getattr(self.after, key) - getattr(self.before, key)

    def summary(self) -> str:
        parts = []
        if self.kind != "flush_standby":
            parts.append("trimmed %s from %d app%s" % (fmt_bytes(self.trimmed), len(self.apps), "" if len(self.apps) == 1 else "s")
                         if self.apps else "nothing big to trim")
        if self.flush_tried:
            parts.append("flushed %s of standby cache" % fmt_bytes(max(0, -self.delta("standby")))
                         if self.flushed else "standby flush needs administrator rights")
        parts.append("free RAM %s%s" % ("+" if self.delta("free") >= 0 else "-", fmt_bytes(abs(self.delta("free")))))
        name = {"boost": "Free RAM now", "trim_all": "Trim apps", "flush_standby": "Flush standby"}.get(self.kind, self.kind)
        return name + ": " + ", ".join(parts)


# =============================================================================
# Watchdog
# =============================================================================

@dataclass
class Action:
    time: float
    tier: int
    text: str


@dataclass
class EngineState:
    metrics: Metrics = field(default_factory=Metrics)
    top: List[ProcInfo] = field(default_factory=list)
    tier: int = 0
    foreground: Foreground = field(default_factory=Foreground)
    paused_until: float = 0.0
    admin: bool = False
    actions: List[Action] = field(default_factory=list)
    lowered: Dict[int, str] = field(default_factory=dict)


class MemoryGuard:
    TOP_N = 12

    def __init__(self, config: Config, blackbox=None, on_alert: Optional[Callable[[Dict], None]] = None,
                 on_heat: Optional[Callable[[str, int, int], None]] = None):
        self.config = config
        self.blackbox = blackbox
        self.on_alert = on_alert
        self.on_heat = on_heat
        self._hot_since: Dict[str, float] = {}
        self._last_heat: Dict[str, float] = {}
        self.commands: "queue.Queue[tuple]" = queue.Queue()
        self._lock = threading.Lock()
        self._state = EngineState(admin=is_admin())
        self._stop = threading.Event()
        self._thread: Optional[threading.Thread] = None
        self._prev_cpu: Dict[int, tuple] = {}
        self._last_trim: Dict[int, float] = {}
        self._lowered: Dict[int, tuple] = {}        # pid -> (create_time, old_nice, old_ionice, name)
        self._growth: Dict[int, collections.deque] = {}
        self._last_flush = 0.0
        self._last_alert = 0.0
        self._last_blackbox = 0.0
        self._actions: collections.deque = collections.deque(maxlen=60)
        self.last_cleanup: Optional["CleanupResult"] = None
        self._my_pids = {os.getpid()}
        try:
            self._my_pids.add(os.getppid())   # PyInstaller one-file bootloader
        except Exception:
            pass

    # ------------------------------------------------------------ lifecycle
    def start(self) -> None:
        psutil.cpu_percent(interval=None)
        self._thread = threading.Thread(target=self._run, name="watchdog", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop.set()
        self.commands.put(("noop",))
        if self._thread:
            self._thread.join(timeout=5)
        self.restore_all_priorities()

    def snapshot(self) -> EngineState:
        with self._lock:
            s = self._state
            return EngineState(metrics=s.metrics, top=list(s.top), tier=s.tier, foreground=s.foreground,
                               paused_until=s.paused_until, admin=s.admin, actions=list(self._actions),
                               lowered={pid: v[3] for pid, v in self._lowered.items()})

    # ------------------------------------------------------------ main loop
    def _run(self) -> None:
        next_poll = 0.0
        while not self._stop.is_set():
            timeout = max(0.0, next_poll - time.monotonic())
            try:
                cmd = self.commands.get(timeout=timeout)
                self._handle_command(cmd)
                continue
            except queue.Empty:
                pass
            next_poll = time.monotonic() + max(1, int(self.config.get("poll_seconds")))
            try:
                self.tick()
            except Exception:
                log.exception("watchdog tick failed")

    def tick(self, metrics: Optional[Metrics] = None, procs: Optional[List[ProcInfo]] = None,
             fg: Optional[Foreground] = None) -> int:
        """One watchdog pass. Arguments exist so the logic can be tested with fake data."""
        cfg = self.config
        now = time.time()
        metrics = metrics or read_metrics()
        procs = procs if procs is not None else list_processes()
        fg = fg or foreground_state(cfg.get("focus_apps"))
        self._update_cpu(procs, now)
        self._update_growth(procs, now)

        ram, commit = metrics.ram_percent, metrics.commit_percent
        t1 = ram >= cfg.get("tier1_ram") or commit >= cfg.get("tier1_commit")
        t2 = ram >= cfg.get("tier2_ram")
        t3 = ram >= cfg.get("tier3_ram") or commit >= cfg.get("tier3_commit")
        tier = 3 if t3 else 2 if t2 else 1 if t1 else 0

        with self._lock:
            paused = self._state.paused_until > now
        protect = cfg.get("game_protection") and fg.protect
        fg_tree = self._foreground_tree(fg.pid, procs)

        if not paused and not protect:
            if (t1 or t2 or t3) and cfg.get("tier1_enabled"):
                self.trim_background(procs, fg_tree, tier=1, automatic=True)
            if t2 and cfg.get("tier2_enabled"):   # standby flush and priority only help with physical RAM
                if cfg.get("tier2_flush_standby") and now - self._last_flush >= cfg.get("standby_flush_cooldown_s"):
                    self._last_flush = now
                    if flush_standby_list():
                        self._act(2, "Flushed the standby list")
                if cfg.get("tier2_lower_priority"):
                    self._lower_heavy(procs, fg_tree)
        if t3 and cfg.get("tier3_alerts") and now - self._last_alert >= cfg.get("alert_cooldown_s"):
            self._last_alert = now
            self._alert(metrics, procs, fg_tree, fg)

        self._check_heat(metrics, now)

        # Give priority back when pressure is gone, or when a lowered app comes to the front
        for pid in list(self._lowered):
            if pid in fg_tree or ram < cfg.get("tier1_ram") - 5:
                self._restore_priority(pid)

        top = sorted(procs, key=lambda p: p.private_ws, reverse=True)[: self.TOP_N]
        with self._lock:
            self._state.metrics, self._state.top, self._state.tier, self._state.foreground = metrics, top, tier, fg

        if self.blackbox is not None and now - self._last_blackbox >= 10:
            self._last_blackbox = now
            try:
                self.blackbox.record(metrics, top[:5], tier, fg)
            except Exception:
                log.exception("blackbox write failed")
        return tier

    # ------------------------------------------------------------ helpers
    def _check_heat(self, m: Metrics, now: float) -> None:
        cfg = self.config
        for key, temp, limit in (("CPU", m.cpu_temp, cfg.get("cpu_hot")), ("GPU", m.gpu_temp, cfg.get("gpu_hot"))):
            if temp >= limit > 0:
                start = self._hot_since.setdefault(key, now)
                held = now - start
                if (held >= cfg.get("heat_seconds") and cfg.get("heat_alerts")
                        and (key not in self._last_heat or now - self._last_heat[key] >= cfg.get("heat_cooldown_s"))):
                    self._last_heat[key] = now
                    self._act(0, "%s at %d°C for %d s" % (key, temp, held))
                    if self.on_heat:
                        try:
                            self.on_heat(key, temp, int(held))
                        except Exception:
                            log.exception("heat callback failed")
            else:
                self._hot_since.pop(key, None)

    def _update_cpu(self, procs: List[ProcInfo], now: float) -> None:
        ncpu = psutil.cpu_count() or 1
        seen = {}
        for p in procs:
            prev = self._prev_cpu.get(p.pid)
            if prev and prev[2] == p.create_time and now > prev[1]:
                delta = (p.cpu_time - prev[0]) / 1e7
                p.cpu_percent = max(0.0, min(100.0, 100.0 * delta / ((now - prev[1]) * ncpu)))
            seen[p.pid] = (p.cpu_time, now, p.create_time)
        self._prev_cpu = seen

    def _update_growth(self, procs: List[ProcInfo], now: float) -> None:
        alive = set()
        for p in procs:
            alive.add(p.pid)
            d = self._growth.setdefault(p.pid, collections.deque())
            d.append((now, p.private_ws))
            while d and now - d[0][0] > 60:
                d.popleft()
        for pid in list(self._growth):
            if pid not in alive:
                del self._growth[pid]

    def _foreground_tree(self, fg_pid: int, procs: List[ProcInfo]) -> set:
        """The foreground app plus its parent and children (games often run helper processes)."""
        if not fg_pid:
            return set()
        tree = {fg_pid}
        by_pid = {p.pid: p for p in procs}
        parent = by_pid.get(fg_pid)
        if parent and parent.ppid and parent.ppid in by_pid:
            pname = by_pid[parent.ppid].name.lower()
            if pname not in ("explorer.exe", "svchost.exe", "services.exe", "wininit.exe"):
                tree.add(parent.ppid)
        changed = True
        while changed:
            changed = False
            for p in procs:
                if p.ppid in tree and p.pid not in tree:
                    tree.add(p.pid)
                    changed = True
        return tree

    def is_protected(self, p: ProcInfo) -> bool:
        n = p.name.lower()
        return p.pid in (0, 4) or p.pid in self._my_pids or n in PROTECTED or p.session_id == 0

    def _eligible(self, p: ProcInfo, fg_tree: set, purpose: str) -> bool:
        if self.is_protected(p) or p.pid in fg_tree:
            return False
        mode = self.config.whitelist_mode(p.name)
        if mode == WHITELIST_ALWAYS:
            return False
        if mode == WHITELIST_TRIM_ONLY and purpose != "trim":
            return False
        return True

    def trim_background(self, procs: List[ProcInfo], fg_tree: set, tier: int, automatic: bool) -> List[tuple]:
        """Trims background apps and returns [(name, bytes_trimmed), ...], measured after the fact."""
        now = time.time()
        min_bytes = self.config.get("trim_min_mb") * MB if automatic else 50 * MB
        cooldown = self.config.get("trim_cooldown_s") if automatic else 15
        done: Dict[int, ProcInfo] = {}
        for p in sorted(procs, key=lambda x: x.private_ws, reverse=True):
            if len(done) >= 15:
                break
            if p.private_ws < min_bytes or not self._eligible(p, fg_tree, "trim"):
                continue
            if now - self._last_trim.get(p.pid, 0) < cooldown:
                continue
            if trim_working_set(p.pid):
                self._last_trim[p.pid] = now
                done[p.pid] = p
        result: List[tuple] = []
        if done:
            time.sleep(0.3)
            after = {p.pid: p.private_ws for p in list_processes()}
            for pid, p in done.items():
                result.append((p.name, max(0, p.private_ws - after.get(pid, p.private_ws))))
            result.sort(key=lambda x: x[1], reverse=True)
            total = sum(b for _, b in result)
            self._act(tier, "Trimmed %s from %d background app%s" % (fmt_bytes(total), len(result), "" if len(result) == 1 else "s"))
        for pid in [k for k, t in self._last_trim.items() if now - t > 3600]:
            del self._last_trim[pid]
        return result

    def _lower_heavy(self, procs: List[ProcInfo], fg_tree: set) -> None:
        heavy = self.config.get("heavy_process_mb") * MB
        for p in procs:
            if p.private_ws >= heavy and p.pid not in self._lowered and self._eligible(p, fg_tree, "priority"):
                self.lower_priority(p.pid, p.name, p.create_time, tier=2)

    def lower_priority(self, pid: int, name: str, create_time: int, tier: int = 0) -> bool:
        try:
            proc = psutil.Process(pid)
            old_nice = proc.nice()
            old_io = proc.ionice() if hasattr(proc, "ionice") else None
            if IS_WINDOWS:
                proc.nice(psutil.BELOW_NORMAL_PRIORITY_CLASS)
                try:
                    proc.ionice(psutil.IOPRIO_LOW)
                except (psutil.Error, AttributeError, ValueError):
                    pass
            else:
                proc.nice(min(19, max(old_nice, 10)))
            self._lowered[pid] = (create_time, old_nice, old_io, name)
            self._act(tier, "Lowered CPU/IO priority of %s (PID %d)" % (name, pid))
            return True
        except (psutil.Error, OSError) as exc:
            log.info("could not lower priority of %s: %s", name, exc)
            return False

    def _restore_priority(self, pid: int) -> None:
        entry = self._lowered.pop(pid, None)
        if not entry:
            return
        _, old_nice, old_io, name = entry
        try:
            proc = psutil.Process(pid)
            proc.nice(old_nice)
            if old_io is not None and IS_WINDOWS:
                try:
                    proc.ionice(old_io)
                except (psutil.Error, ValueError):
                    pass
            self._act(0, "Restored normal priority of %s" % name)
        except psutil.Error:
            pass

    def restore_all_priorities(self) -> None:
        for pid in list(self._lowered):
            self._restore_priority(pid)

    def spike_process(self, procs: List[ProcInfo], fg_tree: set) -> Optional[ProcInfo]:
        """The app whose memory grew the most in the last minute (or the biggest one)."""
        best, best_growth = None, 0
        for p in procs:
            if self.is_protected(p):
                continue
            d = self._growth.get(p.pid)
            if d and len(d) > 1:
                g = d[-1][1] - d[0][1]
                if g > best_growth:
                    best, best_growth = p, g
        if best is not None and best_growth >= 200 * MB:
            return best
        candidates = [p for p in procs if not self.is_protected(p)]
        return max(candidates, key=lambda p: p.private_ws) if candidates else None

    def _alert(self, metrics: Metrics, procs: List[ProcInfo], fg_tree: set, fg: Foreground) -> None:
        spike = self.spike_process(procs, fg_tree)
        info = {
            "ram_percent": metrics.ram_percent, "commit_percent": metrics.commit_percent,
            "pid": spike.pid if spike else 0, "name": spike.name if spike else "",
            "mb": spike.private_ws / MB if spike else 0, "create_time": spike.create_time if spike else 0,
            "growth_mb": (lambda d: (d[-1][1] - d[0][1]) / MB if d and len(d) > 1 else 0)(self._growth.get(spike.pid)) if spike else 0,
            "is_foreground": bool(spike and spike.pid in fg_tree), "game_mode": fg.protect,
        }
        self._act(3, "Freeze risk: RAM %.0f%%, commit %.0f%%. Biggest grower: %s (%.0f MB)" %
                  (metrics.ram_percent, metrics.commit_percent, info["name"] or "?", info["mb"]))
        if self.on_alert:
            try:
                self.on_alert(info)
            except Exception:
                log.exception("alert callback failed")

    def _act(self, tier: int, text: str) -> None:
        log.info("[tier %d] %s", tier, text)
        with self._lock:
            self._actions.appendleft(Action(time.time(), tier, text))

    # ------------------------------------------------------------ commands (from UI / tray / toast buttons)
    def _handle_command(self, cmd: tuple) -> None:
        kind = cmd[0]
        procs = list_processes()
        fg = foreground_state(self.config.get("focus_apps"))
        fg_tree = self._foreground_tree(fg.pid, procs)
        by_pid = {p.pid: p for p in procs}
        try:
            if kind in ("trim_all", "boost", "flush_standby"):
                self._free_memory(procs, fg_tree, trim=kind != "flush_standby", flush=kind != "trim_all", label=kind)
            elif kind == "trim" and cmd[1] in by_pid:
                p = by_pid[cmd[1]]
                if self.is_protected(p):
                    self._act(0, "%s is a protected Windows/security process; left alone" % p.name)
                else:
                    ok = trim_working_set(p.pid)
                    self._act(0, ("Trimmed %s" if ok else "Couldn't trim %s (access denied)") % p.name)
            elif kind == "lower" and cmd[1] in by_pid:
                p = by_pid[cmd[1]]
                if self.is_protected(p):
                    self._act(0, "%s is a protected Windows/security process; left alone" % p.name)
                elif p.pid in self._lowered:
                    self._restore_priority(p.pid)
                else:
                    self.lower_priority(p.pid, p.name, p.create_time)
            elif kind == "kill":
                self._safe_close(cmd[1], cmd[2] if len(cmd) > 2 else 0, by_pid)
            elif kind == "pause":
                with self._lock:
                    self._state.paused_until = time.time() + cmd[1] if cmd[1] > 0 else 0
                self._act(0, "Watchdog paused for %d min" % (cmd[1] // 60) if cmd[1] > 0 else "Watchdog resumed")
        except Exception:
            log.exception("command %r failed", cmd)

    def _free_memory(self, procs: List[ProcInfo], fg_tree: set, trim: bool, flush: bool, label: str) -> "CleanupResult":
        res = CleanupResult(kind=label, started=time.time(), before=read_memory_lists())
        if trim:
            res.apps = self.trim_background(procs, fg_tree, tier=0, automatic=False)
        if flush:
            res.flush_tried = True
            res.flushed = flush_standby_list()
        time.sleep(0.5)
        res.after = read_memory_lists()
        res.finished = time.time()
        with self._lock:
            self.last_cleanup = res
        self._act(0, res.summary())
        return res

    def _safe_close(self, pid: int, create_time: int, by_pid: Dict[int, ProcInfo]) -> None:
        p = by_pid.get(pid)
        if p is None or (create_time and p.create_time != create_time):
            self._act(0, "That app already closed")
            return
        if self.is_protected(p):
            self._act(0, "%s is a protected Windows/security process; it won't be closed" % p.name)
            return

        def worker():
            windows = close_windows_of(pid)
            self._act(3, "Asked %s to close%s" % (p.name, " (%d window%s)" % (windows, "" if windows == 1 else "s") if windows else ""))
            try:
                proc = psutil.Process(pid)
                proc.wait(timeout=8 if windows else 1)
                self._act(3, "%s closed" % p.name)
            except psutil.TimeoutExpired:
                try:
                    proc.terminate()
                    self._act(3, "%s didn't respond, so it was ended" % p.name)
                except psutil.Error as exc:
                    self._act(3, "Couldn't end %s: %s" % (p.name, exc))
            except psutil.NoSuchProcess:
                self._act(3, "%s closed" % p.name)

        threading.Thread(target=worker, name="safe-close", daemon=True).start()
