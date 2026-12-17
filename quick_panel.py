"""
quick_panel.py - the compact G-Helper-style panel that pops up above the tray icon.

Left-click the tray icon to open it; click anywhere else (or press Esc) and it
hides again. It shows how RAM is split (in use / modified / standby cache / free),
puts the actions one click away, and after each cleanup shows exactly what changed.
"""

from __future__ import annotations

import ctypes
import sys
import time

import memory_engine as me

IS_WINDOWS = sys.platform == "win32"
ACCENT = "#1f6aa5"
GOOD, WARM, HOT, CRIT = "#16a34a", "#d97706", "#ea580c", "#dc2626"
SUB = ("gray40", "gray62")
TEXT = ("gray10", "gray90")
TILE = ("gray86", "gray19")
TILE_HOVER = ("gray80", "gray25")

PARTS = ("in_use", "modified", "standby", "free")
PART_COLORS = {"in_use": "#3b82f6", "modified": "#f59e0b", "standby": "#a855f7", "free": "#22c55e"}
PART_LABELS = {"in_use": "In use", "modified": "Modified", "standby": "Standby cache", "free": "Free"}
PART_HELP = {
    "in_use": "memory apps and Windows are using",
    "modified": "changed data waiting to be saved to disk",
    "standby": "cached files, reusable instantly",
    "free": "completely empty",
}


def work_area():
    """(left, top, right, bottom) of the desktop above the taskbar, in physical pixels."""
    if IS_WINDOWS:
        from ctypes import wintypes
        rect = wintypes.RECT()
        if ctypes.windll.user32.SystemParametersInfoW(0x0030, 0, ctypes.byref(rect), 0):
            return rect.left, rect.top, rect.right, rect.bottom
    return None


class CompositionBar:
    """A Task-Manager-style stacked bar: in use | modified | standby | free."""

    def __init__(self, ctk, parent, height: int = 14):
        self.frame = ctk.CTkFrame(parent, height=height, corner_radius=0, fg_color=("gray75", "gray30"))
        self.segs = {k: ctk.CTkFrame(self.frame, corner_radius=0, fg_color=PART_COLORS[k], height=height) for k in PARTS}

    def set(self, ml: me.MemoryLists) -> None:
        total = float(ml.total or 1)
        x = 0.0
        for k in PARTS:
            w = getattr(ml, k) / total
            if w < 0.003:
                self.segs[k].place_forget()
                continue
            self.segs[k].place(relx=x, rely=0, relwidth=min(w, 1 - x), relheight=1)
            x += w


class Legend:
    """2 x 2 legend: coloured square, name, size."""

    def __init__(self, ctk, parent, font):
        self.frame = ctk.CTkFrame(parent, fg_color="transparent")
        self.values = {}
        for i, k in enumerate(PARTS):
            cell = ctk.CTkFrame(self.frame, fg_color="transparent")
            cell.grid(row=i // 2, column=i % 2, sticky="w", padx=(0, 10))
            ctk.CTkLabel(cell, text="■", text_color=PART_COLORS[k], font=font, width=12, height=20).pack(side="left")
            v = ctk.CTkLabel(cell, text=PART_LABELS[k], font=font, anchor="w", height=20)
            v.pack(side="left", padx=(3, 0))
            self.values[k] = v
        self.frame.grid_columnconfigure(0, weight=1)
        self.frame.grid_columnconfigure(1, weight=1)

    def set(self, ml: me.MemoryLists) -> None:
        for k in PARTS:
            self.values[k].configure(text="%s  %s" % (PART_LABELS[k], me.fmt_bytes(getattr(ml, k))))


class QuickPanel:
    WIDTH, HEIGHT = 380, 745
    TOP_APPS = 5

    def __init__(self, app):
        ctk = app.ctk
        self.app, self.ctk = app, ctk
        self._alive = True
        self._armed = False
        self._waiting_since = 0.0
        self._shown_cleanup = None
        self.win = ctk.CTkToplevel(app.root)
        self.win.title("G14 Memory Guard")
        self.win.resizable(False, False)
        if IS_WINDOWS:
            try:
                self.win.attributes("-toolwindow", True)
            except Exception:
                pass
        self.win.attributes("-topmost", True)
        self.win.protocol("WM_DELETE_WINDOW", self.close)
        self.win.bind("<Escape>", lambda e: self.close())
        self.win.bind("<FocusOut>", self._focus_out)

        self.f_title = ctk.CTkFont(size=15, weight="bold")
        self.f_big = ctk.CTkFont(size=38, weight="bold")
        self.f_sec = ctk.CTkFont(size=12, weight="bold")
        self.f_small = ctk.CTkFont(size=12)
        self.f_tiny = ctk.CTkFont(size=11)
        self.f_tile = ctk.CTkFont(size=13, weight="bold")

        body = ctk.CTkFrame(self.win, fg_color="transparent")
        body.pack(fill="both", expand=True, padx=14, pady=10)
        self._build(body)
        self._place()
        self.refresh()
        self.win.after(120, self._take_focus)

    # ------------------------------------------------------------ layout
    def _build(self, body) -> None:
        ctk = self.ctk
        head = ctk.CTkFrame(body, fg_color="transparent")
        head.pack(fill="x")
        ctk.CTkLabel(head, text="G14 Memory Guard", font=self.f_title).pack(side="left")
        ctk.CTkButton(head, text="Dashboard", width=86, height=26, fg_color=TILE, hover_color=TILE_HOVER,
                      text_color=TEXT, command=self._open_dashboard).pack(side="right")

        # RAM at a glance + composition
        ram = ctk.CTkFrame(body, corner_radius=12)
        ram.pack(fill="x", pady=(10, 8))
        row = ctk.CTkFrame(ram, fg_color="transparent")
        row.pack(fill="x", padx=14, pady=(8, 0))
        self.pct = ctk.CTkLabel(row, text="--%", font=self.f_big)
        self.pct.pack(side="left")
        info = ctk.CTkFrame(row, fg_color="transparent")
        info.pack(side="left", padx=12)
        self.used = ctk.CTkLabel(info, text="", font=self.f_sec, anchor="w", height=22)
        self.used.pack(anchor="w")
        self.cached = ctk.CTkLabel(info, text="", font=self.f_small, text_color=SUB, anchor="w", height=20)
        self.cached.pack(anchor="w")
        self.bar = CompositionBar(ctk, ram, height=14)
        self.bar.frame.pack(fill="x", padx=14, pady=(8, 4))
        self.legend = Legend(ctk, ram, self.f_tiny)
        self.legend.frame.pack(fill="x", padx=14)
        self.commit = ctk.CTkLabel(ram, text="", font=self.f_tiny, text_color=SUB, anchor="w", height=18)
        self.commit.pack(fill="x", padx=14, pady=(4, 0))
        self.exact_note = ctk.CTkLabel(ram, text="", font=self.f_tiny, text_color=SUB, anchor="w", height=16)
        self.commit_bar = ctk.CTkProgressBar(ram, height=6)
        self.commit_bar.pack(fill="x", padx=14, pady=(2, 10))
        self._note_shown = False

        # Actions
        ctk.CTkButton(body, text="Free RAM now", height=42, corner_radius=10, font=ctk.CTkFont(size=15, weight="bold"),
                      fg_color=ACCENT, command=lambda: self._run("boost")).pack(fill="x")
        self.status = ctk.CTkLabel(body, text="Trims background apps + flushes the standby cache. Never touches your game.",
                                   font=self.f_tiny, text_color=SUB, wraplength=345, justify="left", anchor="w", height=18)
        self.status.pack(fill="x", pady=(3, 2))
        small = ctk.CTkFrame(body, fg_color="transparent")
        small.pack(fill="x", pady=(2, 6))
        ctk.CTkButton(small, text="Trim apps", height=30, fg_color=TILE, hover_color=TILE_HOVER, text_color=TEXT,
                      command=lambda: self._run("trim_all")).pack(side="left", expand=True, fill="x", padx=(0, 4))
        self.flush_btn = ctk.CTkButton(small, text="Flush standby", height=30, fg_color=TILE, hover_color=TILE_HOVER,
                                       text_color=TEXT, command=lambda: self._run("flush_standby"))
        self.flush_btn.pack(side="left", expand=True, fill="x", padx=(4, 0))

        # Mode tiles
        ctk.CTkLabel(body, text="Mode", font=self.f_sec, anchor="w", height=20).pack(fill="x", pady=(2, 2))
        tiles = ctk.CTkFrame(body, fg_color="transparent")
        tiles.pack(fill="x")
        self.tiles = {}
        for i, key in enumerate(("relaxed", "balanced", "aggressive")):
            b = ctk.CTkButton(tiles, text=me.MODE_INFO[key][0], height=42, corner_radius=10, font=self.f_tile,
                              command=lambda k=key: self._set_mode(k))
            b.grid(row=0, column=i, sticky="ew", padx=(0 if i == 0 else 4, 0))
            tiles.grid_columnconfigure(i, weight=1, uniform="tiles")
            self.tiles[key] = b
        self.mode_note = ctk.CTkLabel(body, text="", font=self.f_tiny, text_color=SUB, anchor="w", height=18)
        self.mode_note.pack(fill="x", pady=(2, 6))

        # Bottom section: top apps OR last cleanup report
        self.section = ctk.CTkSegmentedButton(body, values=["Top apps", "Last cleanup"], command=self._show_section, height=26)
        self.section.pack(fill="x")
        self.section.set("Top apps")
        self.area = ctk.CTkFrame(body, corner_radius=10, height=214)
        self.area.pack(fill="x", pady=(4, 0))
        self.area.pack_propagate(False)
        self._build_apps(self.area)
        self._build_cleanup(self.area)
        self._show_section("Top apps")

        sw = ctk.CTkFrame(body, fg_color="transparent")
        sw.pack(fill="x", pady=(8, 2))
        cfg = self.app.config
        self.v_auto = ctk.BooleanVar(value=bool(cfg.get("tier1_enabled")))
        self.v_game = ctk.BooleanVar(value=bool(cfg.get("game_protection")))
        ctk.CTkSwitch(sw, text="Auto-trim", variable=self.v_auto, font=self.f_small,
                      command=lambda: cfg.set("tier1_enabled", bool(self.v_auto.get()))).pack(side="left")
        ctk.CTkSwitch(sw, text="Game protection", variable=self.v_game, font=self.f_small,
                      command=lambda: cfg.set("game_protection", bool(self.v_game.get()))).pack(side="right")
        self.footer = ctk.CTkLabel(body, text="", font=self.f_tiny, text_color=SUB, anchor="w", justify="left", wraplength=350, height=30)
        self.footer.pack(fill="x", pady=(4, 0))

    def _build_apps(self, parent) -> None:
        ctk = self.ctk
        self.apps_frame = ctk.CTkFrame(parent, fg_color="transparent")
        self.rows = []
        for i in range(self.TOP_APPS):
            name = ctk.CTkLabel(self.apps_frame, text="", anchor="w", font=self.f_small)
            mb = ctk.CTkLabel(self.apps_frame, text="", anchor="e", font=self.f_small, width=70)
            btn = ctk.CTkButton(self.apps_frame, text="Trim", width=54, height=24, fg_color=TILE, hover_color=TILE_HOVER, text_color=TEXT)
            name.grid(row=i, column=0, sticky="w", padx=(12, 4), pady=(8 if i == 0 else 2, 2))
            mb.grid(row=i, column=1, sticky="e", padx=4)
            btn.grid(row=i, column=2, padx=(4, 10))
            self.rows.append((name, mb, btn))
        self.apps_frame.grid_columnconfigure(0, weight=1)

    def _build_cleanup(self, parent) -> None:
        ctk = self.ctk
        f = self.clean_frame = ctk.CTkFrame(parent, fg_color="transparent")
        self.clean_title = ctk.CTkLabel(f, text="No cleanup yet. Click Free RAM now.", font=self.f_sec, anchor="w", height=22)
        self.clean_title.grid(row=0, column=0, columnspan=4, sticky="w", padx=12, pady=(8, 2))
        for c, h in enumerate(("", "Before", "After", "Change")):
            ctk.CTkLabel(f, text=h, font=self.f_tiny, text_color=SUB, anchor="e" if c else "w", height=18).grid(
                row=1, column=c, sticky="e" if c else "w", padx=(12 if c == 0 else 4, 12 if c == 3 else 4))
        self.clean_cells = {}
        for r, k in enumerate(PARTS):
            cells = []
            ctk.CTkLabel(f, text="■ " + PART_LABELS[k], font=self.f_tiny, text_color=PART_COLORS[k], anchor="w", height=18).grid(
                row=r + 2, column=0, sticky="w", padx=(12, 4))
            for c in range(1, 4):
                lbl = ctk.CTkLabel(f, text="", font=self.f_tiny, anchor="e", height=18)
                lbl.grid(row=r + 2, column=c, sticky="e", padx=(4, 12 if c == 3 else 4))
                cells.append(lbl)
            self.clean_cells[k] = cells
        for c in range(4):
            f.grid_columnconfigure(c, weight=1 if c == 0 else 0)
        self.clean_lines = ctk.CTkLabel(f, text="", font=self.f_tiny, anchor="w", justify="left", wraplength=318)
        self.clean_lines.grid(row=6, column=0, columnspan=4, sticky="w", padx=12, pady=(4, 6))

    def _show_section(self, name: str) -> None:
        if name == "Last cleanup":
            self.apps_frame.pack_forget()
            self.clean_frame.pack(fill="both", expand=True)
        else:
            self.clean_frame.pack_forget()
            self.apps_frame.pack(fill="both", expand=True)

    def _place(self) -> None:
        self.win.update_idletasks()
        scale = self.win._get_window_scaling() if hasattr(self.win, "_get_window_scaling") else 1.0
        wa = work_area()
        if wa is None:
            sw, sh = self.win.winfo_screenwidth(), self.win.winfo_screenheight()
            wa = (0, 0, sw, sh - int(48 * scale))
        margin, title_bar = int(12 * scale), int(32 * scale)
        height = min(self.HEIGHT, int((wa[3] - wa[1] - margin - title_bar) / scale))
        w, h = int(self.WIDTH * scale), int(height * scale)
        x = max(wa[0], wa[2] - w - margin)
        y = max(wa[1], wa[3] - h - margin - title_bar)
        self.win.geometry("%dx%d+%d+%d" % (self.WIDTH, height, x, y))

    # ------------------------------------------------------------ behaviour
    def _take_focus(self) -> None:
        try:
            self.win.lift()
            self.win.focus_force()
        except Exception:
            pass
        self.win.after(700, lambda: setattr(self, "_armed", True))

    def _focus_out(self, _event=None) -> None:
        if self._armed:
            self.win.after(200, self._maybe_hide)

    def _maybe_hide(self) -> None:
        if not self._alive:
            return
        try:
            if self.win.focus_displayof() is None:
                self.close()
        except Exception:
            self.close()

    def close(self) -> None:
        if not self._alive:
            return
        self._alive = False
        try:
            self.win.destroy()
        except Exception:
            pass
        self.app.panel_closed()

    def _open_dashboard(self) -> None:
        self.close()
        self.app.show()

    def _set_mode(self, key: str) -> None:
        self.app.config.apply_mode(key)
        self.refresh(once=True)

    def _run(self, kind: str) -> None:
        self._waiting_since = time.time()
        self.status.configure(text={"boost": "Freeing memory...", "trim_all": "Trimming background apps...",
                                    "flush_standby": "Flushing the standby cache..."}[kind], text_color=TEXT)
        self.app.engine.commands.put((kind,))

    # ------------------------------------------------------------ cleanup report
    def _fill_cleanup(self, res: me.CleanupResult) -> None:
        name = {"boost": "Free RAM now", "trim_all": "Trim apps", "flush_standby": "Flush standby"}.get(res.kind, res.kind)
        self.clean_title.configure(text="%s  -  %s" % (name, time.strftime("%H:%M:%S", time.localtime(res.finished))))
        good_when_down = {"in_use": True, "modified": True, "standby": False, "free": False}
        for k in PARTS:
            b, a = getattr(res.before, k), getattr(res.after, k)
            d = a - b
            cells = self.clean_cells[k]
            cells[0].configure(text=me.fmt_bytes(b))
            cells[1].configure(text=me.fmt_bytes(a))
            if abs(d) < 20 * me.MB:
                cells[2].configure(text="-", text_color=SUB)
            else:
                better = (d < 0) == good_when_down[k] or (k == "standby" and d < 0 and res.flushed)
                color = GOOD if better else (SUB if k in ("standby", "modified") else WARM)
                cells[2].configure(text=("+" if d > 0 else "-") + me.fmt_bytes(abs(d)), text_color=color)

        lines = []
        if res.kind != "flush_standby":
            if res.apps:
                shown = ", ".join("%s %s" % (n.replace(".exe", ""), me.fmt_bytes(b)) for n, b in res.apps[:2] if b > 0)
                more = len(res.apps) - 2
                lines.append("Trimmed %s from %d app%s%s%s" % (me.fmt_bytes(res.trimmed), len(res.apps), "" if len(res.apps) == 1 else "s",
                                                               ": " + shown if shown else "", " +%d more" % more if more > 0 else ""))
            else:
                lines.append("No background app was big enough to trim.")
        if res.flush_tried:
            lines.append("Flushed %s of standby cache." % me.fmt_bytes(max(0, -res.delta("standby"))) if res.flushed
                         else "Standby flush skipped: needs administrator rights.")
        if res.delta("modified") > 100 * me.MB:
            lines.append("Modified rises at first: it's saved to the pagefile, then becomes free.")
        if not res.after.exact:
            lines.append("Breakdown is an estimate (exact numbers need administrator).")
        self.clean_lines.configure(text="\n".join(lines))

        free_gain = res.delta("free")
        detail = res.summary().split(": ", 1)[-1]
        self.status.configure(text=detail[:1].upper() + detail[1:] + ".",
                              text_color=GOOD if free_gain > 50 * me.MB or res.trimmed > 50 * me.MB else SUB)

    # ------------------------------------------------------------ live values
    def refresh(self, once: bool = False) -> None:
        if not self._alive:
            return
        st = self.app.engine.snapshot()
        m = st.metrics
        cfg = self.app.config
        if m.ram_total:
            pct = m.ram_percent
            color = CRIT if pct >= cfg.get("tier3_ram") else HOT if pct >= cfg.get("tier2_ram") else WARM if pct >= cfg.get("tier1_ram") else GOOD
            self.pct.configure(text="%.0f%%" % pct, text_color=color)
            self.used.configure(text="%.1f of %.1f GB in use" % (m.ram_used / me.GB, m.ram_total / me.GB))
            ml = m.lists
            self.cached.configure(text="Cached %s  -  Free %s" % (me.fmt_bytes(ml.cached), me.fmt_bytes(ml.free)))
            self.bar.set(ml)
            self.legend.set(ml)
            want = not ml.exact
            if want != self._note_shown:
                self._note_shown = want
                if want:
                    self.exact_note.configure(text="Estimate: exact cache numbers need administrator")
                    self.exact_note.pack(fill="x", padx=14, before=self.commit)
                else:
                    self.exact_note.pack_forget()
            cc = m.commit_percent
            self.commit.configure(text="Commit charge %.0f%%  (%.1f of %.1f GB promised)" % (cc, m.commit_used / me.GB, m.commit_limit / me.GB))
            self.commit_bar.set(min(1.0, cc / 100))
            self.commit_bar.configure(progress_color=CRIT if cc >= cfg.get("tier3_commit") else WARM if cc >= cfg.get("tier1_commit") else GOOD)

        mode = cfg.current_mode()
        for key, b in self.tiles.items():
            on = key == mode
            b.configure(fg_color=ACCENT if on else TILE, hover_color=ACCENT if on else TILE_HOVER, text_color="white" if on else TEXT)
        self.mode_note.configure(text=me.MODE_INFO[mode][1] + "  -  auto-trim at %d%% RAM" % cfg.get("tier1_ram")
                                 if mode in me.MODE_INFO else "Custom thresholds (Dashboard > Settings)")
        self.flush_btn.configure(state="normal" if st.admin else "disabled")

        apps = [p for p in st.top if not self.app.engine.is_protected(p)][: self.TOP_APPS]
        for i, (name, mb, btn) in enumerate(self.rows):
            if i < len(apps):
                p = apps[i]
                front = p.pid == st.foreground.pid
                name.configure(text=(p.name[:24] + ("  (in front)" if front else "")))
                mb.configure(text=me.fmt_bytes(p.private_ws))
                btn.configure(state="disabled" if front else "normal",
                              command=lambda pid=p.pid: self.app.engine.commands.put(("trim", pid)))
                btn.grid()
            else:
                name.configure(text="")
                mb.configure(text="")
                btn.grid_remove()

        # A cleanup finished since we asked: show the before/after report
        res = self.app.engine.last_cleanup
        if res is not None and res is not self._shown_cleanup:
            self._shown_cleanup = res
            self._fill_cleanup(res)
            if self._waiting_since and res.finished >= self._waiting_since:
                self._waiting_since = 0.0
                self.section.set("Last cleanup")
                self._show_section("Last cleanup")

        bits = []
        if m.sensors_ok:
            bits.append("CPU %s" % ("%d°C" % m.cpu_temp if m.cpu_temp > 0 else "n/a"))
            bits.append("GPU %s" % ("%d°C" % m.gpu_temp if m.gpu_temp > 0 else ("off" if m.gpu_mode == "Eco" else "asleep")))
            if m.cpu_fan >= 0:
                bits.append("Fans %d/%d" % (m.cpu_fan, max(m.gpu_fan, 0)))
        if m.battery >= 0:
            bits.append("Battery %d%%%s" % (m.battery, " (AC)" if m.plugged else ""))
        status = {0: "All good", 1: "Tier 1: trimming", 2: "Tier 2: heavy pressure", 3: "Tier 3: freeze risk"}[st.tier]
        if st.foreground.protect:
            status += "  -  game protection on"
        self.footer.configure(text="  -  ".join(bits) + ("\n" if bits else "") + status)
        if not once:
            self.win.after(700 if self._waiting_since else 1500, self.refresh)
