"""
blackbox.py - pre-freeze flight recorder.

Every 10 seconds the watchdog hands over a snapshot (RAM %, commit %, CPU, tier,
foreground app, top 5 processes). The last 60 seconds (6 snapshots) are kept in
%LOCALAPPDATA%\\G14MemoryGuard\\blackbox.json, written atomically and flushed to
disk so it survives a force power-off.

On the next start, if the previous session didn't end cleanly AND Windows logged
an unexpected shutdown (Kernel-Power 41 / EventLog 6008) after the last snapshot,
the buffer is preserved as last_freeze.json for the "Last Freeze Snapshot" tab.
"""

from __future__ import annotations

import collections
import json
import logging
import os
import re
import subprocess
import sys
import textwrap
import threading
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Dict, List, Optional

from memory_engine import DATA_DIR, MB, Foreground, Metrics, ProcInfo

log = logging.getLogger("g14guard")

BLACKBOX_PATH = DATA_DIR / "blackbox.json"
LAST_FREEZE_PATH = DATA_DIR / "last_freeze.json"
RUNNING_FLAG = DATA_DIR / "session.running"
WINDOW_SECONDS = 60
INTERVAL_SECONDS = 10


class BlackBox:
    def __init__(self, path: Path = BLACKBOX_PATH):
        self.path = path
        self._lock = threading.Lock()
        self._buf: collections.deque = collections.deque(maxlen=WINDOW_SECONDS // INTERVAL_SECONDS)
        self.session_start = time.time()

    # ------------------------------------------------------------ writing
    def record(self, metrics: Metrics, top5: List[ProcInfo], tier: int, fg: Optional[Foreground] = None) -> Dict:
        snap = {
            "timestamp": datetime.fromtimestamp(metrics.time or time.time()).isoformat(timespec="seconds"),
            "epoch": round(metrics.time or time.time(), 1),
            "ram_percent": round(metrics.ram_percent, 1),
            "ram_used_gb": round(metrics.ram_used / (1024 * MB), 2),
            "available_mb": round(metrics.ram_available / MB),
            "commit_percent": round(metrics.commit_percent, 1),
            "commit_used_gb": round(metrics.commit_used / (1024 * MB), 2),
            "commit_limit_gb": round(metrics.commit_limit / (1024 * MB), 2),
            "pagefile_percent": round(metrics.pagefile_percent, 1),
            "standby_mb": round(metrics.lists.standby / MB),
            "modified_mb": round(metrics.lists.modified / MB),
            "free_mb": round(metrics.lists.free / MB),
            "cpu_percent": round(metrics.cpu_percent, 1),
            "cpu_temp": metrics.cpu_temp,
            "gpu_temp": metrics.gpu_temp,
            "cpu_fan": metrics.cpu_fan,
            "gpu_mode": metrics.gpu_mode,
            "battery": metrics.battery,
            "plugged": metrics.plugged,
            "tier": tier,
            "foreground": (fg.name if fg else "") or "",
            "game_mode": bool(fg and fg.protect),
            "top_processes": [
                {"pid": p.pid, "name": p.name, "mb": round(p.private_ws / MB), "cpu": round(p.cpu_percent, 1)}
                for p in top5
            ],
        }
        with self._lock:
            self._buf.append(snap)
            payload = {"session_start": datetime.fromtimestamp(self.session_start).isoformat(timespec="seconds"),
                       "snapshots": list(self._buf)}
        self._write(self.path, payload)
        return snap

    @staticmethod
    def _write(path: Path, payload: Dict) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        tmp = path.with_suffix(".tmp")
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(payload, f, indent=1)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, path)

    # ------------------------------------------------------------ session tracking
    def begin_session(self) -> Optional[Dict]:
        """Call at start-up. Returns the preserved freeze record if the last session froze."""
        found = None
        try:
            if RUNNING_FLAG.exists() and self.path.exists():
                previous = json.loads(self.path.read_text(encoding="utf-8"))
                snaps = previous.get("snapshots", [])
                last_epoch = snaps[-1]["epoch"] if snaps else RUNNING_FLAG.stat().st_mtime
                crash_time = unexpected_shutdown_after(last_epoch - 30)
                if crash_time is not None:
                    found = {
                        "detected_at": datetime.now().isoformat(timespec="seconds"),
                        "windows_logged_at": crash_time,
                        "last_snapshot_at": snaps[-1]["timestamp"] if snaps else "",
                        "verdict": verdict(snaps),
                        "snapshots": snaps,
                    }
                    self._write(LAST_FREEZE_PATH, found)
                    log.warning("previous session ended in a freeze/forced power-off; snapshot preserved")
        except Exception:
            log.exception("could not check the previous session")
        try:
            RUNNING_FLAG.parent.mkdir(parents=True, exist_ok=True)
            RUNNING_FLAG.write_text(str(os.getpid()), encoding="utf-8")
        except Exception:
            pass
        return found

    def end_session(self) -> None:
        """Call on a clean exit."""
        try:
            RUNNING_FLAG.unlink()
        except FileNotFoundError:
            pass
        except Exception:
            log.exception("could not clear session flag")


def unexpected_shutdown_after(epoch: float) -> Optional[str]:
    """Newest Kernel-Power 41 / EventLog 6008 event after `epoch`, as an ISO string, or None."""
    if sys.platform != "win32":
        return None
    try:
        out = subprocess.run(
            ["wevtutil", "qe", "System", "/c:5", "/rd:true", "/f:xml",
             "/q:*[System[(EventID=41 and Provider[@Name='Microsoft-Windows-Kernel-Power']) or "
             "(EventID=6008 and Provider[@Name='EventLog'])]]"],
            capture_output=True, text=True, timeout=15,
            creationflags=0x08000000)  # CREATE_NO_WINDOW
        for m in re.finditer(r"SystemTime=['\"]([^'\"]+)['\"]", out.stdout):
            raw = m.group(1)
            stamp = raw[:26].rstrip("Z")
            try:
                t = datetime.fromisoformat(stamp).replace(tzinfo=timezone.utc)
            except ValueError:
                continue
            if t.timestamp() >= epoch:
                return t.astimezone().isoformat(timespec="seconds")
    except Exception:
        log.exception("wevtutil query failed")
    return None


def verdict(snaps: List[Dict]) -> str:
    """Plain-language reading of the final snapshots."""
    if not snaps:
        return "No data was recorded before the freeze."
    last = snaps[-1]
    first = snaps[0]
    peak_ram = max(s["ram_percent"] for s in snaps)
    peak_commit = max(s["commit_percent"] for s in snaps)
    notes = []
    if peak_commit >= 95:
        notes.append("Commit charge was at %.0f%%: Windows had almost no memory left to promise. "
                     "This is the classic out-of-memory freeze. Make the pagefile system managed and close the top app." % peak_commit)
    elif peak_ram >= 92:
        notes.append("RAM was at %.0f%%. Memory pressure is a likely cause." % peak_ram)
    else:
        notes.append("Memory looked normal (RAM peaked at %.0f%%, commit at %.0f%%), so the freeze was probably NOT "
                     "caused by running out of RAM. Look at drivers, heat or hardware instead." % (peak_ram, peak_commit))
    if last["top_processes"] and first["top_processes"]:
        f = {p["name"]: p["mb"] for p in first["top_processes"]}
        growth = sorted(((p["mb"] - f.get(p["name"], p["mb"]), p["name"]) for p in last["top_processes"]), reverse=True)
        if growth and growth[0][0] >= 300:
            notes.append("%s grew by %d MB in the final minute." % (growth[0][1], growth[0][0]))
    peak_cpu_t = max(s.get("cpu_temp", -1) for s in snaps)
    peak_gpu_t = max(s.get("gpu_temp", -1) for s in snaps)
    if peak_cpu_t >= 95 or peak_gpu_t >= 87:
        notes.append("It was at its heat limit (CPU %s, GPU %s). Heat is a strong suspect." % (
            "%d°C" % peak_cpu_t if peak_cpu_t > 0 else "n/a", "%d°C" % peak_gpu_t if peak_gpu_t > 0 else "asleep"))
    elif peak_cpu_t > 0:
        notes.append("Temperatures were normal (CPU peaked at %d°C)." % peak_cpu_t)
    modes = {s.get("gpu_mode") for s in snaps if s.get("gpu_mode") not in (None, "?")}
    if len(modes) > 1:
        notes.append("The GPU mode changed (%s) just before it." % " -> ".join(sorted(modes)))
    if last.get("cpu_percent", 0) >= 95:
        notes.append("CPU was maxed out (%.0f%%)." % last["cpu_percent"])
    if last.get("game_mode"):
        notes.append("A full-screen game or focus app (%s) was in front." % (last.get("foreground") or "?"))
    return " ".join(notes)


def load_last_freeze() -> Optional[Dict]:
    try:
        if LAST_FREEZE_PATH.exists():
            return json.loads(LAST_FREEZE_PATH.read_text(encoding="utf-8"))
    except Exception:
        log.exception("could not read last_freeze.json")
    return None


def load_current() -> Optional[Dict]:
    try:
        if BLACKBOX_PATH.exists():
            return json.loads(BLACKBOX_PATH.read_text(encoding="utf-8"))
    except Exception:
        pass
    return None


def format_report(record: Dict) -> str:
    """Readable text version for the UI."""
    lines = []
    if "verdict" in record:
        lines.append("Windows logged the unexpected shutdown at: %s" % record.get("windows_logged_at", "?"))
        lines.append("Last snapshot before it: %s" % record.get("last_snapshot_at", "?"))
        lines.append("")
        lines.append("WHAT IT LOOKS LIKE")
        lines.extend(textwrap.wrap(record["verdict"], 110))
        lines.append("")
    lines.append("SNAPSHOTS (every 10 seconds, oldest first)")
    for s in record.get("snapshots", []):
        lines.append("")
        ct, gt = s.get("cpu_temp", -1), s.get("gpu_temp", -1)
        lines.append("%s   RAM %5.1f%%   commit %5.1f%%   pagefile %5.1f%%   CPU %5.1f%% %s   GPU %s %s   tier %d%s" % (
            s["timestamp"].replace("T", " "), s["ram_percent"], s["commit_percent"], s["pagefile_percent"],
            s["cpu_percent"], "%d°C" % ct if ct > 0 else "", "%d°C" % gt if gt > 0 else "asleep", s.get("gpu_mode", ""),
            s["tier"], ("   in front: " + s["foreground"]) if s.get("foreground") else ""))
        for p in s.get("top_processes", []):
            lines.append("      %-32s %7d MB   CPU %5.1f%%   PID %d" % (p["name"][:32], p["mb"], p["cpu"], p["pid"]))
    return "\n".join(lines)
