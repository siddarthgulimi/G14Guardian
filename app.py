"""
app.py - G14 Memory Guard Pro: tray app, dashboard and toast alerts.

    G14MemoryGuard.exe            open the dashboard (starts the tray app if needed)
    G14MemoryGuard.exe --tray     start hidden in the tray (used at Windows start-up)

The window is only built while it's open, so the tray app stays small. Toast
buttons call back into the running app through a tiny relay
(G14MemGuardAction.exe) and a localhost socket protected by a random token.
"""

from __future__ import annotations

import argparse
import gc
import json
import logging
import logging.handlers
import os
import queue
import secrets
import socket
import subprocess
import sys
import threading
import time
import urllib.parse
from pathlib import Path
from typing import Dict, Optional

import memory_engine as me
from blackbox import BlackBox, format_report, load_current, load_last_freeze
from quick_panel import CompositionBar, Legend, QuickPanel

IS_WINDOWS = me.IS_WINDOWS
DATA_DIR = me.DATA_DIR
IPC_PATH = DATA_DIR / "ipc.json"
ICON_PATH = DATA_DIR / "icon.png"
AUMID = "G14MemoryGuard.Pro"
PROTOCOL = "g14memguard"
TASK_NAME = "G14 Memory Guard"
FROZEN = getattr(sys, "frozen", False)

log = logging.getLogger("g14guard")


def setup_logging() -> None:
    DATA_DIR.mkdir(parents=True, exist_ok=True)
    handler = logging.handlers.RotatingFileHandler(DATA_DIR / "guard.log", maxBytes=512 * 1024, backupCount=2, encoding="utf-8")
    handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(message)s", "%Y-%m-%d %H:%M:%S"))
    log.addHandler(handler)
    log.setLevel(logging.INFO)


# =============================================================================
# Single instance + commands from toast buttons (localhost socket + token)
# =============================================================================

def send_to_running(cmd: str) -> bool:
    try:
        info = json.loads(IPC_PATH.read_text(encoding="utf-8"))
        with socket.create_connection(("127.0.0.1", int(info["port"])), timeout=2) as s:
            s.sendall(json.dumps({"token": info["token"], "cmd": cmd}).encode("utf-8"))
            return s.recv(16) == b"ok"
    except Exception:
        return False


class IpcServer(threading.Thread):
    def __init__(self, on_command):
        super().__init__(name="ipc", daemon=True)
        self.on_command = on_command
        self.token = secrets.token_hex(16)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(4)
        IPC_PATH.write_text(json.dumps({"port": self.sock.getsockname()[1], "token": self.token, "pid": os.getpid()}), encoding="utf-8")

    def run(self) -> None:
        while True:
            try:
                conn, _ = self.sock.accept()
            except OSError:
                return
            with conn:
                try:
                    conn.settimeout(2)
                    msg = json.loads(conn.recv(4096).decode("utf-8"))
                    if secrets.compare_digest(str(msg.get("token", "")), self.token):
                        conn.sendall(b"ok")
                        self.on_command(str(msg.get("cmd", "")))
                    else:
                        conn.sendall(b"no")
                except Exception:
                    pass


def register_protocol_and_aumid() -> None:
    """Lets toast buttons call g14memguard://... and gives toasts the app's name and icon."""
    if not IS_WINDOWS:
        return
    import winreg
    try:
        if FROZEN:
            relay = Path(sys.executable).with_name("G14MemGuardAction.exe")
            command = '"%s" "%%1"' % relay
        else:
            pyw = Path(sys.executable).with_name("pythonw.exe")
            command = '"%s" "%s" "%%1"' % (pyw if pyw.exists() else sys.executable, Path(__file__).with_name("action_relay.py"))
        base = r"Software\Classes\%s" % PROTOCOL
        with winreg.CreateKey(winreg.HKEY_CURRENT_USER, base) as k:
            winreg.SetValueEx(k, "", 0, winreg.REG_SZ, "URL:G14 Memory Guard")
            winreg.SetValueEx(k, "URL Protocol", 0, winreg.REG_SZ, "")
        with winreg.CreateKey(winreg.HKEY_CURRENT_USER, base + r"\shell\open\command") as k:
            winreg.SetValueEx(k, "", 0, winreg.REG_SZ, command)
        with winreg.CreateKey(winreg.HKEY_CURRENT_USER, r"Software\Classes\AppUserModelId\%s" % AUMID) as k:
            winreg.SetValueEx(k, "DisplayName", 0, winreg.REG_SZ, me.APP_TITLE)
            winreg.SetValueEx(k, "IconUri", 0, winreg.REG_SZ, str(ICON_PATH))
    except Exception:
        log.exception("could not register toast protocol")


# =============================================================================
# Icons
# =============================================================================

TIER_COLORS = {0: (46, 160, 90), 1: (214, 160, 30), 2: (232, 120, 30), 3: (220, 50, 47)}


def make_icon(percent: Optional[float], tier: int, size: int = 64):
    from PIL import Image, ImageDraw, ImageFont
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((0, 0, size - 1, size - 1), radius=size // 5, fill=TIER_COLORS.get(tier, TIER_COLORS[0]))
    text = "--" if percent is None else str(min(99, int(round(percent))))
    font = None
    for name in ("segoeuib.ttf", "arialbd.ttf", "DejaVuSans-Bold.ttf"):
        try:
            font = ImageFont.truetype(name, int(size * 0.56))
            break
        except OSError:
            continue
    font = font or ImageFont.load_default()
    box = d.textbbox((0, 0), text, font=font)
    w, h = box[2] - box[0], box[3] - box[1]
    d.text(((size - w) / 2 - box[0], (size - h) / 2 - box[1]), text, font=font, fill="white")
    return img


# =============================================================================
# Toasts
# =============================================================================

def toast(title: str, msg: str, buttons=(), launch: str = "", long: bool = False) -> None:
    if not IS_WINDOWS:
        log.info("TOAST: %s | %s | %s", title, msg, [b[0] for b in buttons])
        return

    def worker():
        try:
            from winotify import Notification, audio
            n = Notification(app_id=AUMID, title=title, msg=msg, icon=str(ICON_PATH),
                             duration="long" if long else "short", launch=launch or "%s://open" % PROTOCOL)
            n.set_audio(audio.Default, loop=False)
            for label, url in buttons:
                n.add_actions(label=label, launch=url)
            n.show()
        except Exception:
            log.exception("toast failed")

    threading.Thread(target=worker, name="toast", daemon=True).start()


# =============================================================================
# Start with Windows (scheduled task: no UAC prompt at sign-in)
# =============================================================================

def _startup_target():
    """(program, arguments, working folder) for the start-up task."""
    if FROZEN:
        return sys.executable, "--tray", str(Path(sys.executable).parent)
    pyw = Path(sys.executable).with_name("pythonw.exe")
    here = Path(__file__).resolve()
    return str(pyw if pyw.exists() else sys.executable), '"%s" --tray' % here, str(here.parent)


def startup_enabled() -> bool:
    if not IS_WINDOWS:
        return False
    r = subprocess.run(["schtasks", "/Query", "/TN", TASK_NAME], capture_output=True, creationflags=0x08000000)
    return r.returncode == 0


TASK_XML = """<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>Starts G14 Memory Guard Pro in the tray when you sign in.</Description></RegistrationInfo>
  <Triggers>
    <LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT20S</Delay></LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec><Command>{command}</Command><Arguments>{arguments}</Arguments><WorkingDirectory>{workdir}</WorkingDirectory></Exec>
  </Actions>
</Task>
"""


def set_startup(enabled: bool) -> str:
    """Creates/removes the sign-in task. Unlike a plain schtasks /Create, it keeps running on battery
    and has no 3-day time limit (both are Windows defaults that would stop a laptop tray app)."""
    if not IS_WINDOWS:
        return "Only available on Windows."
    if enabled:
        from xml.sax.saxutils import escape
        import tempfile
        command, arguments, workdir = _startup_target()
        user = "%s\\%s" % (os.environ.get("USERDOMAIN", ""), os.environ.get("USERNAME", ""))
        xml = TASK_XML.format(user=escape(user), command=escape(command), arguments=escape(arguments), workdir=escape(workdir))
        path = Path(tempfile.gettempdir()) / "g14memguard_task.xml"
        path.write_text(xml, encoding="utf-16")
        args = ["schtasks", "/Create", "/TN", TASK_NAME, "/XML", str(path), "/F"]
    else:
        args = ["schtasks", "/Delete", "/TN", TASK_NAME, "/F"]
    r = subprocess.run(args, capture_output=True, text=True, creationflags=0x08000000)
    if r.returncode != 0:
        return "Windows refused (%s). Run G14 Memory Guard as administrator to change this." % (r.stderr.strip() or r.stdout.strip())
    return ""


# =============================================================================
# The application
# =============================================================================

class App:
    def __init__(self, start_hidden: bool, use_tray: bool = True):
        import customtkinter as ctk
        self.ctk = ctk
        self.config = me.Config()
        ctk.set_appearance_mode(self.config.get("theme"))
        ctk.set_default_color_theme("blue")

        self.blackbox = BlackBox()
        self.previous_freeze = self.blackbox.begin_session()
        self.engine = me.MemoryGuard(self.config, self.blackbox, on_alert=self.on_alert, on_heat=self.on_heat)
        self.ui_queue: "queue.Queue[str]" = queue.Queue()
        self.ipc = IpcServer(self.ui_queue.put)
        self.ipc.start()

        make_icon(None, 0, 256).save(ICON_PATH)
        register_protocol_and_aumid()

        self.root = ctk.CTk()
        self.root.withdraw()
        self.root.title(me.APP_TITLE)
        self.window: Optional[Dashboard] = None
        self.panel: Optional[QuickPanel] = None
        self._panel_closed_at = 0.0
        self.icon = None
        self._icon_key = None
        self._last_self_trim = time.time()

        self.engine.start()
        if use_tray:
            self._start_tray()

        if self.previous_freeze:
            toast("Your PC froze last time", "G14 Memory Guard saved what was using memory right before it. Click to see it.",
                  launch="%s://freeze" % PROTOCOL, long=True)
        if not start_hidden:
            self.ui_queue.put("open")
        self.root.after(200, self._pump)

    # ------------------------------------------------------------ tray
    def _start_tray(self) -> None:
        try:
            import pystray
        except Exception:
            log.exception("pystray unavailable")
            return
        item = pystray.MenuItem
        menu = pystray.Menu(
            item("Quick panel", lambda *_: self.ui_queue.put("panel"), default=True),
            item("Open dashboard", lambda *_: self.ui_queue.put("open")),
            item("Free RAM now", lambda *_: self.engine.commands.put(("boost",))),
            item("Trim background apps now", lambda *_: self.engine.commands.put(("trim_all",))),
            item("Flush standby list", lambda *_: self.engine.commands.put(("flush_standby",))),
            item(lambda _: "Resume watchdog" if self._paused() else "Pause watchdog for 30 min",
                 lambda *_: self.engine.commands.put(("pause", 0 if self._paused() else 1800))),
            pystray.Menu.SEPARATOR,
            item("Exit", lambda *_: self.ui_queue.put("exit")),
        )
        self.icon = pystray.Icon("G14MemoryGuard", make_icon(None, 0), me.APP_TITLE, menu)
        try:
            self.icon.run_detached()
        except Exception:
            log.exception("tray icon failed")
            self.icon = None

    def _paused(self) -> bool:
        return self.engine.snapshot().paused_until > time.time()

    def _update_tray(self, state: me.EngineState) -> None:
        if not self.icon:
            return
        pct = state.metrics.ram_percent
        key = (int(round(pct)), state.tier)
        if key != self._icon_key:
            self._icon_key = key
            try:
                self.icon.icon = make_icon(pct, state.tier)
            except Exception:
                pass
        m = state.metrics
        mode = " | game mode" if state.foreground.protect else ""
        temps = ("\nCPU %d°C  GPU %s" % (m.cpu_temp, "%d°C" % m.gpu_temp if m.gpu_temp > 0 else "asleep")) if m.cpu_temp > 0 else ""
        self.icon.title = ("RAM %.0f%%  Commit %.0f%%  Tier %d%s%s" % (m.ram_percent, m.commit_percent, state.tier, mode, temps))[:127]

    # ------------------------------------------------------------ main-thread pump
    def _pump(self) -> None:
        try:
            while True:
                cmd = self.ui_queue.get_nowait()
                self._command(cmd)
        except queue.Empty:
            pass
        state = self.engine.snapshot()
        self._update_tray(state)
        if self.window is None and self.panel is None and time.time() - self._last_self_trim > 600:
            self._self_trim()
        self.root.after(500, self._pump)

    def _command(self, cmd: str) -> None:
        url = cmd if "://" in cmd else "%s://%s" % (PROTOCOL, cmd)
        parsed = urllib.parse.urlparse(url)
        action = (parsed.netloc + parsed.path).strip("/")
        parts = action.split("/")
        if parts[0] in ("open", ""):
            self.show()
        elif parts[0] == "panel":
            self.toggle_panel()
        elif parts[0] == "freeze":
            self.show("Last Freeze")
        elif parts[0] == "trim-all":
            self.engine.commands.put(("trim_all",))
        elif parts[0] == "flush":
            self.engine.commands.put(("flush_standby",))
        elif parts[0] == "kill" and len(parts) >= 3:
            self.engine.commands.put(("kill", int(parts[1]), int(parts[2])))
        elif parts[0] == "exit":
            self.quit()

    def show(self, tab: str = "Dashboard") -> None:
        if self.window is None or not self.window.winfo_exists():
            self.window = Dashboard(self)
        self.window.deiconify()
        self.window.lift()
        self.window.focus_force()
        self.window.tabs.set(tab)
        self.window.on_tab()

    def toggle_panel(self) -> None:
        if self.panel is not None:
            self.panel.close()
        elif time.time() - self._panel_closed_at > 0.5:   # the tray click itself just closed it
            self.panel = QuickPanel(self)

    def panel_closed(self) -> None:
        self.panel = None
        self._panel_closed_at = time.time()
        if self.window is None:
            gc.collect()
            self.root.after(1500, self._self_trim)

    def window_closed(self) -> None:
        self.window = None
        gc.collect()
        self.root.after(1500, self._self_trim)

    def _self_trim(self) -> None:
        """Hands the tray app's own idle memory back to Windows."""
        self._last_self_trim = time.time()
        gc.collect()
        me.trim_working_set(os.getpid())

    # ------------------------------------------------------------ Tier 3 alert (called from the watchdog thread)
    def on_alert(self, info: Dict) -> None:
        name = info.get("name") or "an app"
        growth = info.get("growth_mb", 0)
        detail = ("%s grew by %d MB in the last minute (now %d MB)." % (name, growth, info.get("mb", 0)) if growth >= 200
                  else "%s is using the most memory (%d MB)." % (name, info.get("mb", 0)))
        title = "Freeze risk: RAM %.0f%%, commit %.0f%%" % (info["ram_percent"], info["commit_percent"])
        buttons = [("Trim background apps", "%s://trim-all" % PROTOCOL)]
        if info.get("pid"):
            buttons.append(("Close %s" % name[:24], "%s://kill/%d/%d" % (PROTOCOL, info["pid"], info["create_time"])))
        toast(title, detail + (" A game is running, so nothing was changed automatically." if info.get("game_mode") else ""),
              buttons=buttons, long=True)

    def on_heat(self, which: str, temp: int, seconds: int) -> None:
        tips = {"CPU": "Lift the back of the laptop for airflow or switch G-Helper to Balanced.",
                "GPU": "Cap the frame rate (e.g. 120 FPS) or lower graphics settings."}
        toast("%s at %d°C" % (which, temp), "It's been at its limit for %d s. %s" % (seconds, tips.get(which, "")))

    def quit(self) -> None:
        try:
            self.engine.stop()
            self.blackbox.end_session()
            if self.icon:
                self.icon.stop()
            self.ipc.sock.close()
            try:
                IPC_PATH.unlink()
            except Exception:
                pass
        finally:
            self.root.quit()
            self.root.destroy()

    def run(self) -> None:
        self.root.mainloop()


# =============================================================================
# Dashboard window
# =============================================================================

class Dashboard:
    """Wrapper around a CTkToplevel; built when opened, destroyed when closed."""

    def __init__(self, app: App):
        ctk = app.ctk
        self.app, self.ctk = app, ctk
        self.win = ctk.CTkToplevel(app.root)
        self.win.title(me.APP_TITLE)
        self.win.geometry("1080x760")
        self.win.minsize(960, 640)
        self.win.protocol("WM_DELETE_WINDOW", self.close)
        try:
            if IS_WINDOWS:
                from PIL import ImageTk
                self._iconimg = ImageTk.PhotoImage(make_icon(None, 0, 64))
                self.win.after(250, lambda: self.win.iconphoto(False, self._iconimg))
        except Exception:
            pass

        self.mono = ctk.CTkFont(family="Consolas" if IS_WINDOWS else "DejaVu Sans Mono", size=12)
        self.big = ctk.CTkFont(size=20, weight="bold")
        self.small = ctk.CTkFont(size=12)

        head = ctk.CTkFrame(self.win, fg_color="transparent")
        head.pack(fill="x", padx=18, pady=(14, 0))
        ctk.CTkLabel(head, text=me.APP_TITLE, font=ctk.CTkFont(size=20, weight="bold")).pack(side="left")
        self.status = ctk.CTkLabel(head, text="", corner_radius=12, fg_color=("gray85", "gray20"), padx=12, pady=4)
        self.status.pack(side="right")

        self.tabs = ctk.CTkTabview(self.win, command=self.on_tab)
        self.tabs.pack(fill="both", expand=True, padx=14, pady=10)
        for name in ("Dashboard", "Processes", "Whitelist", "Settings", "Last Freeze"):
            self.tabs.add(name)
        self._build_dashboard(self.tabs.tab("Dashboard"))
        self._build_processes(self.tabs.tab("Processes"))
        self._build_whitelist(self.tabs.tab("Whitelist"))
        self._build_settings(self.tabs.tab("Settings"))
        self._build_freeze(self.tabs.tab("Last Freeze"))
        self._alive = True
        self.refresh()

    # Tk-style passthroughs used by App
    def winfo_exists(self):
        try:
            return bool(self.win.winfo_exists())
        except Exception:
            return False

    def deiconify(self): self.win.deiconify()
    def lift(self): self.win.lift()
    def focus_force(self): self.win.focus_force()

    def close(self) -> None:
        self._alive = False
        self.win.destroy()
        self.app.window_closed()

    def on_tab(self, *_):
        name = self.tabs.get()
        if name == "Last Freeze":
            self.show_freeze(prefer_saved=True)
        elif name == "Whitelist":
            self.rebuild_whitelist()

    # ------------------------------------------------------------ Dashboard tab
    def _build_dashboard(self, tab) -> None:
        ctk = self.ctk
        grid = ctk.CTkFrame(tab, fg_color="transparent")
        grid.pack(fill="x", pady=(4, 8))
        self.cards = {}
        specs = [("used", "RAM used"), ("pct", "RAM % used"), ("avail", "Available"),
                 ("cached", "Cached / standby"), ("commit", "Commit charge"), ("pagefile", "Pagefile used"),
                 ("cputemp", "CPU temperature"), ("gputemp", "GPU (RTX 4060)"), ("fans", "Fans CPU / GPU"),
                 ("cpuload", "CPU load"), ("gpumode", "GPU mode"), ("battery", "Battery")]
        for i, (key, title) in enumerate(specs):
            card = ctk.CTkFrame(grid, corner_radius=10)
            card.grid(row=i // 6, column=i % 6, sticky="nsew", padx=4, pady=4)
            ctk.CTkLabel(card, text=title, font=self.small, text_color=("gray40", "gray65")).pack(anchor="w", padx=12, pady=(8, 0))
            value = ctk.CTkLabel(card, text="...", font=self.big)
            value.pack(anchor="w", padx=12)
            sub = ctk.CTkLabel(card, text="", font=self.small, text_color=("gray40", "gray65"))
            sub.pack(anchor="w", padx=12, pady=(0, 8))
            self.cards[key] = (value, sub)
        for c in range(6):
            grid.grid_columnconfigure(c, weight=1, uniform="cards")

        bars = ctk.CTkFrame(tab, corner_radius=10)
        bars.pack(fill="x", padx=5, pady=4)
        self.ram_bar_label = ctk.CTkLabel(bars, text="Physical RAM", font=self.small)
        self.ram_bar_label.pack(anchor="w", padx=14, pady=(10, 0))
        self.ram_bar = ctk.CTkProgressBar(bars, height=14)
        self.ram_bar.pack(fill="x", padx=14)
        self.commit_bar_label = ctk.CTkLabel(bars, text="Commit charge (RAM + pagefile)", font=self.small)
        self.commit_bar_label.pack(anchor="w", padx=14, pady=(8, 0))
        self.commit_bar = ctk.CTkProgressBar(bars, height=14)
        self.commit_bar.pack(fill="x", padx=14, pady=(0, 6))
        self.comp_label = ctk.CTkLabel(bars, text="How RAM is split", font=self.small)
        self.comp_label.pack(anchor="w", padx=14, pady=(4, 0))
        self.comp_bar = CompositionBar(ctk, bars, height=14)
        self.comp_bar.frame.pack(fill="x", padx=14, pady=(2, 4))
        self.comp_legend = Legend(ctk, bars, self.small)
        self.comp_legend.frame.pack(fill="x", padx=14, pady=(0, 10))

        btns = ctk.CTkFrame(tab, fg_color="transparent")
        btns.pack(fill="x", padx=5, pady=6)
        ctk.CTkButton(btns, text="Free RAM now", command=lambda: self.app.engine.commands.put(("boost",))).pack(side="left", padx=(0, 8))
        ctk.CTkButton(btns, text="Trim background apps", fg_color=("gray70", "gray30"),
                      command=lambda: self.app.engine.commands.put(("trim_all",))).pack(side="left", padx=(0, 8))
        self.flush_btn = ctk.CTkButton(btns, text="Flush standby list", fg_color=("gray70", "gray30"), command=lambda: self.app.engine.commands.put(("flush_standby",)))
        self.flush_btn.pack(side="left", padx=(0, 8))
        self.pause_btn = ctk.CTkButton(btns, text="Pause 30 min", fg_color=("gray70", "gray30"), command=self.toggle_pause)
        self.pause_btn.pack(side="left")

        m = self.app.engine.snapshot().metrics
        health = me.pagefile_health(m.commit_limit, m.ram_total)
        self.pagefile_note = ctk.CTkLabel(tab, text="Pagefile: %s. %s" % (health["mode"], health["advice"]), wraplength=900,
                                          justify="left", font=self.small,
                                          text_color=("gray30", "gray75") if health["ok"] else ("#b45309", "#f59e0b"))
        self.pagefile_note.pack(anchor="w", padx=8, pady=(2, 6))

        ctk.CTkLabel(tab, text="Recent actions", font=ctk.CTkFont(size=13, weight="bold")).pack(anchor="w", padx=8)
        self.actions_box = ctk.CTkTextbox(tab, height=110, font=self.mono, activate_scrollbars=True)
        self.actions_box.pack(fill="both", expand=True, padx=5, pady=(2, 4))
        self.actions_box.configure(state="disabled")
        self._actions_key = None

    def toggle_pause(self) -> None:
        paused = self.app.engine.snapshot().paused_until > time.time()
        self.app.engine.commands.put(("pause", 0 if paused else 1800))

    # ------------------------------------------------------------ Processes tab
    def _build_processes(self, tab) -> None:
        ctk = self.ctk
        ctk.CTkLabel(tab, text="Top 12 apps by Private Working Set (what Task Manager calls Memory). Protected Windows, "
                               "driver, security and anti-cheat processes can't be touched.",
                     font=self.small, text_color=("gray40", "gray65"), wraplength=900, justify="left").pack(anchor="w", padx=6, pady=(2, 6))
        table = ctk.CTkFrame(tab, corner_radius=10)
        table.pack(fill="both", expand=True, padx=4, pady=4)
        headers = [("PID", 70), ("Name", 260), ("Memory", 100), ("CPU", 70), ("", 90), ("", 110), ("", 110)]
        for c, (h, w) in enumerate(headers):
            ctk.CTkLabel(table, text=h, font=ctk.CTkFont(size=12, weight="bold"), width=w, anchor="w").grid(row=0, column=c, padx=6, pady=(10, 4), sticky="w")
        self.rows = []
        for r in range(me.MemoryGuard.TOP_N):
            cells = [ctk.CTkLabel(table, text="", width=w, anchor="w", font=self.mono if c in (0, 2, 3) else None)
                     for c, (_, w) in enumerate(headers[:4])]
            for c, cell in enumerate(cells):
                cell.grid(row=r + 1, column=c, padx=6, pady=2, sticky="w")
            trim = ctk.CTkButton(table, text="Trim", width=80, height=26)
            lower = ctk.CTkButton(table, text="Lower priority", width=104, height=26, fg_color=("gray70", "gray30"))
            wl = ctk.CTkButton(table, text="Whitelist", width=104, height=26, fg_color=("gray70", "gray30"))
            trim.grid(row=r + 1, column=4, padx=4, pady=2)
            lower.grid(row=r + 1, column=5, padx=4, pady=2)
            wl.grid(row=r + 1, column=6, padx=4, pady=2)
            self.rows.append((cells, trim, lower, wl))

    def _fill_processes(self, state: me.EngineState) -> None:
        cfg = self.app.config
        for i, (cells, trim, lower, wl) in enumerate(self.rows):
            if i >= len(state.top):
                for c in cells:
                    c.configure(text="")
                for b in (trim, lower, wl):
                    b.grid_remove()
                continue
            p = state.top[i]
            for b in (trim, lower, wl):
                b.grid()
            protected = self.app.engine.is_protected(p)
            mode = cfg.whitelist_mode(p.name)
            in_front = p.pid == state.foreground.pid
            cells[0].configure(text=str(p.pid))
            cells[1].configure(text=(p.name[:30] + ("  (in front)" if in_front else "") +
                                     ("  [protected]" if protected else "  [always]" if mode == me.WHITELIST_ALWAYS else
                                      "  [trim only]" if mode == me.WHITELIST_TRIM_ONLY else "")))
            cells[2].configure(text="%7.0f MB" % (p.private_ws / me.MB))
            cells[3].configure(text="%5.1f%%" % p.cpu_percent)
            state_off = "disabled" if protected else "normal"
            trim.configure(state=state_off, command=lambda pid=p.pid: self.app.engine.commands.put(("trim", pid)))
            lower.configure(state=state_off, text="Restore priority" if p.pid in state.lowered else "Lower priority",
                            command=lambda pid=p.pid: self.app.engine.commands.put(("lower", pid)))
            wl.configure(state=state_off, text="Unlist" if mode else "Whitelist",
                         command=lambda n=p.name, m=mode: (cfg.set_whitelist(n, None if m else me.WHITELIST_ALWAYS), self.refresh(force=True)))

    # ------------------------------------------------------------ Whitelist tab
    def _build_whitelist(self, tab) -> None:
        ctk = self.ctk
        ctk.CTkLabel(tab, text="Always = never trimmed, deprioritised or closed.   Trim only = protected while in front; in the "
                               "background its idle memory may be trimmed, nothing else.\nWindows, drivers, security software "
                               "and anti-cheat are always protected and don't need to be listed.",
                     font=self.small, text_color=("gray40", "gray65"), justify="left", wraplength=900).pack(anchor="w", padx=6, pady=(2, 6))
        add = ctk.CTkFrame(tab, fg_color="transparent")
        add.pack(fill="x", padx=4, pady=4)
        self.wl_entry = ctk.CTkEntry(add, placeholder_text="process name, e.g. discord.exe", width=320)
        self.wl_entry.pack(side="left", padx=(0, 8))
        self.wl_entry.bind("<Return>", lambda e: self._add_whitelist())
        ctk.CTkButton(add, text="Add", width=80, command=self._add_whitelist).pack(side="left")
        self.wl_frame = ctk.CTkScrollableFrame(tab, corner_radius=10)
        self.wl_frame.pack(fill="both", expand=True, padx=4, pady=6)

    def _add_whitelist(self) -> None:
        name = self.wl_entry.get().strip().lower()
        if name:
            if not name.endswith(".exe"):
                name += ".exe"
            self.app.config.set_whitelist(name, me.WHITELIST_ALWAYS)
            self.wl_entry.delete(0, "end")
            self.rebuild_whitelist()

    def rebuild_whitelist(self) -> None:
        ctk = self.ctk
        for w in self.wl_frame.winfo_children():
            w.destroy()
        cfg = self.app.config
        for name, mode in sorted(cfg.get("whitelist").items()):
            row = ctk.CTkFrame(self.wl_frame, fg_color="transparent")
            row.pack(fill="x", pady=3)
            ctk.CTkLabel(row, text=name, width=280, anchor="w", font=self.mono).pack(side="left", padx=6)
            seg = ctk.CTkSegmentedButton(row, values=["Always", "Trim only"],
                                         command=lambda v, n=name: cfg.set_whitelist(n, me.WHITELIST_ALWAYS if v == "Always" else me.WHITELIST_TRIM_ONLY))
            seg.set("Always" if mode == me.WHITELIST_ALWAYS else "Trim only")
            seg.pack(side="left", padx=6)
            ctk.CTkButton(row, text="Remove", width=80, fg_color=("gray70", "gray30"),
                          command=lambda n=name: (cfg.set_whitelist(n, None), self.rebuild_whitelist())).pack(side="left", padx=6)

    # ------------------------------------------------------------ Settings tab
    def _build_settings(self, tab) -> None:
        ctk = self.ctk
        cfg = self.app.config
        frame = ctk.CTkScrollableFrame(tab, fg_color="transparent")
        frame.pack(fill="both", expand=True)

        def slider(key, label, lo, hi):
            row = ctk.CTkFrame(frame, fg_color="transparent")
            row.pack(fill="x", pady=4)
            ctk.CTkLabel(row, text=label, width=330, anchor="w").pack(side="left", padx=6)
            val = ctk.CTkLabel(row, text="%d%%" % cfg.get(key), width=50)
            s = ctk.CTkSlider(row, from_=lo, to=hi, number_of_steps=hi - lo, width=320,
                              command=lambda v, k=key, l=val: (l.configure(text="%d%%" % int(v)), cfg.set(k, int(v))))
            s.set(cfg.get(key))
            s.pack(side="left", padx=6)
            val.pack(side="left")

        def switch(key, label, on_change=None):
            var = ctk.BooleanVar(value=bool(cfg.get(key)))

            def changed():
                cfg.set(key, bool(var.get()))
                if on_change:
                    on_change(bool(var.get()), var)
            ctk.CTkSwitch(frame, text=label, variable=var, command=changed).pack(anchor="w", padx=8, pady=5)

        ctk.CTkLabel(frame, text="Thresholds", font=ctk.CTkFont(size=14, weight="bold")).pack(anchor="w", padx=6, pady=(4, 2))
        slider("tier1_ram", "Tier 1 (soft): trim background apps at RAM", 50, 95)
        slider("tier1_commit", "Tier 1 (soft): ...or at commit charge", 50, 98)
        slider("tier2_ram", "Tier 2 (heavy): flush standby + lower priority at RAM", 60, 97)
        slider("tier3_ram", "Tier 3 (freeze risk): alert at RAM", 70, 99)
        slider("tier3_commit", "Tier 3 (freeze risk): ...or at commit charge", 70, 99)

        ctk.CTkLabel(frame, text="Behaviour", font=ctk.CTkFont(size=14, weight="bold")).pack(anchor="w", padx=6, pady=(12, 2))
        switch("tier1_enabled", "Tier 1: trim background apps")
        switch("tier2_flush_standby", "Tier 2: flush the standby list (needs administrator)")
        switch("tier2_lower_priority", "Tier 2: lower CPU/IO priority of big background apps")
        switch("tier3_alerts", "Tier 3: toast alert with action buttons")
        switch("game_protection", "Game protection: pause Tiers 1-2 while a full-screen game or focus app is in front")

        def theme_changed(on, _var):
            mode = "dark" if on else "light"
            cfg.set("theme", mode)
            ctk.set_appearance_mode(mode)

        var = ctk.BooleanVar(value=cfg.get("theme") == "dark")
        ctk.CTkSwitch(frame, text="Dark mode", variable=var, command=lambda: theme_changed(var.get(), var)).pack(anchor="w", padx=8, pady=5)

        def startup_changed(on, v):
            err = set_startup(on)
            if err:
                v.set(not on)
                cfg.set("run_on_startup", not on)
                self.startup_note.configure(text=err)
            else:
                self.startup_note.configure(text="Starts with Windows (scheduled task, no UAC prompt)." if on else "Won't start with Windows.")

        cfg.set("run_on_startup", startup_enabled())
        switch("run_on_startup", "Run on Windows startup", startup_changed)
        self.startup_note = ctk.CTkLabel(frame, text="", font=self.small, text_color=("gray40", "gray65"))
        self.startup_note.pack(anchor="w", padx=8)

        admin = self.app.engine.snapshot().admin
        ctk.CTkLabel(frame, text=("Running as administrator: all features available." if admin else
                                  "Not running as administrator: standby flush and protected apps are unavailable."),
                     font=self.small, text_color=("gray40", "gray65")).pack(anchor="w", padx=8, pady=(12, 0))
        ctk.CTkButton(frame, text="Open data folder", width=150, fg_color=("gray70", "gray30"),
                      command=lambda: os.startfile(str(DATA_DIR)) if IS_WINDOWS else None).pack(anchor="w", padx=8, pady=10)

    # ------------------------------------------------------------ Last Freeze tab
    def _build_freeze(self, tab) -> None:
        ctk = self.ctk
        bar = ctk.CTkFrame(tab, fg_color="transparent")
        bar.pack(fill="x", padx=4, pady=(2, 6))
        self.freeze_title = ctk.CTkLabel(bar, text="", font=ctk.CTkFont(size=14, weight="bold"))
        self.freeze_title.pack(side="left", padx=4)
        ctk.CTkButton(bar, text="Live buffer (last 60 s)", width=170, fg_color=("gray70", "gray30"),
                      command=lambda: self.show_freeze(prefer_saved=False)).pack(side="right", padx=4)
        ctk.CTkButton(bar, text="Last freeze", width=120, command=lambda: self.show_freeze(prefer_saved=True)).pack(side="right", padx=4)
        self.freeze_box = ctk.CTkTextbox(tab, font=self.mono, wrap="none")
        self.freeze_box.pack(fill="both", expand=True, padx=4, pady=4)

    def show_freeze(self, prefer_saved: bool) -> None:
        record = load_last_freeze() if prefer_saved else None
        if record:
            self.freeze_title.configure(text="Snapshot saved from the last freeze / forced restart")
        else:
            record = load_current()
            self.freeze_title.configure(text=("No freeze recorded yet. Showing the live buffer." if prefer_saved
                                              else "Live buffer: the last 60 seconds"))
        text = format_report(record) if record else "Nothing recorded yet. Snapshots are written every 10 seconds."
        self.freeze_box.configure(state="normal")
        self.freeze_box.delete("1.0", "end")
        self.freeze_box.insert("1.0", text)
        self.freeze_box.configure(state="disabled")

    # ------------------------------------------------------------ periodic refresh
    def refresh(self, force: bool = False) -> None:
        if not self._alive:
            return
        state = self.app.engine.snapshot()
        m = state.metrics
        cfg = self.app.config
        tier_names = {0: "Normal", 1: "Tier 1: trimming", 2: "Tier 2: heavy pressure", 3: "Tier 3: freeze risk"}
        status = tier_names[state.tier]
        if state.paused_until > time.time():
            status += "  |  paused"
        if state.foreground.protect:
            status += "  |  game protection: %s" % (state.foreground.name or "full screen")
        self.status.configure(text=status, fg_color=("gray85", "gray20") if state.tier == 0 else
                              {1: "#a16207", 2: "#c2410c", 3: "#b91c1c"}[state.tier], text_color=("gray10", "gray90") if state.tier == 0 else "white")

        if m.ram_total:
            self._card("used", "%.1f GB" % (m.ram_used / me.GB), "of %.1f GB usable" % (m.ram_total / me.GB))
            self._card("pct", "%.0f%%" % m.ram_percent, "alert at %d%%" % cfg.get("tier3_ram"))
            self._card("avail", "%s MB" % format(int(m.ram_available / me.MB), ","), "free for new work")
            self._card("cached", me.fmt_bytes(m.lists.cached), "standby %s + modified %s" % (me.fmt_bytes(m.lists.standby), me.fmt_bytes(m.lists.modified)))
            self._card("commit", "%.0f%%" % m.commit_percent, "%.1f of %.1f GB promised" % (m.commit_used / me.GB, m.commit_limit / me.GB))
            self._card("pagefile", "%.0f%%" % m.pagefile_percent, "of %.1f GB pagefile" % (m.pagefile_total / me.GB) if m.pagefile_total else "no pagefile")
            hot_c, hot_g = cfg.get("cpu_hot"), cfg.get("gpu_hot")
            if m.sensors_ok:
                self._card("cputemp", "%d°C" % m.cpu_temp if m.cpu_temp > 0 else "n/a", "limit alert at %d°C" % hot_c,
                           self._color(m.cpu_temp, hot_c - 15, hot_c - 5, hot_c))
                self._card("gputemp", "%d°C" % m.gpu_temp if m.gpu_temp > 0 else ("off" if m.gpu_mode == "Eco" else "asleep"),
                           "limit alert at %d°C" % hot_g if m.gpu_temp > 0 else "wakes for games",
                           self._color(m.gpu_temp, hot_g - 15, hot_g - 5, hot_g) if m.gpu_temp > 0 else None)
                self._card("fans", "%s / %s" % (m.cpu_fan if m.cpu_fan >= 0 else "-", m.gpu_fan if m.gpu_fan >= 0 else "-"), "rpm (approx.)")
                self._card("gpumode", m.gpu_mode, "set in G-Helper")
            else:
                for k in ("cputemp", "gputemp", "fans", "gpumode"):
                    self._card(k, "n/a", "needs ASUS System Control Interface")
            self._card("cpuload", "%.0f%%" % m.cpu_percent, "all cores")
            self._card("battery", "%d%%" % m.battery if m.battery >= 0 else "n/a", "plugged in" if m.plugged else "on battery")
            self.comp_bar.set(m.lists)
            self.comp_legend.set(m.lists)
            self.comp_label.configure(text="How RAM is split" + ("" if m.lists.exact else "  (estimate: exact numbers need administrator)"))
            self.ram_bar.set(min(1.0, m.ram_percent / 100))
            self.commit_bar.set(min(1.0, m.commit_percent / 100))
            self.ram_bar.configure(progress_color=self._color(m.ram_percent, cfg.get("tier1_ram"), cfg.get("tier2_ram"), cfg.get("tier3_ram")))
            self.commit_bar.configure(progress_color=self._color(m.commit_percent, cfg.get("tier1_commit"), cfg.get("tier3_commit") - 4, cfg.get("tier3_commit")))
            self.ram_bar_label.configure(text="Physical RAM  %.0f%%" % m.ram_percent)
            self.commit_bar_label.configure(text="Commit charge (RAM + pagefile)  %.0f%%" % m.commit_percent)
        self.pause_btn.configure(text="Resume" if state.paused_until > time.time() else "Pause 30 min")
        self.flush_btn.configure(state="normal" if state.admin else "disabled")

        key = tuple((a.time, a.text) for a in state.actions[:15])
        if key != self._actions_key or force:
            self._actions_key = key
            text = "\n".join("%s  %s%s" % (time.strftime("%H:%M:%S", time.localtime(a.time)), "[T%d] " % a.tier if a.tier else "", a.text)
                             for a in state.actions[:15]) or "Nothing done yet. The watchdog only acts when memory gets tight."
            self.actions_box.configure(state="normal")
            self.actions_box.delete("1.0", "end")
            self.actions_box.insert("1.0", text)
            self.actions_box.configure(state="disabled")

        if self.tabs.get() == "Processes" or force:
            self._fill_processes(state)
        self.win.after(2000, self.refresh)

    def _card(self, key, value, sub, color=None):
        v, s = self.cards[key]
        v.configure(text=value, text_color=color or ("gray10", "gray92"))
        s.configure(text=sub)

    @staticmethod
    def _color(pct, t1, t2, t3):
        if pct >= t3:
            return "#dc2626"
        if pct >= t2:
            return "#ea580c"
        if pct >= t1:
            return "#d97706"
        return "#16a34a"


# =============================================================================

def main() -> None:
    parser = argparse.ArgumentParser(description=me.APP_TITLE)
    parser.add_argument("--tray", action="store_true", help="start hidden in the system tray")
    parser.add_argument("--no-tray", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--startup", choices=["on", "off"], help="turn start with Windows on/off and exit (used by the installers)")
    parser.add_argument("url", nargs="?", help=argparse.SUPPRESS)   # g14memguard://... when used as the relay in dev mode
    args = parser.parse_args()

    DATA_DIR.mkdir(parents=True, exist_ok=True)
    setup_logging()

    if args.startup:
        err = set_startup(args.startup == "on")
        if err:
            log.error(err)
            print(err)
        sys.exit(1 if err else 0)
    if args.url:
        if not send_to_running(args.url):
            log.info("relay: no running instance for %s", args.url)
        return
    if send_to_running("open" if not args.tray else "noop"):
        return   # already running: it opened its window
    if IS_WINDOWS and not args.tray and not me.is_admin() and startup_enabled():
        # Opened from a normal shortcut: start the administrator copy through the
        # start-up task (no UAC prompt), then ask it to open its window.
        subprocess.run(["schtasks", "/Run", "/TN", TASK_NAME], capture_output=True, creationflags=0x08000000)
        for _ in range(60):
            time.sleep(0.25)
            if send_to_running("open"):
                return

    app = App(start_hidden=args.tray, use_tray=not args.no_tray)
    log.info("started (admin=%s)", me.is_admin())
    try:
        app.run()
    finally:
        try:
            app.engine.stop()
            app.blackbox.end_session()
        except Exception:
            pass


if __name__ == "__main__":
    main()
