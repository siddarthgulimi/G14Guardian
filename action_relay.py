"""
action_relay.py - built as G14MemGuardAction.exe (no admin, no window).

Windows runs it when you click a button on a G14 Memory Guard toast
(g14memguard://trim-all, g14memguard://kill/<pid>/<id>, ...). It hands the
command to the running app over localhost and exits. Because it doesn't need
administrator rights, clicking a toast button never shows a UAC prompt.
"""
import json
import os
import socket
import sys
from pathlib import Path

DATA_DIR = Path(os.environ.get("LOCALAPPDATA") or Path.home()) / "G14MemoryGuard"


def main() -> int:
    url = sys.argv[1] if len(sys.argv) > 1 else "g14memguard://open"
    if not url.lower().startswith("g14memguard://"):
        return 2
    try:
        info = json.loads((DATA_DIR / "ipc.json").read_text(encoding="utf-8"))
        with socket.create_connection(("127.0.0.1", int(info["port"])), timeout=3) as s:
            s.sendall(json.dumps({"token": info["token"], "cmd": url}).encode("utf-8"))
            if s.recv(16) == b"ok":
                return 0
    except Exception:
        pass
    # Not running: start it (this one asks for admin) and let it open its window.
    main_exe = Path(sys.executable).with_name("G14MemoryGuard.exe")
    if getattr(sys, "frozen", False) and main_exe.exists():
        os.startfile(str(main_exe))
    return 1


if __name__ == "__main__":
    sys.exit(main())
