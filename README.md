<p align="center"><img src="agent/PhoneBox.Agent/phonebox.ico" width="72" alt="PhoneBox icon"></p>

<h1 align="center">PhoneBox</h1>

<p align="center">
  <b>English</b> ·
  <a href="docs/README.tr.md">Türkçe</a> ·
  <a href="docs/README.de.md">Deutsch</a> ·
  <a href="docs/README.fr.md">Français</a> ·
  <a href="docs/README.es.md">Español</a> ·
  <a href="docs/README.it.md">Italiano</a> ·
  <a href="docs/README.pt.md">Português</a> ·
  <a href="docs/README.pt-BR.md">Português (Brasil)</a> ·
  <a href="docs/README.ro.md">Română</a> ·
  <a href="docs/README.nl.md">Nederlands</a> ·
  <a href="docs/README.pl.md">Polski</a> ·
  <a href="docs/README.ru.md">Русский</a> ·
  <a href="docs/README.el.md">Ελληνικά</a> ·
  <a href="docs/README.vi.md">Tiếng Việt</a> ·
  <a href="docs/README.zh.md">中文 (简体)</a> ·
  <a href="docs/README.ja.md">日本語</a> ·
  <a href="docs/README.ko.md">한국어</a> ·
  <a href="docs/README.id.md">Bahasa Indonesia</a> ·
  <a href="docs/README.th.md">ไทย</a> ·
  <a href="docs/README.uk.md">Українська</a> ·
  <a href="docs/README.hi.md">हिन्दी</a> ·
  <a href="docs/README.cs.md">Čeština</a> ·
  <a href="docs/README.ar.md">العربية</a> ·
  <a href="docs/README.zh-Hant.md">中文（繁體）</a>
</p>

<p align="center"><b>Turn an old Android phone into a desk panel for your computer.</b><br>
PC stats, AI coding sessions, music and touch controls over USB or Wi-Fi.<br>
Windows, Linux and macOS. No root, PhoneBox account or cloud service required.</p>

<p align="center">
  <a href="https://ersinkoc.github.io/phonebox/"><b>Try the live demo</b></a> ·
  <a href="https://github.com/ersinkoc/phonebox/releases/latest"><b>Download</b></a> ·
  <a href="#quick-start"><b>Quick start</b></a>
</p>

<p align="center">
  <a href="https://github.com/ersinkoc/phonebox/actions/workflows/build.yml"><img src="https://github.com/ersinkoc/phonebox/actions/workflows/build.yml/badge.svg" alt="Build status"></a>
  <a href="https://github.com/ersinkoc/phonebox/releases/latest"><img src="https://img.shields.io/github/v/release/ersinkoc/phonebox?label=release" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Windows%20%C2%B7%20Linux%20%C2%B7%20macOS-.NET%2010-512bd4" alt="Windows, Linux, macOS; .NET 10">
  <img src="https://img.shields.io/badge/Android-5%2B-3ddc84" alt="Android 5+">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT license"></a>
</p>

<p align="center"><img src="docs/hero-0.6.png" width="900" alt="PhoneBox on three phones showing automation, home and planner pages"><br>
<sub>Example layouts with demo data.</sub></p>

PhoneBox pairs a full-screen **Android app** with a small **desktop agent**. Build your panel in a browser-based
visual editor: **137 widgets**, **30 templates**, multiple pages and a live preview. Connect several phones with
their own layouts, or switch one phone between paired computers.

> **Upstream Credit & License:** This project (`phonebox-remote`) is built on top of the open-source **[PhoneBox](https://github.com/ersinkoc/phonebox)** repository by [ersinkoc](https://github.com/ersinkoc) (`MIT` License, base `v0.9.31`). All original PhoneBox widgets, panel layouts, USB/LAN sync, and MIT licensing are preserved, with major extensions below for wireless long-distance remote laptop access.

## Additions, Changes & Benefits (vs. Upstream PhoneBox)

| What Was Added / Changed | Key Implementation Files | Benefits |
|---|---|---|
| **Wireless & Long-Distance Access (No USB Required)** | `RemoteSocketHandler.cs`, `RemoteWebSocketClient.kt`, `RemoteRelayClient.cs`, `relay/server.js`, `Lan.cs` | Control your laptop from anywhere over **Wi-Fi**, **4G/5G via Tailscale WireGuard (`100.x.y.z`)**, or the optional **Node.js `wss://` Relay** fallback — no USB cable or router port-forwarding needed. |
| **Smart Auto-Connect & Self-Recovery** | `AgentLink.kt`, `RemoteAutoConnectService.kt`, `RemoteBootReceiver.kt`, `RemoteControlTile.kt`, `TailscaleWatchdogService.cs` | Probes saved LAN/hotspot and Tailscale IPs in parallel (`orderHostsWithLanReachability`) to pick fast local Wi-Fi first and fail over to Tailscale when away; stays connected across network changes and phone reboots, adds **Auto-Pair** + **Open directly to Remote** + Quick Settings tile, and runs a Windows `10s–30s` `TailscaleWatchdogService` (`tailscale up --unattended`) plus 1-tap **Start Tailscale VPN / Always-On VPN** guidance. |
| **Vacation Mode: Live Screen, Cursor Trackpad & Keep-Awake** | `RemoteDesktopService.cs`, `KeepAwakeService.cs`, `KeySender.cs`, `RemoteControlActivity.kt` | Prevents automatic Windows Sleep while plugged in (while letting the screen turn off), streams DPI-aware JPEG desktop previews with a cursor overlay + **Zoom 2.5x**, adds a precision **Cursor Trackpad**, **← ↑ ↓ →** fine nudge buttons, **Left / 2x / R-Click / Hold Drag**, text typing & special keys, and **2-step confirmed Restart / Shutdown**. |
| **Tailscale Mobile MTU Reliability Fix** | `RemoteSocketHandler.cs`, `RemoteWebSocketClient.kt`, `RemoteControlActivity.kt` | Splits large WebSocket frames (`> 820` bytes server→phone, `> 760` bytes phone→server via RFC 6455 continuation chunks) and adapts Live Screen resolution (`560px–600px` on Tailscale vs `800px` on Wi-Fi) so mobile carrier IPv6 CLAT MTU ceilings never drop Live Screen frames. |
| **Remote Laptop AI Access & All-AI Quotas** | `RemoteAiService.cs`, `remote_ai.py`, `QuotaMonitor.cs`, `settings.html`, `widgets.json` | Ask multi-turn questions (`conversationId` + **New Chat**) to **Antigravity**, **Ollama**, **Claude**, **Codex**, or **Gemini** from your phone (read-only by default; file writes gated by a Settings switch + 2-step phone confirmation), plus configurable quota tracking across all AI providers. |
| **Phone App Launcher & Accessibility / Screen Stream** | `AppLauncherManager.kt`, `PhoneAccessibilityService.kt`, `PhoneScreenStreamService.kt`, `WindowsAppLauncher.cs` | Search and launch installed Android apps, trigger accessibility tap/swipe/screen-read gestures, or stream on-demand phone screen frames to your laptop dashboard. |
| **Security & Custom Build Update Protection** | `EnvConfig.cs`, `RemoteAuditLogger.cs`, `RemoteCommandService.cs`, `UpdateService.cs`, `Program.cs` | Enforces per-device Bearer token auth + pinned ECDSA TLS, blocks unsafe shell chaining/raw shells, requires 60s device-matched confirmation for destructive commands, redacts typed text in `remote-actions.log`, and disables upstream `ersinkoc/phonebox` overwrites so custom features cannot be wiped out. |

See [Wireless Remote Control, Tailscale & Long-Distance Access](#wireless-remote-control-tailscale--long-distance-access) below for architecture details, `.env` setup, and verification steps.

## What you can do

| Use it for | What appears on the phone |
|---|---|
| **PC monitoring** | CPU, GPU, RAM, disks, network and ping; charts, GPU details and process controls |
| **AI coding** | Claude, Codex and Antigravity quotas, reset times and burn-rate forecasts; local Claude Code, Codex and OpenCode sessions (native and inside WSL); GitHub reviews and CI status |
| **Touch controls** | App and URL shortcuts, key combinations and macros; application audio, microphone, media, OBS and system controls through [Control Deck](docs/CONTROL-DECK.md) |
| **Everyday use** | Now Playing, internet radio, clocks, weather, calendars, notes, checklists, pomodoro and timers |
| **Automation** | Webhook values and notifications, Home Assistant controls and rules that react to activity on the computer |

Tap an AI session for its model, timing and token details. Opt in to Codex, Claude Code or OpenCode permission prompts
to answer **Allow**, **Deny** (and **Always allow** for OpenCode) from the phone. Optional
[CodexBar integration](docs/GUIDE.md#widgets) adds quota providers and a cost overview.

<p align="center"><a href="docs/tour-0.6.mp4"><img src="docs/tour-0.6.gif" width="780" alt="PhoneBox tour showing notifications, a Claude Code permission prompt and automatic page switching"></a><br>
<sub>A tour with demo data: notifications, permission prompts and automatic page switching. <a href="docs/tour-0.6.mp4">Watch the MP4</a></sub></p>

## Quick start

You need an **Android 5+ phone** (Android 6 or later recommended) and a supported computer. USB uses a data cable and USB debugging; Wi-Fi pairing
works without either. Release agents include .NET, so you do not need to install the runtime.

### 1. Install the desktop agent

**Windows 10/11 x64 or Windows 11 ARM64** — paste into a normal PowerShell window:

```powershell
irm https://raw.githubusercontent.com/ersinkoc/phonebox/main/setup.ps1 | iex
```

**Linux or macOS** — run as your own user:

```sh
curl -fsSL https://raw.githubusercontent.com/ersinkoc/phonebox/main/setup.sh | bash
```

Setup downloads the latest release, checks its SHA-256 checksum, offers missing dependencies and start-at-login,
and opens the settings at <http://127.0.0.1:8765>. It can also install the Android app over USB.
Run setup again to update or repair the installation while keeping settings and pairings.

> **Windows signing:** release agents are still unsigned: SignPath Foundation accepted PhoneBox and test signing works, and releases are signed once its release certificate is issued.
> SmartScreen or antivirus software may warn or block them. See the [code signing policy](#code-signing-policy)
> and [installation warnings](docs/SETUP.md#quick-start). USB debugging should be authorized only on computers you trust.

Read the scripts before running them: [Windows](setup.ps1) · [Linux/macOS](setup.sh).
The [installation guide](docs/SETUP.md) covers options, dependencies, install paths, troubleshooting and uninstalling.

### 2. Connect the phone

| USB | Wi-Fi only |
|---|---|
| Enable **Developer options → USB debugging**, connect a data cable and accept the phone's authorization prompt. Let setup install the app, or use **Settings → General → Install the phone app**. | Install the APK from the [latest release](https://github.com/ersinkoc/phonebox/releases/latest). Wi-Fi is off by default: open the settings page (tray icon, or `http://127.0.0.1:8765`), turn on **General → Wi-Fi & Tailscale → Let the phone connect without the USB cable**, click **Save**, then **Restart to apply** at the top. Choose **Pair a phone over Wi-Fi**, scan the pairing QR code and confirm the matching check code. |
| Wakes and opens the panel on connection; supports app updates over adb. | No adb or developer options needed; install app updates manually unless you later configure USB. |

The phone app is not in any app store; it comes only from this repository's releases. It runs on Android 5.0 and
newer. An experimental iOS companion (SwiftUI, built from source with Xcode) is documented in
[ios/PhoneBox](ios/PhoneBox/README.md); it has no releases and does not implement the Android-only panel features.

For automatic USB/Wi-Fi fallback, enable Wi-Fi and connect the phone over USB once.
[Connection details and Tailscale setup →](docs/SETUP.md#wi-fi--tailscale)

### 3. Make it yours

Open <http://127.0.0.1:8765> (or double-click the Windows tray icon). Under **Pages**, choose a template, drag and
resize widgets, then **Save**. Use **Live preview** to see unsaved edits with live data.
Swipe, tap the page dots or use the phone's volume keys to move between pages.

<details>
<summary><b>Other installation methods</b></summary>

- **Manual download:** unzip the agent for your system from the [release page](https://github.com/ersinkoc/phonebox/releases/latest)
  and run it. Install the APK on the phone. Checksums and build provenance accompany the release assets.
- **Scoop (Windows):**

  ```powershell
  scoop bucket add phonebox https://github.com/ersinkoc/phonebox
  scoop install main/adb phonebox/phonebox
  ```

- **From source:** see the [installation guide](docs/SETUP.md#other-ways-to-install) and [development guide](docs/DEVELOPMENT.md).
- **winget:** manifests are prepared in [packaging/winget](packaging/winget); see the installation guide for details.

</details>

## Pages & templates

Start with Home, System, AI quotas, Sessions, Music, Planner, Automation or a Control Deck template, then adapt the
12 × 6 grid to your phone. Portrait and landscape layouts are supported. Smart Stack puts up to 12 widgets in one slot.

| Home | AI sessions |
|---|---|
| ![Clock, weather, media and PC metrics](docs/screenshots/home.png) | ![Coding sessions and GitHub activity](docs/screenshots/work.png) |
| **System** | **Layout editor** |
| ![CPU, GPU, memory and network charts](docs/screenshots/system.png) | ![Pages and widget settings in the visual editor](docs/screenshots/settings-editor.png) |

Screenshots use demo data. [Browse the template gallery and widgets](docs/GUIDE.md#pages--templates).
Change fonts, size, spacing, corners and surfaces globally or for one page or widget with the [appearance guide](docs/APPEARANCE.md).

## Platform support

| | Windows | Linux | macOS |
|---|---|---|---|
| Release builds | x64 | x64 / ARM64, glibc | Apple silicon / Intel |
| CPU, RAM, disks, network, processes | ✓ | ✓ | ✓ |
| GPU data | Windows counters; NVIDIA via `nvidia-smi`; extra sensors via [LibreHardwareMonitor](docs/SETUP.md#librehardwaremonitor-on-windows) | NVIDIA / AMD; Intel clock | Apple silicon, when exposed by macOS |
| Media | System media sessions | `playerctl` | `nowplaying-cli`; Spotify / Music fallback |
| Volume | Native | `wpctl` / `pactl` | System output; availability varies by device |
| Agent interface | Tray icon + browser settings | Browser settings | Browser settings |

Widgets depend on the host's hardware, installed tools and permissions. Advanced Control Deck features have
[their own platform requirements](docs/CONTROL-DECK.md). Windows on ARM requires Windows 11.
Musl Linux (such as Alpine) has no release build. See the [full compatibility table](docs/SETUP.md#what-works-where).

## Documentation

| Guide | Contents |
|---|---|
| [Installation and connections](docs/SETUP.md) | Setup options, warnings, manual and source installs, USB, Wi-Fi, Tailscale, updates, uninstall and troubleshooting |
| [User guide](docs/GUIDE.md) | Template gallery, widgets, AI integrations, editor, Claude Code prompts, webhooks and automation rules |
| [Appearance](docs/APPEARANCE.md) | Fonts, surfaces, presets, inheritance and live preview |
| [Control Deck](docs/CONTROL-DECK.md) | Audio, media, OBS, shortcuts, tasks, protocols, dependencies and platform limits |
| [Discord widget](docs/DISCORD.md) | Creating the Discord application, connecting it, controls and troubleshooting |
| [Development](docs/DEVELOPMENT.md) | Architecture, local demo, builds, tests, widget sources and isolated agent runs |
| [Contributing](CONTRIBUTING.md) | Contribution scope, review expectations, privacy and required checks |
| [Changelog](CHANGELOG.md) | Release history and unreleased changes |
| [Release checklist](docs/RELEASING.md) | Maintainer build, signing and publication workflow |

The [UMIDIGI BISON extras](extras/umidigi-bison) contain the reversible, no-root tune-up used on the original development phone.

## Community add-ons

Add-ons are written and maintained by their authors. PhoneBox doesn't review or ship them. They run with your own
rights on the computer and can change PhoneBox settings through `PUT /api/settings`, so read what an add-on does
before you install it.

| Add-on | What it does | What it sends outside the PC |
|---|---|---|
| [PhoneBox Games Tab](https://github.com/lucasaz/phonebox-games-tab) (Windows) | A Games page with live FPS, cover art and play time, through the push API and a Custom HTML widget | Store / Xbox apps' package names, with the Windows display language and region, to the Microsoft Store catalog (`displaycatalog.mp.microsoft.com`); Steam games' app IDs to the Steam store (`store.steampowered.com`), for the cover address; the phone loads cover images from Microsoft's image servers and from Steam's, whose URL contains the game's Steam app ID |
| [PhoneBox for GNOME](https://github.com/Gabrielmororo180/phonebox-gnome) (Linux, GNOME) | CPU and the Claude session quota in the GNOME top bar; a click opens the panel, with page tabs, right below it. Also works as a desktop widget | Nothing of its own; the panel it opens makes the same requests as on the phone, such as the weather from `api.open-meteo.com` (see [PRIVACY.md](PRIVACY.md)) |
| [Phonebox Keyboard Addon](https://github.com/Ultraalmir/Keyboard-Addon-for-PhoneBox) (Windows) | Global keyboard shortcuts for direct page navigation, plus Next / Previous controls and a tray settings panel | Nothing; it only calls the local agent on `127.0.0.1`|

## Security & privacy

The desktop settings server listens on `127.0.0.1:8765`. USB reaches the agent through `adb reverse` on a loopback
port of its own, over TLS pinned like Wi-Fi, with a key the phone app makes and the agent reads over adb.
Optional Wi-Fi uses HTTPS on port 8766 with a pinned certificate and a paired key. Settings and pairing endpoints
stay local. The phone requests configured actions by ID; commands and integration credentials stay on the computer.

PhoneBox has no telemetry, analytics or accounts of its own. Optional widgets and integrations contact external
services for weather, quotas, GitHub and other data, and the agent checks GitHub for updates.
Supported public feeds can fall back through the agent over USB when the phone has no internet.
The [privacy policy](PRIVACY.md) lists outbound connections and how to disable them.
Read the [security details](docs/GUIDE.md#security--privacy). To report a vulnerability, follow [SECURITY.md](SECURITY.md).

## Wireless Remote Control, Tailscale & Long-Distance Access

This fork extends PhoneBox so you can control your Windows laptop from your Android phone **without a USB cable**, both on the same Wi-Fi and over mobile data / anywhere on the internet, plus per-AI quota options across **all** supported AIs (not only Codex).

### What Changed (Simple Overview)

- **No USB required:** Instead of relying on USB ADB port forwarding (`127.0.0.1`), the laptop listens over TLS on port `8766` (`.env` / LAN / Tailscale) and exposes a persistent bidirectional WebSocket at `/api/remote`. The Android app has a **Wireless-only (no USB)** mode and auto-reconnects if your Wi-Fi or mobile signal drops.
- **Reachable anywhere via Tailscale (recommended):** [Tailscale](https://tailscale.com/) creates a private encrypted WireGuard mesh network between your laptop and phone (both receive private `100.x.y.z` IPs). No router port forwarding is ever opened.
- **Optional Node.js Relay fallback (`relay/`):** If your college/campus Wi-Fi blocks peer-to-peer VPN traffic, run `relay/server.js` on any small cloud host with `wss://`. Both your laptop and your phone connect **outward** to the relay instead of opening inbound ports at home.
- **Full phone + laptop control (`RemoteControlActivity`):** Tap **Remote** from the PhoneBox overview (or **Remote Setup** if offline) to send whitelisted laptop commands and quick actions (`help`, `sysinfo`, `vol up/down`, `media play-pause`, `open-app`, `apps`, etc.), launch any installed app on your phone (`AppLauncherManager`), or optionally enable `PhoneAccessibilityService` (tap, swipe, read screen) and `PhoneScreenStreamService` (`MediaProjection` screen frames).
- **All-AI Quota Options:** Settings (`http://127.0.0.1:8765`) now includes a searchable **All AIs** card (`codex`, `claude`, `antigravity`, `grok`, `cursor`, `copilot`, `gemini`, `windsurf`, `deepseek`, `ollama`, and more) with per-AI `SourceMode`, `LivePolling`, `RefreshIntervalSec`, and `ShowInStatus`.
- **Laptop AI Access from Phone (`RemoteAiService` + `remote_ai.py`):** Open the **Laptop AI Access** card inside **Remote** on your phone to inspect active **Antigravity** and local AI sessions, or send multi-turn prompts (`conversationId` preserved automatically per device, with **New Chat** to reset) to **Antigravity** (`google-antigravity` Python SDK with optional `GEMINI_API_KEY` in `.env`), local **Ollama** (`127.0.0.1:11434`), or installed CLI tools (`claude`, `codex`, `gemini`). Runs in **read-only Q&A mode** by default (`RUN_COMMAND` is never granted to remote prompts; file edits require toggling Settings + 2-step phone confirmation).
- **Vacation Mode — Live Laptop Screen, Mouse/Keyboard & Keep-Awake (`KeepAwakeService` + `RemoteDesktopService`):**
  - **Vacation Keep-Awake (`PHONEBOX_KEEP_AWAKE=true`):** Toggle in `.env`, Settings (`http://127.0.0.1:8765`), or your phone's **Remote** screen to prevent automatic Windows Sleep while plugged in (using `SetThreadExecutionState`) while still allowing **Screen Off** to turn off the display.
  - **Live Laptop Screen, Cursor Trackpad & Input:** View DPI-accurate desktop JPEG frames with a visible Windows cursor ring (plus **Zoom 2.5x** around the cursor), glide the **Cursor Trackpad** or **← ↑ ↓ →** fine nudge buttons to aim onto tiny web links, tap or click (**Left Click**, **2x Click**, **R-Click**, **Hold Drag**), type text (plaintext redacted from `remote-actions.log`), scroll, send special keys (`Enter`, `Esc`, `Tab`, `Bksp`, `Win`, `Alt+Tab`), and trigger 2-step confirmed `Restart` or `Shutdown`. Over Tailscale, frames adaptively scale (`560px`–`600px`) and split into paced `820`-byte WebSocket chunks (with RFC 6455 continuation chunks from Android) so mobile carrier IPv6 CLAT MTU ceilings never drop live screen updates.
  - **Zero-Hassle Auto-Connect (`RemoteAutoConnectService` + `TailscaleWatchdogService` + `RemoteControlTile`):** Once paired, PhoneBox probes LAN/hotspot and Tailscale IPs in parallel (`orderHostsWithLanReachability`) to connect over local Wi-Fi/hotspot instantly when on the same network and fails over to Tailscale or Relay when away; on Windows, `TailscaleWatchdogService` checks every `10s–30s` and automatically runs `tailscale up --unattended` if Tailscale disconnects. Includes phone-reboot resume (`RemoteBootReceiver`), home-screen shortcut, Quick Settings tile, and 1-tap **Start Tailscale VPN / Enable Always-On VPN** guidance.
  - **Windows 11 Home Lock-Screen Note:** Windows Secure Desktop (`Winlogon`) blocks user-mode apps from reading the screen or injecting keystrokes while locked, and Windows 11 Home does not include an incoming RDP server. To sign into the Windows password/PIN screen after a remote reboot, pair PhoneBox with a system-service companion such as **RustDesk** (installed as a Windows Service) or **Chrome Remote Desktop**, then use PhoneBox once signed in.

### Security Guarantees

1. **Token authentication on every request:** Unauthenticated WebSocket/HTTP calls are rejected (`401` / `Denied`). Tokens live in `.env` or PhoneBox private settings — never hardcoded in source code.
2. **Encrypted traffic:** Tailscale connections are encrypted end-to-end by WireGuard plus PhoneBox's pinned ECDSA certificate (`wss://`).
3. **Whitelisted commands & 2-step confirmation:** Chaining characters (`&`, `|`, `;`, `>`, `<`, `` ` ``, `$`) and raw shells (`powershell`, `cmd`, `bash`) are blocked. Dangerous actions (`shutdown`, `restart`, `kill`, `delete`) require a 60-second device-matched confirmation prompt before running.
4. **Audit logging:** Every connection attempt, rejected token, command, confirmation, and outcome is appended to `%LOCALAPPDATA%\PhoneBox\remote-actions.log` (or `PHONEBOX_AUDIT_LOG` in `.env`) and shown in the settings dashboard.

---

### Setup Guide

#### 1. Laptop Setup

1. Copy `.env.example` to `.env` (in the repo root or `%APPDATA%\PhoneBox\.env`):
   - Leave `PHONEBOX_REMOTE_TOKEN` blank on first run to auto-generate a 256-bit random token, or paste your own strong random secret.
   - Leave `PHONEBOX_TAILSCALE_IP` blank to auto-detect `100.64.0.0/10` Tailscale + local Wi-Fi IPs, or set it explicitly.
2. Never commit `.env` or `remote-actions.log` (`.gitignore` already excludes `.env`, `.env.*`, `remote-actions.log`, and `relay/node_modules/`).
3. Start the desktop agent:
   ```powershell
   dotnet run --project agent\PhoneBox.Agent\PhoneBox.Agent.csproj
   ```
4. Open the local dashboard in your browser at `http://127.0.0.1:8765` and check the **Remote Control, Tailscale & Security** card:
   - Click **Copy Phone Pairing Config** (copies your wireless port, TLS SHA-256 fingerprint, Tailscale/LAN IPs, and token) or use a one-time pairing code.

#### 2. Tailscale Setup (Recommended for Anywhere Access)

1. Install **Tailscale** on your Windows laptop and from the Google Play Store on your Android phone.
2. Sign in to **both** devices using the same Tailscale account.
3. Verify your laptop has a `100.x.y.z` Tailscale IP (`tailscale ip -4`, or check the **Remote Control, Tailscale & Security** card at `http://127.0.0.1:8765`).
4. Do **not** forward ports on your Wi-Fi router; Tailscale handles NAT traversal privately.

#### 3. Phone App Setup (Android)

1. Build the Android APK (or use Android Studio):
   ```powershell
   cd android
   .\gradlew.bat testDebugUnitTest lintDebug assembleDebug
   ```
   Install `android\app\build\outputs\apk\debug\app-debug.apk` on your phone (if you previously installed a release-signed stock APK, uninstall it first because debug and release signing keys differ).
2. Open **PhoneBox** on your phone (no USB cable needed) -> tap **Remote Setup** (or open the overview menu and tap **Remote**).
3. Toggle **Wireless-only (no USB)** ON.
4. Tap **Tailscale / Relay Setup** and paste the pairing values from `http://127.0.0.1:8765` (Tailscale IP `100.x.y.z`, port `8766`, TLS fingerprint, and `PHONEBOX_REMOTE_TOKEN`) or enter a 6-character pairing code when on the same Wi-Fi.
5. *(Optional)* Inside the **Remote** screen:
   - Scroll to **Phone App Launcher** to search and launch any installed app on your phone.
   - Tap **Accessibility Service** to enable `PhoneAccessibilityService` in Android Settings (allows tap, swipe, and on-demand screen reading).
   - Tap **Screen Stream** to grant `MediaProjection` permission and stream compressed JPEG screen frames to the laptop dashboard.

#### 4. Optional Node.js Relay Setup (Fallback if Tailscale is Blocked)

Use this **only** if a restrictive network prevents Tailscale from connecting directly:

1. Deploy the `relay/` folder to a server/PaaS with HTTPS (`wss://`):
   ```bash
   cd relay
   cp .env.example .env   # set RELAY_TOKEN to a strong random secret
   npm install
   npm start
   ```
2. On your laptop `.env`, set `PHONEBOX_RELAY_URL=wss://your-relay.example.com`, `PHONEBOX_RELAY_ROOM=<your-room-name>`, and match `PHONEBOX_REMOTE_TOKEN` (or `RELAY_TOKEN` for relay upgrade auth).
3. In the Android app's **Tailscale / Relay Setup** dialog, enter the same **Relay URL** and **Room ID**. Both devices connect outward; no inbound laptop or router ports are opened.

---

### Test Checklist (Verify Local + Long-Distance + Security)

- [ ] **1. Same Wi-Fi wireless test (no USB):** Unplug any USB cable. Turn ON Tailscale or connect both devices to the same Wi-Fi. Open **Remote** on your phone -> status shows **Connected (`Wi-Fi` or `Tailscale`)**. Run `sysinfo` and tap `Vol +` — output appears on the phone and laptop volume changes.
- [ ] **2. Mobile Data long-distance test:** Turn **OFF** Wi-Fi on your phone so it runs purely on **4G/5G Mobile Data** (with Tailscale ON, or via the `wss://` Relay). Wait 5 seconds -> verify status automatically reconnects and shows **Connected (`Tailscale` or `Relay`)**. Run `hostname` or `apps` -> laptop responds over the internet.
- [ ] **3. Auto-reconnect test:** Toggle Airplane Mode ON for 5 seconds, then OFF. Verify phone status goes `reconnecting` -> `connected` automatically without restarting either app.
- [ ] **4. Phone controls test:** Open an app from **Phone App Launcher** on the phone (and trigger an app launch or Accessibility/Screen Stream frame from the **Remote** card at `http://127.0.0.1:8765`).
- [ ] **5. Security & Confirmation test:**
  - Sending an invalid token or connecting without Bearer auth is rejected and logged.
  - Sending `whoami && dir` or `powershell` from the phone command bar is **Denied** (`DENIED_UNSAFE_CHARS` / `DENIED_BLOCKED`).
  - Sending `shutdown` pops up a 2-step confirmation modal on the phone; tap **Cancel** -> verify laptop stays on and `%LOCALAPPDATA%\PhoneBox\remote-actions.log` records every step.
- [ ] **6. Laptop AI Access test:**
  - Tap **View Antigravity & AI Sessions** in **Remote -> Laptop AI Access** -> confirm Antigravity Desktop / active session status returns cleanly.
  - Set `GEMINI_API_KEY` in `.env` (for Antigravity SDK) or start **Ollama** locally, ask a read-only question, send a follow-up in the same thread, then tap **New Chat** to start fresh; verify edits are denied unless **Allow confirmed file creation/edits** is enabled in `http://127.0.0.1:8765` and confirmed on your phone.
- [ ] **7. Vacation Mode (Keep-Awake, Screen View & Always-On Task) test:**
  - Toggle **Vacation Keep-Awake** ON in Settings or your phone's **Remote** screen (or set `PHONEBOX_KEEP_AWAKE=true` in `.env`) while plugged in, then run **Screen Off** -> display sleeps while Tailscale/PhoneBox stays reachable.
  - Tap **Refresh Screen** in **Live Laptop Screen & Vacation Controls** -> see your unlocked desktop, tap/type text, verify `remote-actions.log` redacts typed characters (`<redacted len=...>`), and verify the Windows `PhoneBoxAgent` Logon scheduled task starts the agent automatically after sign-in (with **RustDesk** / **Chrome Remote Desktop** ready if you ever need to unlock Windows itself after a reboot).

## Development

The agent uses **.NET 10**; the Android app uses **Kotlin and a WebView** with plain JavaScript widgets. The
optional iOS app is SwiftUI + `WKWebView` and reuses the Android panel assets; see
[ios/PhoneBox/README.md](ios/PhoneBox/README.md).
For Android builds, install **JDK 17** and **Android SDK Platform 35** (the SDK the app is built with; the app itself
runs on Android 5.0, API 21, and later).
Preview the panel and editor from source with Python 3, using simulated data:

```sh
python tools/demo-server.py
```

Open <http://127.0.0.1:8790/panel/> or <http://127.0.0.1:8790/settings/>.
See [development commands](docs/DEVELOPMENT.md#development) for running the agent, building the APK and testing changes.
Contributions are welcome; start with [CONTRIBUTING.md](CONTRIBUTING.md).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by
[SignPath Foundation](https://signpath.org/).

- **Windows agent:** SignPath Foundation accepted the project and a test-signed build passed; releases stay unsigned
  until the Foundation's release certificate is issued.
  The intended signing target is `PhoneBoxAgent.exe` in the `win-x64` and `win-arm64` release zips, built by the
  [release workflow](.github/workflows/release.yml). Every signing request requires manual approval.
  Bundled runtime and library notices are in [THIRD-PARTY-NOTICES.txt](agent/PhoneBox.Agent/THIRD-PARTY-NOTICES.txt).
- **Android app:** release APKs use the project's own signing key, independently of SignPath.
- **Team roles:** committer, reviewer and signing approver: [ersinkoc](https://github.com/ersinkoc).
  Pull requests from other contributors are reviewed before merging.
- **Privacy:** see the [privacy policy](PRIVACY.md).

## Thanks

People who tested PhoneBox on their own hardware:

- [anandyakshit](https://github.com/anandyakshit): Android 7 support, on an Android 7.1.1 phone ([#73](https://github.com/ersinkoc/phonebox/issues/73)).

## Sponsor

<!-- sponsor: WrongStack -->
<p align="center">
  <a href="https://wrongstack.com">
    <img src="docs/sponsors/wrongstack.svg" width="900" alt="Sponsored by WrongStack — open-source AI coding with durable memory and multi-agent workflows. Explore wrongstack.com.">
  </a>
</p>
<p align="center">
  <strong>Supported by <a href="https://wrongstack.com">WrongStack</a></strong> ·
  An open-source AI coding agent that remembers your codebase.<br>
  <a href="https://wrongstack.com"><strong>Explore WrongStack →</strong></a> ·
  <a href="https://github.com/wrongstack/wrongstack"><strong>View on GitHub &amp; give it a star ★</strong></a>
</p>
<!-- /sponsor: WrongStack -->

## Star History

<a href="https://www.star-history.com/#ersinkoc/phonebox&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=ersinkoc/phonebox&type=Date&theme=dark">
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=ersinkoc/phonebox&type=Date">
    <img alt="Star history of ersinkoc/phonebox" src="https://api.star-history.com/svg?repos=ersinkoc/phonebox&type=Date">
  </picture>
</a>

## License

[MIT](LICENSE)
