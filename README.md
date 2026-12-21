<div align="center">

<img src="docs/hero-banner.png" width="100%" alt="PC Control Desktop — Unified Windows 11 LAN Power, Services & SSH Bridge Showcase" />

<br /><br />

<img src="docs/app-icon.png" width="84" alt="PC Control Desktop App Icon" />

# 💻 PC Control Desktop

**A sleek, native Windows 11 Fluent control hub to wake, sleep, shut down, restart, manage Windows services & local AI servers, and bridge encrypted loopback SSH ports — all in one lightweight app.**

<p>
  <a href="../../releases/latest"><img src="https://img.shields.io/badge/Download-Windows%2011%20Release-10B981?style=for-the-badge&logo=windows11&logoColor=white" alt="Download Windows 11 Release" /></a>
  <img src="https://img.shields.io/badge/.NET%209-WPF%20Fluent%20Mica-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 9 WPF Fluent Mica" />
  <img src="https://img.shields.io/badge/Power-Wake--on--LAN%20%2B%20SSH-38BDF8?style=for-the-badge&logo=openssh&logoColor=white" alt="Wake-on-LAN + SSH" />
  <img src="https://img.shields.io/badge/Core-Zero%20NuGet%20Deps-0EA5E9?style=for-the-badge&logo=shield&logoColor=white" alt="Zero NuGet Dependencies" />
</p>

*Unifies **Wake and Sleep Console**, **LoopBridge**, and the latest **PC Control (Android)** capabilities into one cohesive Windows 11 desktop experience for both **Windows 11 & Ubuntu/Linux dual-boot hosts**, with Auto, Dark, Midnight OLED, and Light themes.*

</div>

---

## 📸 Interface Gallery

<table>
  <tr>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-power.png" width="100%" alt="Power Remote Deck" /><br />
      <strong>⚡ Power Deck</strong><br />
      <sub>Luminous beacon orb, 3-stage WoL boot tracker, S3 Sleep, Sleep Guard, Restart, S5 Shut Down &amp; pinned controls</sub>
    </td>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-display.png" width="100%" alt="Display Modes and GPU VRAM" /><br />
      <strong>🖥️ Display &amp; VRAM</strong><br />
      <sub>Desk Monitor, Moonlight/VDD &amp; Headless Server modes, Sunshine sync &amp; live GPU VRAM monitor</sub>
    </td>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-services.png" width="100%" alt="Services and Local AI Launchers" /><br />
      <strong>🎛️ Services &amp; Apps</strong><br />
      <sub>Windows services browser + InferZero, SillyTavern &amp; script launchers with model selector</sub>
    </td>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-bridge.png" width="100%" alt="Loopback SSH Port Bridge" /><br />
      <strong>🌉 Multi-Port Bridge</strong><br />
      <sub>Grouped multi-port app cards, auto-detected <code>HTTPS</code>/<code>HTTP</code>/LLM tunnels &amp; Auto-Scan</sub>
    </td>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-settings.png" width="100%" alt="Settings, Themes and Remote Keys" /><br />
      <strong>⚙️ Settings &amp; Keys</strong><br />
      <sub>Live theme swatches, multi-host OS profiles, SSH MAC auto-detect, <code>authorized_keys</code> inspector &amp; JSON sync</sub>
    </td>
  </tr>
</table>

---

## ✨ Highlights

<table>
  <tr>
    <td width="50%" valign="top">
      <h3>⚡ Power &amp; Wake-on-LAN (Primary)</h3>
      <ul>
        <li><strong>Smart Subnet-Bound WoL:</strong> Automatically binds UDP sockets to the matching local LAN NIC and sends 3-burst Magic Packets to your subnet broadcast address (ports <code>9</code> &amp; <code>7</code>) so VPNs or virtual adapters never interfere.</li>
        <li><strong>3-Stage Live Boot Tracker:</strong> Morphs the Wake button into a real-time <em>Packet Sent → LAN Ping → SSH Ready</em> progress tracker with countdown timer and millisecond latency readout.</li>
        <li><strong>Automatic MAC &amp; Broadcast Detection:</strong> One-click <strong>Auto-Detect</strong> queries your remote PC's physical Ethernet NIC over SSH and fills both MAC address and subnet broadcast IP automatically.</li>
        <li><strong>True S3 Sleep, Full S5 Shut Down &amp; Sleep Guard:</strong> Supports both Windows (<code>SetSuspendState</code> / <code>PowerRequestSystemRequired</code> / <code>UNATTENDSLEEP</code>) and Ubuntu/Linux (<code>systemctl suspend</code> / <code>systemd-inhibit</code> sleep locks / persistent WoL), defeating unattended sleep timers with zero GPU wake.</li>
        <li><strong>Multi-Host Switcher &amp; Dual-Boot Awareness:</strong> Click the footer host pill to switch seamlessly between Windows and Linux workspaces auto-discovered from <code>~/.ssh/config</code> (respecting <code>HostKeyAlias</code> for same-IP dual-boot hosts). Detects OS mismatches via SSH banner sniffing and offers one-click GRUB <strong>Reboot to Windows</strong>.</li>
      </ul>
    </td>
    <td width="50%" valign="top">
      <h3>🎛️ Services &amp; Local AI Servers</h3>
      <ul>
        <li><strong>Pinned Quick Glance on Home:</strong> Pin favorite Windows services (e.g. <strong>Sunshine</strong>) and background servers (e.g. <strong>InferZero LLM</strong>) directly to the Power tab for one-click Start/Stop toggles.</li>
        <li><strong>Services Browser (Windows &amp; systemd):</strong> One-click <strong>Enable &amp; Start</strong>, <strong>Stop &amp; Disable</strong>, and <strong>Restart</strong> across Windows Services and Linux <code>systemd</code> units (both system and <code>user:</code> scopes), plus a searchable full-list browser.</li>
        <li><strong>Remote File Explorer &amp; Smart Script Auto-Detect:</strong> Click <strong>Browse Script</strong> to navigate Windows drives or Linux folders over SSH and pick any <code>.ps1</code>, <code>.bat</code>, <code>.cmd</code>, <code>.sh</code>, <code>.py</code>, <code>.js</code>, <code>.exe</code>, or <code>.lnk</code> file — auto-detects <code>.venv</code>/<code>pwsh</code>, sibling globs (<code>start-*.ps1</code>/<code>start-*.sh</code>), child process &amp; port (including <code>${VAR:-PORT}</code> defaults), and <code>/health</code>/<code>/props</code> URLs (including XeDeek).</li>
        <li><strong>Auto-Detected Script Options (<code>@pccontrol</code>):</strong> Any script (<code>.sh</code>, <code>.ps1</code>, <code>.bat</code>, <code>.py</code>, <code>.js</code>) declaring <code>@pccontrol:option</code> header comments automatically surfaces a sleek Fluent options button on both the Services card and pinned Home row — pick choices, toggles, or custom values, then stop/restart manually or click <strong>Restart to Apply</strong> right inside the menu.</li>
        <li><strong>Detect Running Apps, Live Popup Terminal &amp; Graceful Stop:</strong> Click <strong>Detect Running</strong> to capture live servers, click <strong><code>&gt;_</code></strong> on any App or Service to open a non-modal <strong>Live Popup Console</strong> (streams unbuffered logs, redirected handles, live Windows consoles, or Linux <code>journalctl</code>), and stop Linux launchers gracefully with <code>SIGTERM</code>-first so model unloads finish cleanly.</li>
      </ul>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <h3>🌉 Multi-Port Loopback SSH Bridge</h3>
      <ul>
        <li><strong>Multiple Port Forwards &amp; Grouped App Cards:</strong> Map any number of local <code>127.0.0.1:&lt;local&gt;</code> ports to remote ports (1:1 or custom redirects like <code>:3000 ⇢ :8188</code>). Multiple ports sharing the same app name automatically group into a sleek collapsible section with a group-level master toggle alongside per-port switches.</li>
        <li><strong>Automatic HTTP &amp; HTTPS Detection (Self-Signed Loopback TLS):</strong> Both <strong>Auto-Scan</strong> and the live loopback monitor automatically detect <code>HTTPS</code> web UIs (including self-signed TLS services like Sunshine on <code>:47990</code>), badge them clearly, and launch/copy <code>https://127.0.0.1:&lt;port&gt;</code> automatically.</li>
        <li><strong>Non-Hardcoded Remote Port Auto-Scan:</strong> One-click <strong>Auto-Scan</strong> discovers live non-system TCP, HTTP, HTTPS, and LLM listeners on Windows or Linux (<code>ss -tlnp</code> + local header/<code>/props</code>/<code>/v1/models</code> introspection) — zero hardcoded app lists!</li>
        <li><strong>Zero Orphaned Processes:</strong> Wraps every spawned <code>ssh.exe</code> inside a shared Windows Kernel Job Object (<code>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</code>) with <code>-o RemoteCommand=none</code> and PID-verified <code>iphlpapi.dll</code> binding.</li>
      </ul>
    </td>
    <td width="50%" valign="top">
      <h3>🪟 Display Modes, GPU VRAM &amp; Windows 11 Craft</h3>
      <ul>
        <li><strong>3 One-Click Display Modes (Windows &amp; Linux):</strong> On Windows, switches between <strong>Desk Monitor Only</strong>, <strong>Moonlight / Sunshine (VDD)</strong>, and <strong>Headless Server</strong> (disables VDD, suspends Explorer/overlays, recycles DWM &amp; sends Session 1 monitor-off so GPUs enter true D3 sleep). On Linux, toggles <code>gdm3</code>/display manager, <code>multi-user.target</code> headless boot default, and Sunshine seamlessly.</li>
        <li><strong>Real-Time GPU VRAM Monitor (<code>htop</code>-Style):</strong> Click the Live pill to cycle between <strong>5s</strong>, <strong>1s</strong>, <strong>0.1s (10 Hz)</strong>, and <strong>Paused</strong> — short-circuits before touching PDH counters or DRM <code>fdinfo</code> when the GPU is in D3 sleep so monitoring never wakes an idle GPU, and shows console display state (<code>Screen: On/Off</code>) plus top VRAM consumers.</li>
        <li><strong>Native Windows 11 Fluent UI &amp; Floating Toasts:</strong> True DWM Mica backdrop, rounded corners, non-shifting floating glass toast notifications (hover-to-pause + auto-dismiss countdown), keyboard shortcuts (<code>Ctrl+1..5</code>, <code>F5</code>, <code>Esc</code>), and 4 live themes.</li>
        <li><strong>Remote SSH Key Inspector &amp; JSON Sync:</strong> Inspect/revoke remote <code>authorized_keys</code> with SHA-256 fingerprints and export/import unified JSON compatible with <a href="https://github.com/imesha10/pc-control"><strong>PC Control Android</strong></a>, <em>Wake and Sleep Console</em>, and <em>LoopBridge</em>.</li>
      </ul>
    </td>
  </tr>
</table>

---

## 🎨 Live Taskbar Tray Icons & Fluent Flyout

Clicking **Close (`✕`)** tucks **PC Control Desktop** cleanly into the Windows 11 hidden icons tray while keeping live PC status monitoring and any active SSH tunnel running quietly in the background:

<div align="center">
  <img src="docs/tray-states.png" width="840" alt="PC Control Desktop high-contrast live taskbar tray status icons" />
</div>

| State | Visual Indicator | Meaning |
| :--- | :--- | :--- |
| 🟢 **Online** | Electric emerald monitor + live pulse wave | Remote PC is awake and SSH is reachable. |
| 🔵 **Online + Bridge** | Emerald monitor + glowing cyan corner bridge pip | PC is online **and** your encrypted SSH loopback tunnel is active. |
| 🟡 **Waking / Busy** | Luminous amber monitor + lightning bolt | Sending Magic Packet, booting, or connecting SSH. |
| 🔴 **Offline / Sleep** | Coral-crimson monitor + bright golden crescent moon | Target PC is asleep (S3) or powered off (S5). |
| 🩵 **Checking** | Sky-cyan monitor + radar dots | Probing local network / SSH port. |

- **Left-click** the tray icon (or relaunch the app — single-instance aware) to restore the window immediately.
- **Right-click** the tray icon to open the native **Windows 11 Fluent Tray Flyout** with one-click **Wake / Sleep / Off**, **Connect / Disconnect SSH Bridge**, **Copy API URL**, **Copy OpenCode Config**, **Services**, **Remote Desktop**, and direct **Quit**.

---

## 🚀 Quick Start (Windows 11)

### Option A — Download a Pre-Built Windows 11 Release *(Recommended)*
Open the [**Latest Release**](../../releases/latest) and choose the package that fits your setup:

| Package | File | Notes |
| :--- | :--- | :--- |
| 🪟 **Windows 11 Installer** | `PC-Control-Desktop-vX.Y.Z-win-x64-setup.exe` | Recommended — Start Menu shortcut, optional Desktop & auto-start, zero prerequisites, preserves config across updates |
| ⚡ **Standalone Single-File** | `PC-Control-Desktop-vX.Y.Z-win-x64-standalone.exe` | Zero installation & no .NET runtime required |
| 🪶 **Lightweight Portable** | `PC-Control-Desktop-vX.Y.Z-win-x64-portable.zip` | ~600 KB bundle for PCs with [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) |

### Option B — Build from Source
Requires Windows 11, built-in Windows OpenSSH Client (`ssh.exe`), and [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0):

```powershell
# Lightweight Release build -> .\dist\PcControlDesktop.exe
.\Build.ps1

# Standalone self-contained win-x64 single-file build -> .\dist-standalone\PcControlDesktop.exe
.\Build.ps1 -Standalone

# Optional: run unit test suite
dotnet test -c Release
```

### 💻 Optional CLI Flags & Shortcut Manager
```powershell
.\dist\PcControlDesktop.exe --minimized          # Launch directly into hidden icons tray
.\dist\PcControlDesktop.exe --connect            # Auto-connect SSH bridge on launch
.\dist\PcControlDesktop.exe --minimized --connect

# Interactive Start Menu & Desktop shortcut manager (or double-click Manage-Shortcuts.bat)
.\Manage-Shortcuts.ps1
```

---

## 🧩 Auto-Detected Script Options Spec (`@pccontrol`)

Any script added under **Services → Apps & Scripts** can declare interactive launch options in its top header comments (`#`, `::`, `REM`, or `//`). **PC Control Desktop** automatically discovers them during **Auto-Detect** and **Refresh**, renders a Fluent options picker button (on both the script card and pinned Home row), tracks whether a running script has pending changes, and injects the selected values safely as environment variables (plus optional CLI flags via `arg="..."`) when starting or restarting.

```bash
#!/usr/bin/env bash
# @pccontrol:option name=CONTEXT_LEVEL label="Context Size" default="32k" custom="true" desc="Model context window (tokens)"
# @pccontrol:choice for=CONTEXT_LEVEL value="4k"   label="4K"   desc="4,096 tokens · fastest, full VRAM residency"
# @pccontrol:choice for=CONTEXT_LEVEL value="32k"  label="32K"  desc="32,768 tokens · balanced sweet spot"
# @pccontrol:choice for=CONTEXT_LEVEL value="64k"  label="64K"  desc="65,536 tokens · long sessions"
# @pccontrol:choice for=CONTEXT_LEVEL value="128k" label="128K" desc="131,072 tokens · extended context"

CONTEXT_LEVEL="${CONTEXT_LEVEL:-32k}"
```

<details>
<summary><strong>📖 Full Directive Reference (Choice, Bool, Text, Inline &amp; JSON)</strong></summary>

- **Compact one-line choices:**
  ```powershell
  # @pccontrol:option name=CONTEXT_LEVEL label="Context Size" choices="4k:4K,32k:32K,64k:64K,128k:128K" default="32k" custom="true"
  $ctx = if ($env:CONTEXT_LEVEL) { $env:CONTEXT_LEVEL } else { "32k" }
  ```
- **Boolean toggle (`type="bool"`) &amp; freeform text (`type="text"`):**
  ```bat
  :: @pccontrol:option name=FLASH_ATTN label="Flash Attention" type="bool" default="true"
  :: @pccontrol:option name=SERVER_PORT label="Port" type="text" default="8080"
  if "%SERVER_PORT%"=="" set "SERVER_PORT=8080"
  ```
- **JSON alternative (`@pccontrol:option-json` / `@pccontrol:options-json`):**
  ```bash
  # @pccontrol:option-json {"name":"MODE","label":"Mode","default":"balanced","choices":[{"value":"fast","label":"Fast"},{"value":"balanced","label":"Balanced"}]}
  ```
- **Optional CLI flag forwarding:** add `arg="--ctx-size {value}"` to any option to also append the safely quoted argument to the start command.

</details>

---

## 🤖 Local LLMs (OpenCode) & 📱 Android Companion Sync

- **OpenCode & AI Clients:** Start your remote LLM server (e.g., **InferZero** on `127.0.0.1:18080`) from the **Services → Apps & Scripts** tab, toggle the **Bridge** on, and click **Copy OpenCode Config** (or copy `http://127.0.0.1:18080/v1`). Point OpenCode, Cursor, Continue, Cline, or any OpenAI/Anthropic/Ollama client strictly at `127.0.0.1`.
- **Sync with Android ([`pc-control`](https://github.com/imesha10/pc-control)):** Open **Settings → Copy JSON** and paste directly into the **PC Control** Android app's **Import JSON** dialog — your PC profile, MAC address, Windows services, and InferZero/SillyTavern script launchers transfer instantly! You can also import existing `config.json` files from *Wake and Sleep Console* or `settings.json` from *LoopBridge*.

---

## 🛡️ Security Architecture

| Layer | Implementation |
| :--- | :--- |
| **Transport** | Native Windows OpenSSH (`C:\Windows\System32\OpenSSH\ssh.exe`) with `-T -o RemoteCommand=none -o RequestTTY=no -o BatchMode=yes` and `ProcessStartInfo.ArgumentList` |
| **Port Forwarding** | Strictly bound to `127.0.0.1:<local> → 127.0.0.1:<remote>` — zero LAN port exposure |
| **Process Isolation** | Windows Kernel Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) prevents orphaned `ssh.exe` processes even on crash |
| **Port Verification** | Queries `iphlpapi.dll::GetExtendedTcpTable` to verify the spawned `ssh.exe` PID owns the loopback listener |
| **Loopback Proxy Bypass** | `SocketsHttpHandler { UseProxy = false }` ensures VPN/corporate proxies never intercept `127.0.0.1` probes |
| **Remote Key Auditing** | Inspects active Windows `authorized_keys` / `administrators_authorized_keys` with SHA-256 fingerprints & safe revocation |

<details>
<summary><strong>🔧 Target PC Wake-on-LAN Reliability Checklist (Windows 11 + BIOS)</strong></summary>

If a Windows 11 desktop sleeps or shuts down but ignores Magic Packets, check all three layers:

1. **Motherboard BIOS / UEFI**
   - Enable **Resume By PCI-E Device** / **Wake on LAN** *(BIOS updates often reset this to Disabled)*.
   - Set **ErP Ready** / **EuP** to **Disabled** *(ErP cuts standby power to Ethernet when powered off)*.
2. **Ethernet Adapter (Device Manager → Properties)**
   - **Power Management tab:** Enable *Allow the computer to turn off this device to save power*, *Allow this device to wake the computer*, and *Only allow a magic packet to wake the computer*.
   - **Advanced tab:** Enable **Wake on Magic Packet** and **Shutdown Wake-On-Lan**; disable **Energy-Efficient Ethernet (EEE)**, **Green Ethernet**, and **Power Saving Mode**.
3. **Windows 11 Power Settings**
   - Disable **Fast Startup** (`HiberbootEnabled = 0`) so manual Start Menu *Shut down* enters true S5.
   - Set **PCI Express → Link State Power Management (ASPM)** to **Off**.
   - *(Optional)* Add a **DHCP reservation** in your router so the target PC's LAN IP never changes.

</details>

---

## 🔧 Automated Releases & CI/CD

Every push to `main` or version tag (`v*`) triggers [`.github/workflows/release-windows.yml`](.github/workflows/release-windows.yml) on `windows-latest`, creating its own dedicated **GitHub Release** with:
- Full xUnit test verification (`dotnet test -c Release`) covering WoL Magic Packet & subnet math, unified/Android/legacy JSON import-export, `~/.ssh/config` parsing, SSH key SHA-256 fingerprinting, service name validation, and OpenCode config generation.
- Three Windows 11 x64 release packages: **Inno Setup `.exe` Installer**, **Standalone Single-File `.exe`**, and **Lightweight Portable `.zip`**.
- Automatic SHA-256 verification checksums (`checksums.sha256`) and per-version commit changelog.

<details>
<summary><strong>📁 Project Structure</strong></summary>

```text
pc-control-desktop/
├── .github/workflows/release-windows.yml  # Automated tests, 3x Windows 11 packages & per-version Releases
├── installer/PcControlDesktop.iss         # Inno Setup 6 Windows 11 per-user installer script
├── docs/                                  # Hero banner, app icon, 5-tab screenshots & tray showcase
├── config.example.json                    # Safe starter config template
├── Build.ps1                              # Local Release & Standalone publisher
├── Manage-Shortcuts.ps1 / .bat            # Interactive Start Menu & Desktop shortcut manager
├── tools/IconGen/                         # Vector app icon, tray sheet & hero banner generator
├── tests/PcControlDesktop.Tests/          # xUnit test suite (37 tests)
└── src/PcControlDesktop/
    ├── Assets/Icons/                      # Multi-resolution app.ico & app_256.png
    ├── Dialogs/                           # ScriptConsoleWindow, RemoteFileBrowserDialog, ScriptEditorDialog, PortForwardDialog & JsonImportDialog
    ├── Interop/                           # DWM Mica/OLED backdrop, Kernel Job Object, TCP PID verifier
    ├── Models/                            # Unified profile, display, services, script launchers & bridge models
    ├── Services/                          # PowerController, RemoteKeepAwakeService, RemoteDisplayController, RemoteServicesController,
    │                                      # RemoteConsoleStreamService, SshTunnelService, EndpointMonitorService, ConfigService,
    │                                      # SshConfigService, StartupService, TrayIconRenderer & TrayIconManager
    ├── App.xaml / .cs                     # Single-instance mutex, CLI flags & live OS theme sync
    ├── ThemeManager.cs                    # Auto, Dark Mica, Midnight OLED & Light Mica palettes
    ├── TrayMenuWindow.xaml / .cs          # Native Windows 11 Fluent tray flyout menu
    └── MainWindow.xaml / .cs              # 5-tab Fluent command center (Power, Display, Services, Bridge, Settings)
```

</details>
