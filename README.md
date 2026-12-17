<<<<<<< HEAD
# G14 Memory Guard Pro

A tray utility for the ASUS ROG Zephyrus G14 2024 (GA403UV, 16 GB). It watches physical RAM, commit charge, CPU and GPU temperatures, fans, GPU mode and battery. It steps in before memory pressure turns into stutters, stalls or app crashes. It never kills games, never caps FPS, and has no bloat.

## Install

Double-click **G14_Memory_Guard_Setup.exe** and click **Next → Next → Install → Finish**.

- **Welcome:** what the app does.
- **Components:** the app (required), a desktop shortcut, and *Start with Windows (recommended)*.
- **Folder:** defaults to `%LOCALAPPDATA%\Programs\G14MemoryGuard`.
- **Install:** a progress bar while it finds your Python, creates a private environment and installs the bundled packages **offline**. Nothing is downloaded.
- **Finish:** tick *Start G14 Memory Guard Pro now*.

Python 3.11 or newer must already be on the PC (3.12 or 3.13 is ideal). If it isn't, setup offers to install Python 3.12 with winget.

Because the setup isn't code-signed, Windows may show *"Windows protected your PC"*. Click **More info → Run anyway**.

**Uninstall:** Settings → Apps → Installed apps → *G14 Memory Guard Pro* → Uninstall.

## Running it from VS Code instead

The error `ModuleNotFoundError: No module named 'psutil'` means the Python that VS Code is using doesn't have the packages yet. In the VS Code terminal run:

    py -m pip install -r requirements.txt

then press Run again. Alternatively, after running the setup, pick the installed environment as the interpreter: *Python: Select Interpreter* → `%LOCALAPPDATA%\Programs\G14MemoryGuard\.venv\Scripts\python.exe`.

## Files

| File | What it is |
|---|---|
| `G14_Memory_Guard_Setup.exe` | The installer wizard (everything bundled). |
| `memory_engine.py` | Windows API layer and the 3-tier watchdog. |
| `sensors.py` | CPU/GPU temperatures, fans and GPU mode read from the ASUS firmware, plus battery. Read-only, the same method G-Helper uses. |
| `blackbox.py` | Rolling 60-second recorder and freeze detection after a reboot. |
| `app.py` | Dashboard, tray icon, toasts and start-with-Windows handling. |
| `quick_panel.py` | The compact G-Helper-style panel that opens from the tray icon. |
| `action_relay.py` | Tiny helper that toast buttons call. |
| `advanced\make_setup.py` | Rebuilds the Setup.exe with NSIS (see below). |

## Quick panel (G-Helper style)

**Left-click the tray icon.** A compact panel pops up above the clock. Click anywhere else, or press Esc, to hide it.

- **RAM at a glance:** a big % figure, GB in use, **total cached** and free, and a commit-charge bar.
- **How RAM is split:** a Task-Manager-style colour bar showing:
  - **In use:** apps and Windows
  - **Modified:** changed data waiting to be saved
  - **Standby cache:** old file data kept in case it's needed again, instantly reusable
  - **Free**

  The exact figures need administrator rights, which the installed app has; otherwise it shows an estimate and says so.
- **Free RAM now:** trims idle memory from background apps and flushes the standby cache. Your game and whatever app is in front are never touched. Afterwards the **Last cleanup** card shows a before / after / change table for In use, Modified, Standby cache and Free, how much was trimmed from which apps (e.g. "brave 635 MB, Discord 317 MB"), and how much standby cache was flushed.
- **Trim apps / Flush standby:** each action on its own.
- **Mode tiles:**
  - **Relaxed:** auto-trims at 85% RAM.
  - **Balanced:** auto-trims at 75% RAM. The default, recommended for 16 GB.
  - **Aggressive:** auto-trims at 65% RAM and trims more often.
- **Top apps / Last cleanup** (switch between them): the top 5 apps with their own Trim buttons, or the report of the last cleanup.
- **Switches:** Auto-trim and Game protection.
- **Footer:** CPU and GPU temperatures, fans, battery and status.

Right-click the tray icon for the menu: Quick panel, Dashboard, Free RAM now, pause, exit.

Why *Modified* can go up right after a cleanup: trimmed app data first moves to the Modified list while Windows saves it to the pagefile. It then turns into free memory by itself. The real gain shows up under **Free**.

## Dashboard

- **Memory:** RAM used, % used, available, cached/standby, commit charge and pagefile, with bars that change colour at each tier.
- **System:** CPU temperature, GPU temperature (shows "asleep" when the RTX 4060 is off in Standard mode), fans, CPU load, GPU mode and battery.
- **Processes:** the top 12 apps by memory, with Trim, Lower priority and Whitelist buttons.
- **Last Freeze:** what memory, temperatures and the top apps were doing in the 60 seconds before a forced restart, with a plain-language verdict.

**Heat alert:** a short toast if the CPU stays at 95 °C or the GPU at 87 °C for 60 seconds, at most once every 30 minutes. The thresholds are in Settings and `config.json`.

## What each tier does

The watchdog polls every 2 seconds.

| Tier | Default trigger | Action |
|---|---|---|
| 1 Soft | RAM ≥ 75% or commit ≥ 80% | Trims the working sets (`EmptyWorkingSet`) of background apps using more than 150 MB. The same app isn't trimmed again for 3 minutes. The foreground app and its child processes are never touched. |
| 2 Heavy | RAM ≥ 85% | Flushes the standby list (`NtSetSystemInformation`, at most every 5 minutes, needs admin). Drops CPU and I/O priority to *below normal* for background apps over 500 MB. Priority is restored automatically when pressure falls or the app comes to the front. |
| 3 Freeze risk | RAM ≥ 92% or commit ≥ 92% | Shows a toast naming the app that grew fastest in the last minute, with **Trim background apps** and **Close <app>** buttons. "Close" first asks the app to close normally, like clicking X, and only ends it if it doesn't respond within 8 seconds. |

**Game protection:** while a full-screen game (detected with `SHQueryUserNotificationState` plus a borderless-window check) or a focus app (Premiere, FL Studio, VS Code and so on) is in front, Tiers 1 and 2 pause, because trimming can cause hitches on a 120 Hz screen. Only the Tier 3 alert remains, and it changes nothing by itself.

**Always protected, not editable:** Windows core processes, drivers (NVIDIA, AMD, ASUS), Defender, and **anti-cheat** (EasyAntiCheat, BattlEye, Vanguard, FACEIT and others). Opening handles to anti-cheat processes can get a game account flagged. Session-0 services are also left alone.

**Whitelist** (in `config.json`, toggled from the UI):
- **Always:** never trimmed, deprioritised or closed.
- **Trim only:** protected while in front; in the background only its idle memory may be trimmed. Brave uses this by default.

## Honest limits (please read)

- **Trimming and standby flushing don't lower commit charge.** Trimming moves idle pages out of RAM, and the standby list is already reusable memory. If **commit** hits its limit, the only fixes are a larger pagefile or closing an app. The dashboard shows how your pagefile is configured and warns you if it's turned off or capped too low. *System managed size* is the right setting for a 16 GB laptop.
- Trimmed apps page their memory back in when they're used again, which can cause a brief hitch. The cooldowns and game protection exist to keep that out of your way.
- **Not every freeze is a memory freeze.** The black box tells you which kind you had. If RAM and commit were normal right before a freeze, the cause is drivers, heat or hardware, and this tool can't fix that.

## Last Freeze Snapshot

Every 10 seconds the app writes the last 60 seconds to `%LOCALAPPDATA%\G14MemoryGuard\blackbox.json`. The file is flushed to disk so it survives a hard power-off.

When the app next starts, it checks two things: whether its previous session didn't end cleanly, and whether Windows logged an unexpected shutdown (Kernel-Power 41 / EventLog 6008) after the last snapshot. If both are true, it saves the buffer as `last_freeze.json`, shows a toast, and fills the **Last Freeze** tab with a plain-language verdict.

## Resource use

With the window closed it's a tray icon and one watchdog thread. Each poll is one `NtQuerySystemInformation` call plus one `GetPerformanceInfo` call. The dashboard is built when you open it and destroyed when you close it, and the app then hands its idle memory back to Windows. In testing the tray-only footprint was about 35–40 MB with near-zero CPU. Actual Windows numbers depend on the Python and Tk build.

## Start with Windows

The setup's **Start with Windows** option, or the switch in Settings, creates a scheduled task named *G14 Memory Guard* that runs at sign-in with highest privileges. This avoids a UAC prompt every boot, which a Run-key entry would cause for an admin app.

## Building the setup yourself (optional)

1. Install NSIS 3 (nsis.sourceforge.io).
2. Download the Windows packages into a `wheels` folder:
   `py -m pip download --only-binary=:all: --platform win_amd64 --python-version 3.12 -d wheels -r requirements.txt`. Repeat with 3.11, 3.13 and 3.14 to support those versions too.
3. Run `py advanced\make_setup.py`.

## Antivirus false positives

Unsigned installers are sometimes flagged by antivirus heuristics. If that happens, report it to Microsoft as a false positive (microsoft.com/wdsi/filesubmission). Don't turn off your antivirus.

## Data files

All in `%LOCALAPPDATA%\G14MemoryGuard\`: `config.json`, `blackbox.json`, `last_freeze.json`, `guard.log` (rotating), `ipc.json` (local port and random token for toast buttons), `icon.png`.

## Uninstall

Use Windows Settings → Apps → *G14 Memory Guard Pro* → Uninstall. This stops the app, removes the start-up task, shortcuts and program folder, and asks whether to delete your settings and logs as well.
=======
# G14 Guardian v2

A small tray app for the ASUS ROG Zephyrus G14 2024. It watches heat, freezes, drivers and security. It turns each problem into a card on a **Fix list** that explains what happened and what to do, and it stays quiet otherwise.

It **never changes anything by itself**. Buttons only open the right settings page, website or folder for you.

## Install / update

1. Right-click the tray icon → **Exit** (if the old version is running).
2. Unzip over your old folder (or into a new folder).
3. Double-click **build.bat**. If Windows shows "Windows protected your PC", click More info → Run anyway.

Your settings, saved key and logs carry over.

## What's new in v2

**Pop-ups are rare and short.** A small box shows for 3 seconds in the corner and never steals focus from a game. Nothing goes into the Windows notification centre. You only get one for:
- heat at the limit, fans stopped, or time for a break (at most once every 30 minutes)
- security: antivirus switched off, a threat still on the PC, a new or suspicious program set to start with Windows, or a fake-looking link you copied
- freezes: one reminder every 10 hours while the freeze card is still open

While a full-screen game is running, everything except heat warnings waits until you exit. You can pause all pop-ups for 2 hours from the tray menu.

**Fix list.** Every problem becomes one card. Repeats update the same card instead of piling up. Each card has:
- **Show me the fix**: numbered steps, in order
- buttons that open the right place (G-Helper, Windows Security, Startup apps, driver settings, DDU, and so on)
- **Ask AI**, **Fixed it**, **Remind me in 10 h** and **Not a problem**

Cards close themselves when a problem stops happening. For example, the freeze card closes after 7 days with no freezes.

**Security page:**
- **Link and message checker.** Paste a link or a whole suspicious message. It spots look-alike sites (instagrarn.com, instagram.com.verify-login.xyz), fake letters from other alphabets, @ tricks, short links and scam domain endings. Links you copy anywhere are checked automatically; you only hear about it if one looks fake.
- **Antivirus status and threat history.** It explains each threat in plain words (password stealer, miner, crack tool and so on) and highlights anything you **allowed**.
- **Programs that start with Windows,** with suspicious entries flagged. Examples: files in Temp or random AppData folders, hidden or encoded PowerShell, scripts.
- **"If an account was hacked" checklist.**

**Assistant works with your Gemini key.** Paste a Gemini (AIza...), OpenAI (sk-...) or Claude (sk-ant-...) key; the app works out which one it is. Answers appear word by word as they're written, and there's a **Stop** button. If Google retires a Gemini model, the app picks the current one by itself. Free Gemini keys come from aistudio.google.com → API keys.

**Windows errors page.** Each freeze is now one line saying when it actually went down and when it came back, instead of two confusing entries.

## Settings (tray → Edit settings)

| Setting | Default | What it does |
|---|---|---|
| ToastSeconds | 3 | how long pop-ups stay |
| HeatPopups | true | heat / fan / break pop-ups |
| SecurityPopups | true | security pop-ups |
| FreezeReminderHours | 10 | reminder interval while freezes are unresolved (0 = off) |
| QuietWhileGaming | true | hold non-heat pop-ups during full-screen games |
| WatchCopiedLinks | true | check copied links locally |
| GeminiModel | gemini-2.5-flash | updated automatically if retired |

## Privacy

Sensor data, the Fix list and security findings are only sent to the AI when you ask a question. Copied links are checked on the laptop and never sent anywhere. With a free Gemini key, Google may use requests to improve its models, so don't paste passwords into the assistant.

## Uninstall

Tray → turn off Start with Windows → Exit. Then delete the folder and `%LOCALAPPDATA%\G14Guardian`.
>>>>>>> a7678e57913ebd21ff0979b6f37ee5d1ec3f948d
