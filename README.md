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
