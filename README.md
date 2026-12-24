<div align="center">

<img src="docs/hero-banner.png" width="100%" alt="PC Control Desktop — Unified Windows 11 LAN Agent, Dual-Boot, Power, Services & Port Bridge Showcase" />

<br /><br />

<img src="docs/app-icon.png" width="84" alt="PC Control Desktop App Icon" />

# 💻 PC Control Desktop v2.0

**A sleek, native Windows 11 Fluent control hub with a cross-platform Client–Server LAN Agent (pinned TLS 1.3), zero-config LAN pairing, sticky UEFI dual-boot switching, Windows & Linux services/AI launchers, built-in encrypted WebSocket port tunneling, and automatic OpenSSH fallback.**

<p>
  <a href="../../releases/latest"><img src="https://img.shields.io/badge/Download-v2.0%20Desktop%20%2B%20Agent-10B981?style=for-the-badge&logo=windows11&logoColor=white" alt="Download v2.0 Desktop + Agent" /></a>
  <img src="https://img.shields.io/badge/.NET%209-WPF%20Fluent%20Mica-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 9 WPF Fluent Mica" />
  <img src="https://img.shields.io/badge/Transport-TLS%201.3%20Agent%20%2B%20SSH-38BDF8?style=for-the-badge&logo=openssh&logoColor=white" alt="TLS 1.3 Agent + SSH Fallback" />
  <img src="https://img.shields.io/badge/Core-Zero%20NuGet%20Deps-0EA5E9?style=for-the-badge&logo=shield&logoColor=white" alt="Zero NuGet Dependencies" />
</p>

*Built for **Windows 11 & Ubuntu/Linux dual-boot workstations and local AI servers** — pair your host PC in 2 commands over LAN, or run completely agentless via OpenSSH fallback, with Auto, Dark, Midnight OLED, and Light themes.*

</div>

---

## 📸 Interface Gallery

<table>
  <tr>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-power.png" width="100%" alt="Power Remote Deck & Dual-Boot Switcher" /><br />
      <strong>⚡ Power &amp; Dual-Boot</strong><br />
      <sub>Luminous beacon orb, sticky UEFI Windows ↔ Ubuntu switcher, 3-stage boot tracker, S3 Sleep, Sleep Guard &amp; pinned controls</sub>
    </td>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-display.png" width="100%" alt="Display Modes and GPU VRAM" /><br />
      <strong>🖥️ Display &amp; VRAM</strong><br />
      <sub>Desk Monitor, Moonlight/VDD &amp; Headless Server modes, Sunshine sync &amp; live D3-safe GPU VRAM streaming</sub>
    </td>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-services.png" width="100%" alt="Services and Local AI Launchers" /><br />
      <strong>🎛️ Services &amp; Apps</strong><br />
      <sub>Windows &amp; <code>systemd</code> services browser + InferZero, SillyTavern &amp; script launchers with <code>@pccontrol</code> options</sub>
    </td>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-bridge.png" width="100%" alt="Encrypted WebSocket & SSH Port Bridge" /><br />
      <strong>🌉 Multi-Port Bridge</strong><br />
      <sub>Built-in TLS 1.3 WebSocket &amp; SSH tunnels, grouped app cards, Auto-Connect on Online &amp; Auto-Scan</sub>
    </td>
    <td width="20%" align="center" valign="top">
      <img src="docs/screen-settings.png" width="100%" alt="LAN Pairing, Auto-Setup SSH, Settings & Themes" /><br />
      <strong>⚙️ Pairing &amp; Settings</strong><br />
      <sub>LAN Agent discovery &amp; 6-digit pairing, 1-click Auto-Setup SSH, Connection Mode, live themes &amp; JSON sync</sub>
    </td>
  </tr>
</table>

---

## ✨ Highlights

<table>
  <tr>
    <td width="50%" valign="top">
      <h3>⚡ Power, Wake-on-LAN &amp; Sticky UEFI Dual-Boot</h3>
      <ul>
        <li><strong>Sticky UEFI Dual-Boot Switching:</strong> Switch seamlessly between Windows and Ubuntu/Linux right inside the Power hero card. Updates firmware <code>BootOrder</code> persistently (<code>efibootmgr -o</code> + <code>grub-set-default 0</code> on Linux; <code>bcdedit /set {fwbootmgr} displayorder &lt;id&gt; /addfirst</code> on Windows), verifies the change before rebooting, and supports <strong>Set Sticky Default Only (no reboot)</strong> so Wake-on-LAN always boots your chosen OS.</li>
        <li><strong>True Auto-Detect &amp; Auto-Switch:</strong> Automatically detects which dual-boot OS booted on the same physical PC (via Agent <code>MachineId</code>/<code>OsId</code> or SSH banner), switches workspaces cleanly with zero wrong-OS commands, and offers a global dual-boot banner if you intentionally peek at the offline OS workspace.</li>
        <li><strong>Smart Subnet-Bound WoL &amp; 3-Stage Tracker:</strong> Binds UDP sockets to the matching local LAN NIC and sends 3-burst Magic Packets (ports <code>9</code> &amp; <code>7</code>) with a live <em>Packet Sent → LAN Ping → Agent/SSH Ready</em> tracker (plus <em>UEFI Default Set → Rebooting → Target OS Ready</em> during OS switches).</li>
        <li><strong>True S3 Sleep, Full S5 Shut Down &amp; Renewable Sleep Guard:</strong> Supports both Windows (<code>SetSuspendState</code> / in-process <code>PowerRequestSystemRequired</code> 95s lease / <code>UNATTENDSLEEP</code>) and Ubuntu/Linux (<code>systemctl suspend</code> / <code>systemd-inhibit</code> / persistent WoL), defeating unattended sleep timers with zero GPU D3 wake.</li>
      </ul>
    </td>
    <td width="50%" valign="top">
      <h3>🎛️ Services &amp; Local AI Servers</h3>
      <ul>
        <li><strong>Pinned Quick Glance on Home:</strong> Pin favorite Windows services (e.g. <strong>Sunshine</strong>), Linux <code>systemd</code> units, and background AI servers (e.g. <strong>InferZero LLM</strong>) directly to the Power tab for one-click Start/Stop toggles.</li>
        <li><strong>Services Browser (Windows &amp; systemd):</strong> One-click <strong>Enable &amp; Start</strong>, <strong>Stop &amp; Disable</strong>, and <strong>Restart</strong> across Windows Services and Linux <code>systemd</code> units (both system and <code>user:</code> scopes), plus a searchable full-list browser.</li>
        <li><strong>Remote File Explorer &amp; Smart Script Auto-Detect:</strong> Click <strong>Browse Script</strong> to navigate Windows drives or Linux folders and pick any <code>.ps1</code>, <code>.bat</code>, <code>.cmd</code>, <code>.sh</code>, <code>.py</code>, <code>.js</code>, <code>.exe</code>, or <code>.lnk</code> file — auto-detects <code>.venv</code>/<code>pwsh</code>, sibling globs (<code>start-*.ps1</code>/<code>start-*.sh</code>), child process &amp; port (including <code>${VAR:-PORT}</code> defaults), and <code>/health</code>/<code>/props</code> URLs.</li>
        <li><strong>Auto-Detected Script Options (<code>@pccontrol</code>):</strong> Scripts declaring <code>@pccontrol:option</code> header comments automatically surface a Fluent options picker on both the Services card and pinned Home row — pick choices, toggles, or custom values and click <strong>Restart to Apply</strong> right inside the menu.</li>
        <li><strong>Detect Running Apps, Live Popup Console &amp; Graceful Stop:</strong> Capture live servers with <strong>Detect Running</strong>, stream stdout/stderr in a non-modal <strong>Live Popup Console</strong> (via Agent in-memory ring buffer <code>/ws/console</code>, log file, or Linux <code>journalctl</code>), and stop Linux launchers gracefully with <code>SIGTERM</code>-first.</li>
      </ul>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <h3>🌉 Built-In Encrypted WebSocket &amp; SSH Port Bridge</h3>
      <ul>
        <li><strong>Zero-Subprocess Encrypted WebSocket Tunnels:</strong> On Agent-paired hosts, <code>BridgeTunnelRouter</code> forwards <code>127.0.0.1:&lt;local&gt;</code> directly over pinned TLS 1.3 WebSockets (<code>WS /ws/tunnel</code>) — no <code>ssh.exe</code> processes spawned, instant reconnects, and strict loopback-only binding.</li>
        <li><strong>Auto-Connect on Online &amp; Seamless SSH Fallback:</strong> Enable <strong>Auto-Connect on Online</strong> so your enabled port forwards automatically connect after Wake-on-LAN or dual-boot OS switches. On SSH-only hosts (or when Connection Mode is set to <code>SSH</code>), seamlessly falls back to native OpenSSH wrapped in a Windows Kernel Job Object.</li>
        <li><strong>Grouped Multi-Port App Cards &amp; HTTPS Auto-Detection:</strong> Map any number of local ports (1:1 or redirects like <code>:3000 ⇢ :8188</code>). Ports sharing an app name group into a collapsible card with a master toggle, and self-signed loopback TLS services (such as Sunshine on <code>:47990</code>) are auto-badged and opened via <code>https://127.0.0.1:&lt;port&gt;</code>.</li>
        <li><strong>Non-Hardcoded Remote Port Auto-Scan:</strong> One-click <strong>Auto-Scan</strong> discovers live non-system TCP, HTTP, HTTPS, and LLM listeners on Windows or Linux with zero hardcoded app lists.</li>
      </ul>
    </td>
    <td width="50%" valign="top">
      <h3>🛡️ Zero-Config LAN Pairing, Display &amp; Windows 11 Craft</h3>
      <ul>
        <li><strong>LAN Auto-Discovery &amp; 6-Digit Pairing:</strong> Discovers Windows &amp; Linux Agents automatically over UDP <code>47821</code>, groups dual-boot partners by hardware <code>MachineId</code>/MAC, reconciles DHCP IP changes automatically, and pairs with a single-use 6-digit code (<code>XXX-XXX</code>).</li>
        <li><strong>1-Click Auto-Setup SSH:</strong> Right after pairing (or anytime in Settings), click <strong>Auto-Setup SSH</strong> to generate <code>~/.ssh/id_ed25519</code> if needed, deploy the public key to the host, and upsert a conflict-free <code>~/.ssh/config</code> entry with <code>CheckHostIP no</code> and a per-OS <code>HostKeyAlias</code>.</li>
        <li><strong>3 One-Click Display Modes &amp; Real-Time GPU VRAM:</strong> Switch between <strong>Desk Monitor Only</strong>, <strong>Moonlight / Sunshine (VDD)</strong>, and <strong>Headless Server</strong> via the Agent's Windows Session-1 helper or Linux <code>gdm3</code>/<code>multi-user.target</code>. Stream <code>htop</code>-style VRAM over <code>/ws/vram</code> (<code>5s</code> / <code>1s</code> / <code>0.1s</code> / <code>Paused</code>) with D3 short-circuiting so monitoring never wakes an idle GPU.</li>
        <li><strong>Native Windows 11 Fluent UI &amp; JSON Sync:</strong> True DWM Mica backdrop, floating glass toasts, keyboard shortcuts (<code>Ctrl+1..5</code>, <code>F5</code>, <code>Esc</code>), 4 live themes, remote <code>authorized_keys</code> auditing, and compatible JSON sync with <a href="https://github.com/imesha10/pc-control"><strong>PC Control Android</strong></a>.</li>
      </ul>
    </td>
  </tr>
</table>

---

## 🏗️ v2.0 Client–Server Architecture (Agent + SSH Fallback)

PC Control v2.0 introduces a zero-dependency cross-platform host daemon (**PC Control Agent**) while keeping full backwards-compatible **OpenSSH fallback** so you never lose access even on agentless hosts.

| Component | Platform & Role | Key Capabilities |
| :--- | :--- | :--- |
| **PC Control Desktop** (`PcControlDesktop.exe`) | Windows 11 x64 controller app (.NET 9 WPF Fluent) | UDP `47821` LAN discovery, pinned TLS 1.3 HTTPS/WebSocket client, unified `BridgeTunnelRouter`, sticky dual-boot switcher, tray flyout, and OpenSSH fallback |
| **Windows Agent** (`PcControlAgent.exe`) | Auto-start `LocalSystem` Windows Service + on-demand **Session-1 Helper** (`--session-helper`) | Pinned TLS 1.3 HTTPS (`:47820`), `WTSQueryUserToken` Session-1 CCD/VDD/DWM display control, `bcdedit` UEFI boot control, Windows Service & script runner, `WS /ws/tunnel`, and Private/Domain firewall setup |
| **Linux Agent** (`pccontrol-agent`) | `systemd` service (`pccontrol-agent.service`) with auto-detected `PCCONTROL_DESKTOP_USER` | Pinned TLS 1.3 HTTPS (`:47820`), `efibootmgr` + `grub-set-default` UEFI boot control, `system` + `--user` `systemd` management, D3-safe DRM VRAM telemetry, `WS /ws/tunnel`, and automatic UFW rules |
| **SSH Fallback Mode** (`ConnectionMode: Auto / Agent / SSH`) | Native Windows OpenSSH (`ssh.exe`) | Automatic fallback whenever a host is unpaired or set to `SSH`; supports 1-click **Auto-Setup SSH** (`HostKeyAlias` + `CheckHostIP no`) so Windows and Ubuntu sharing one LAN IP never collide in `known_hosts` |

### 🔀 How Sticky UEFI Dual-Boot Switching Works
Unlike temporary one-shot overrides (`efibootmgr -n` / `grub-reboot`) that revert on the next cold boot or Wake-on-LAN, v2.0 updates your motherboard's persistent UEFI `BootOrder` and verifies the change before rebooting:
- **Linux → Windows:** Clears any stale `BootNext` (`efibootmgr -N`), writes persistent order (`efibootmgr -o <winId>,<rest>`), resets GRUB default to `0` (`grub-set-default 0` when present), re-reads `efibootmgr` to verify `<winId>` is `#1`, then reboots (or leaves running when using **Set Sticky Default Only**).
- **Windows → Linux:** Clears any stale `bootsequence` (`bcdedit /deletevalue {fwbootmgr} bootsequence`), promotes the Linux boot entry (`bcdedit /set {fwbootmgr} displayorder <linuxId> /addfirst`), re-reads `bcdedit /enum {fwbootmgr}` to verify `#1`, then reboots.

---

## 🎨 Live Taskbar Tray Icons & Fluent Flyout

Clicking **Close (`✕`)** tucks **PC Control Desktop** cleanly into the Windows 11 hidden icons tray while keeping live PC status monitoring and any active WebSocket/SSH port bridge running quietly in the background:

<div align="center">
  <img src="docs/tray-states.png" width="840" alt="PC Control Desktop high-contrast live taskbar tray status icons" />
</div>

| State | Visual Indicator | Meaning |
| :--- | :--- | :--- |
| 🟢 **Online** | Electric emerald monitor + live pulse wave | Remote PC is awake and Agent or SSH is reachable. |
| 🔵 **Online + Bridge** | Emerald monitor + glowing cyan corner bridge pip | PC is online **and** your encrypted WebSocket/SSH loopback bridge is active. |
| 🟡 **Waking / Busy** | Luminous amber monitor + lightning bolt | Sending Magic Packet, switching UEFI OS, or connecting bridge. |
| 🔴 **Offline / Sleep** | Coral-crimson monitor + bright golden crescent moon | Target PC is asleep (S3) or powered off (S5). |
| 🩵 **Checking** | Sky-cyan monitor + radar dots | Probing local network / Agent / SSH port. |

- **Left-click** the tray icon (or relaunch the app — single-instance aware) to restore the window immediately.
- **Right-click** the tray icon to open the native **Windows 11 Fluent Tray Flyout** showing live OS + Agent/SSH badge, one-click **Wake / Sleep / Off**, **Switch to Windows / Ubuntu (Sticky)**, **Connect / Disconnect Bridge**, **Copy API URL**, **Copy OpenCode Config**, **Services**, **Remote Desktop / SSH Terminal**, and direct **Quit**.

---

## 🚀 Quick Start (Desktop + Cross-Platform Agent)

### Step 1 — Download PC Control Desktop *(Controller PC — Windows 11)*
Open the [**Latest Release**](../../releases/latest) and choose the Desktop package that fits your setup:

| Package | File | Notes |
| :--- | :--- | :--- |
| 🪟 **Windows 11 Installer** | `PC-Control-Desktop-vX.Y.Z-win-x64-setup.exe` | Recommended — Start Menu shortcut, optional Desktop & auto-start, zero prerequisites, preserves config across upgrades |
| ⚡ **Standalone Single-File** | `PC-Control-Desktop-vX.Y.Z-win-x64-standalone.exe` | Zero installation & no .NET runtime required |
| 🪶 **Lightweight Portable** | `PC-Control-Desktop-vX.Y.Z-win-x64-portable.zip` | ~600 KB bundle for PCs with [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) |

### Step 2 — Install & Pair PC Control Agent *(Target PC — Optional if using SSH-only)*
Download the matching self-contained Agent binary from the [**Latest Release**](../../releases/latest) — **zero .NET runtime required** on the target PC:

| Target Host | Release Binary | Installed Service |
| :--- | :--- | :--- |
| 🪟 **Windows 10 / 11 (x64)** | `PC-Control-Agent-vX.Y.Z-win-x64.exe` | Windows Service `PcControlAgent` (`LocalSystem` + Session-1 helper) |
| 🐧 **Ubuntu / Linux (x64)** | `PC-Control-Agent-vX.Y.Z-linux-x64` | `systemd` unit `pccontrol-agent.service` |

#### Windows Target PC *(Administrator PowerShell)*
Place the binary in a permanent folder (e.g. `C:\Program Files\PcControlAgent\PcControlAgent.exe`), then run:
```powershell
.\PcControlAgent.exe install
.\PcControlAgent.exe pair
```

#### Ubuntu / Linux Target PC
Place the binary in a permanent path (e.g. `/usr/local/bin/pccontrol-agent` so `pccontrol-agent` is on `PATH`), make it executable, and run:
```bash
chmod +x ./pccontrol-agent
sudo ./pccontrol-agent install
sudo pccontrol-agent pair
```
> **Tip:** If you keep the binary in a local folder instead of `/usr/local/bin`, run `sudo ./pccontrol-agent pair`. Useful CLI commands on both platforms: `status` (prints LAN IPs, MAC, TLS fingerprint & UEFI boot order), `uninstall`, `--port <port>`, and `--user <linuxUser>`.

#### Pair in PC Control Desktop
1. Click the footer **Host Switcher → + Pair Agent on LAN** (or **Settings → Pair Agent**).
2. Click your auto-discovered Windows or Linux host (dual-boot partners on the same physical PC are automatically linked by hardware `MachineId`/MAC).
3. Enter the 6-digit single-use pairing code (`XXX-XXX`) printed by `pair`.
4. *(Optional)* Click **Auto-Setup SSH for Terminal** to automatically deploy your `~/.ssh/id_ed25519.pub` key and add a dual-boot-safe `Host` block (`HostKeyAlias` + `CheckHostIP no`) to `~/.ssh/config`.

### Option B — Build from Source
Requires Windows 11 and [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) (built-in OpenSSH Client `ssh.exe` is only needed if using SSH fallback):

```powershell
# Lightweight Release Desktop build -> .\dist\PcControlDesktop.exe
.\Build.ps1

# Standalone self-contained win-x64 Desktop single-file -> .\dist-standalone\PcControlDesktop.exe
.\Build.ps1 -Standalone

# Self-contained single-file Agents (win-x64 & linux-x64) -> .\dist-agent\
.\Build.ps1 -Agent

# Build Desktop + both Windows & Linux Agents in one step (add -Standalone for self-contained Desktop)
.\Build.ps1 -All

# Run unit & protocol test suite
dotnet test -c Release
```

### 💻 Optional Desktop CLI Flags & Shortcut Manager
```powershell
.\dist\PcControlDesktop.exe --minimized          # Launch directly into hidden icons tray
.\dist\PcControlDesktop.exe --connect            # Auto-connect enabled bridge ports on launch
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

- **OpenCode & AI Clients:** Start your remote LLM server (e.g., **InferZero** on `127.0.0.1:18080`) from **Services → Apps & Scripts**, enable the **Bridge** (or let **Auto-Connect on Online** bring it up automatically), and click **Copy OpenCode Config** (or copy `http://127.0.0.1:18080/v1`). Point OpenCode, Cursor, Continue, Cline, or any OpenAI/Anthropic/Ollama client strictly at `127.0.0.1`.
- **Sync with Android ([`pc-control`](https://github.com/imesha10/pc-control)):** Open **Settings → Copy JSON** and paste directly into the **PC Control** Android app's **Import JSON** dialog — your PC profile, MAC address, Windows/Linux services, and script launchers transfer cleanly (Agent auth tokens are never exported in shared JSON). You can also import legacy `config.json` files from *Wake and Sleep Console* or `settings.json` from *LoopBridge*.

---

## 🛡️ Security Architecture

| Layer | Implementation |
| :--- | :--- |
| **Agent TLS & Pinning** | HTTPS TLS 1.3/1.2 on TCP `47820` using an auto-generated 10-year ECDSA P-256 certificate; client enforces constant-time SHA-256 certificate thumbprint pinning |
| **Pairing & Auth** | Single-use 6-digit pairing code (OFF by default after first client pairs, 5-minute TTL, max 5 attempts) exchanges for per-client `Bearer <clientId>.<secret>` stored as salted SHA-256 hashes |
| **LAN-Only Guard & ACLs** | Middleware rejects non-RFC1918/non-link-local/non-loopback source IPs by default; Agent keys/secrets are ACL-restricted in `%ProgramData%\PcControlAgent` (`SYSTEM` + `Administrators`) and `/var/lib/pccontrol-agent` (`chmod 700`) |
| **WebSocket Port Bridge** | `WS /ws/tunnel?port=<remote>` connects strictly to `127.0.0.1:<remote>` (anti-SSRF) and Desktop binds strictly to `127.0.0.1:<local>` — zero LAN port exposure and zero `ssh.exe` subprocesses |
| **OpenSSH Fallback** | Native Windows OpenSSH (`C:\Windows\System32\OpenSSH\ssh.exe`) with `-T -o RemoteCommand=none -o RequestTTY=no -o BatchMode=yes`, Windows Kernel Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), and `iphlpapi.dll` PID verification |
| **Loopback Proxy Bypass** | `SocketsHttpHandler { UseProxy = false }` ensures VPN/corporate proxies never intercept `127.0.0.1` probes or LAN Agent requests |
| **SSH Setup & Key Auditing** | 1-click `id_ed25519` provisioning + idempotent `~/.ssh/config` (`HostKeyAlias` + `CheckHostIP no`), plus SHA-256 `authorized_keys` inspection & revocation |

<details>
<summary><strong>🔧 Target PC Wake-on-LAN Reliability Checklist (Windows 11, Ubuntu &amp; BIOS)</strong></summary>

If a desktop sleeps or shuts down but ignores Magic Packets, check all three layers:

1. **Motherboard BIOS / UEFI**
   - Enable **Resume By PCI-E Device** / **Wake on LAN** *(BIOS updates often reset this to Disabled)*.
   - Set **ErP Ready** / **EuP** to **Disabled** *(ErP cuts standby power to Ethernet when powered off)*.
2. **Ethernet Adapter**
   - **Windows (Device Manager → Properties):** Enable *Allow this device to wake the computer*, *Only allow a magic packet to wake the computer*, **Wake on Magic Packet**, and **Shutdown Wake-On-Lan**; disable **Energy-Efficient Ethernet (EEE)** and **Green Ethernet**.
   - **Ubuntu / Linux:** Ensure `ethtool <iface>` reports `Wake-on: g` (persisted via NetworkManager `802-3-ethernet.wake-on-lan magic` or a `systemd-networkd` `.link` file).
3. **OS Power Settings**
   - **Windows 11:** Disable **Fast Startup** (`HiberbootEnabled = 0`) so manual Start Menu *Shut down* enters true S5, and set **PCI Express → Link State Power Management (ASPM)** to **Off**.
   - *(Optional)* Add a **DHCP reservation** in your router so the target PC's LAN IP stays predictable (Agent LAN discovery also reconciles DHCP IP changes automatically).

</details>

---

## 🔧 Automated Releases & CI/CD

Every push to `main` or version tag (`v*`) triggers [`.github/workflows/release-windows.yml`](.github/workflows/release-windows.yml) on `windows-latest`, creating a dedicated **GitHub Release** with:
- Full xUnit test verification (`dotnet test PcControlDesktop.sln -c Release`) covering protocol serialization, `efibootmgr` & `bcdedit` UEFI boot parsers, dual-boot matching, `~/.ssh/config` block upserting, WoL Magic Packet & subnet math, JSON import/export, and Agent client behavior.
- **Five release packages:** Windows 11 Inno Setup `.exe` Installer, Desktop Standalone Single-File `.exe`, Desktop Lightweight Portable `.zip`, **Windows Agent (`win-x64.exe`)**, and **Linux Agent (`linux-x64`)**.
- Unified SHA-256 verification checksums (`PC-Control-Desktop-<tag>-checksums.sha256`) covering all 5 binaries and an automatic per-version commit changelog.

<details>
<summary><strong>📁 Project Structure</strong></summary>

```text
pc-control-desktop/
├── .github/workflows/release-windows.yml  # Automated tests, Desktop + Win/Linux Agent packages & Releases
├── installer/PcControlDesktop.iss         # Inno Setup 6 Windows 11 per-user installer script
├── docs/                                  # Hero banner, app icon, 5-tab screenshots & tray showcase
├── config.example.json                    # Safe v2.0 dual-boot starter config template (zero secrets)
├── Build.ps1                              # Local Desktop, Standalone & cross-platform Agent publisher
├── Manage-Shortcuts.ps1 / .bat            # Interactive Start Menu & Desktop shortcut manager
├── tools/IconGen/                         # Vector app icon, tray sheet & hero banner generator
├── tests/PcControlDesktop.Tests/          # xUnit test suite (protocol, UEFI boot, WoL, config & agent)
└── src/
    ├── PcControl.Protocol/                # Zero-NuGet shared protocol, discovery, UEFI parsers & DTOs
    ├── PcControlAgent/                    # Zero-NuGet cross-platform Windows & Linux LAN Agent daemon
    │   ├── Program.cs / AgentEndpoints.cs # Kestrel TLS 1.3 HTTPS & WebSocket server
    │   ├── CertAndAuthStore.cs            # Auto ECDSA P-256 cert, 6-digit pairing, Bearer tokens & LAN guard
    │   ├── LanDiscoveryService.cs         # UDP 47821 LAN discovery responder & beacon broadcaster
    │   ├── TcpTunnelProxy.cs              # Loopback-only WebSocket TCP port bridge (/ws/tunnel)
    │   ├── SshSetupService.cs             # 1-click SSH authorized_keys provisioning & key auditing
    │   ├── ServiceInstaller.cs            # CLI (install/uninstall/pair/status) + Windows SCM & systemd
    │   └── Services/                      # BootManager, PowerAndKeepAwake, DisplayAndVram, ServicesAndScripts, Session1Helper
    └── PcControlDesktop/                  # Native Windows 11 .NET 9 WPF Fluent client
        ├── Assets/Icons/                  # Multi-resolution app.ico & app_256.png
        ├── Dialogs/                       # PairAgentDialog, ScriptConsoleWindow, RemoteFileBrowserDialog, ScriptEditorDialog, PortForwardDialog & JsonImportDialog
        ├── Interop/                       # DWM Mica/OLED backdrop, Kernel Job Object, TCP PID verifier
        ├── Models/                        # Dual-boot workspaces, Agent config, display, services, scripts & bridge models
        ├── Services/                      # AgentDiscoveryService, AgentClient, AgentTunnelService, BridgeTunnelRouter,
        │                                  # PowerController, RemoteKeepAwakeService, RemoteDisplayController, RemoteServicesController,
        │                                  # RemoteConsoleStreamService, SshTunnelService, EndpointMonitorService, ConfigService,
        │                                  # SshConfigService, StartupService, TrayIconRenderer & TrayIconManager
        ├── App.xaml / .cs                 # Single-instance mutex, CLI flags & live OS theme sync
        ├── ThemeManager.cs                # Auto, Dark Mica, Midnight OLED & Light Mica palettes
        ├── TrayMenuWindow.xaml / .cs      # Native Windows 11 Fluent tray flyout with dual-boot switcher
        └── MainWindow.xaml / .cs          # 5-tab Fluent command center (Power, Display, Services, Bridge, Settings)
```

</details>
