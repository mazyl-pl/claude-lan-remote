# claude-lan-remote

**Let Claude Code control every Windows PC on your local network: run commands, take screenshots, click, type and move files.**

You install a small agent on each PC you want to control. On your own PC, an MCP server finds those agents on the LAN automatically, with no IP addresses or VPN to set up. A desktop panel lists the PCs and shows live screen previews and everything Claude does. Agents update themselves over the network.

> Not affiliated with or endorsed by Anthropic. "Claude" only describes what the tool is built for; it works with any MCP client.

```
 Your PC (controller)                                 Other PCs on the LAN
┌─────────────────────────────┐   UDP 47801 discovery  ┌──────────────────────────┐
│ Claude Code ─ stdio ─ LanMcp├───────────────────────►│ LanAgent (tray icon)     │
│                    LanPanel ├───────────────────────►│  runs in the user session│
└─────────────────────────────┘   TCP 47800 commands   └──────────────────────────┘
```

## Features

- **Zero-config discovery.** PCs show up automatically because agents answer a UDP broadcast.
- **Commands.** Run PowerShell, pwsh or cmd and get stdout, stderr and the exit code, with a timeout.
- **Screen and input.** Take screenshots of any monitor, with the cursor drawn in. Click, drag, scroll, type Unicode text, press key combos, and list or focus windows. This works because the agent runs inside the logged-in user's desktop session, which plain SSH and WinRM cannot reach.
- **Zoom.** Capture a region of the previous screenshot, enlarged, to read small text and hit tiny buttons.
- **File transfer and clipboard.** Upload and download files up to 200 MB. Read and write the clipboard (text, images, file lists).
- **Talk to the person at the PC.** `ask_user` shows a question with buttons or a text box on the remote PC and returns the answer. `notify_user` shows a notification.
- **System status.** CPU, RAM, disks, battery, the active window and how long the user has been idle, so Claude can tell whether someone is working.
- **Processes.** List them with CPU and memory use, and force-close by PID or name.
- **Power.** Lock, sleep, log off, restart or shut down (with a delay you can cancel). Wake remembered PCs with Wake-on-LAN.
- **Fleet commands.** `run_command` with `computer: "*"` runs on every online PC in parallel.
- **Encrypted traffic.** Each session uses AES-256 and HMAC-SHA256 keys derived from the shared token, and both sides prove they know the token.
- **Visible and stoppable.** The controlled PC shows a tray icon: idle, being controlled, or paused. Its status window lists who connected and every action taken. One click pauses control.
- **Controller panel.** One window lists the PCs on the LAN, including remembered offline ones, and shows a live preview you can click into (remote mouse, typing, key combos). It also has quick commands, a status line, Wake-on-LAN and a log of Claude's actions.
- **Agent auto-update.** After you rebuild, the panel and the MCP server push the new agent to outdated PCs. The agent verifies the SHA-256 hash, swaps its exe and restarts in about a second.
- **Version check.** The panel and the MCP server tell you when a newer version is published on GitHub.
- **No dependencies.** Plain C# 5, compiled with the `csc.exe` that ships with every Windows (.NET Framework 4.x). There is no Python, Node or NuGet. The agent installs from a single setup exe.

## MCP tools

| Tool | What it does |
|---|---|
| `list_computers` | Discover agents on the LAN |
| `computer_info` | OS, user, elevation, lock state, monitors |
| `run_command` | Run PowerShell, pwsh or cmd and return the output |
| `screenshot` | Capture a screen. Later click coordinates refer to this image |
| `click`, `move_mouse`, `drag`, `scroll` | Mouse input |
| `type_text`, `press_keys` | Keyboard input (`ctrl+c`, `win+r`, ...) |
| `list_windows`, `focus_window` | Window management |
| `upload_file`, `download_file` | File transfer |
| `system_status` | CPU, RAM, disks, battery, user idle time, active window |
| `list_processes`, `kill_process` | Process management |
| `get_clipboard`, `set_clipboard` | Clipboard |
| `notify_user`, `ask_user` | Talk to the person at the remote PC |
| `power` | Lock, sleep, log off, restart, shut down, cancel |
| `wake_computer` | Wake-on-LAN |
| `update_agents` | Push the newest agent build |

## Quick start

**1. Build it on your controller PC:**

```powershell
git clone https://github.com/mazyl-pl/claude-lan-remote
cd claude-lan-remote
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

The first build generates a random shared token and creates these files:

- `dist\LanRemoteSetup.exe`: the agent installer, with your token embedded
- `dist\mcp\LanMcp.exe`: the MCP server
- `dist\mcp\LanPanel.exe`: the controller panel. The build also adds a desktop shortcut for it.

Pass `-OutDir <folder>` to build somewhere other than `.\dist`. A folder that already has a `config.json` keeps its token.

**2. Register the MCP server with Claude Code:**

```powershell
claude mcp add lan-remote --scope user -- "C:\path\to\dist\mcp\LanMcp.exe"
```

**3. Install the agent on each PC you want to control.** Copy `dist\LanRemoteSetup.exe` to the PC, run it and click **Install**. The installer does the following:

- copies the agent to `Program Files`
- adds firewall rules for Private and Domain networks only
- registers an at-logon task
- adds a Start menu shortcut and an *Apps* entry you can use to uninstall
- offers to switch a *Public* network to *Private*

**4. Ask Claude.** For example: *"list computers on the network"*, *"take a screenshot of the laptop"* or *"check free disk space on all PCs"*.

## Updating

- **Agents:** run `build.ps1` again. The panel (every 5 s) and the MCP server (during discovery) push the new agent to every PC that runs a different build. You only need to copy the setup exe once.
- **New releases:** the panel shows `⬆ New version X on GitHub` in its toolbar, and `list_computers` mentions it too. They check the latest GitHub release, or the `VERSION` file on `main` if there is no release yet. The check runs at most every 6 hours. Turn it off with `"check_updates": false` in `config.json`.
- **Releasing a new version (maintainers):** bump `VERSION`, commit, then tag and publish a GitHub release named `vX.Y.Z`.

## Security

This tool gives **full control** of every machine the agent runs on.

- Requests are authenticated in both directions with HMAC-SHA256 challenge-response, using a shared 256-bit token. Agents also prove they know the token during discovery.
- Since 1.1, traffic is encrypted. Each session derives fresh AES-256 and HMAC keys from the token and both nonces. Messages are encrypt-then-MAC with a direction byte and a sequence number, so replayed or reordered messages are rejected. 1.0 agents use plaintext until they auto-update.
- Use it only on a network you trust, such as your home LAN. Never expose the ports to the internet.
- `LanRemoteSetup.exe` and `config.json` contain your token. Treat them like a password. `.gitignore` keeps them out of git.
- The firewall rules are limited to the Private and Domain profiles.
- The agent runs with the user's highest privileges, which means elevated for admin accounts. Self-update needs this.
- The person at the controlled PC always sees the tray icon and can pause or quit the agent.

## Configuration

`dist\mcp\config.json` on the controller:

```json
{ "token": "...", "hosts": ["192.168.1.50"], "agent_package": null, "check_updates": true }
```

- `hosts`: optional extra IPs or hostnames to try where broadcast doesn't reach the agents.
- `agent_package`: the agent exe that auto-update pushes. The default is `..\agent\LanAgent.exe`.
- `check_updates`: whether to check GitHub for newer versions.

In the agent's `config.json`, `name` sets the display name. The installer asks you for it.

Ports: UDP 47801 for discovery and TCP 47800 for commands. Logs are in `%LOCALAPPDATA%\LanRemote\` (`agent.log` and `mcp.log`).

## Project layout

```
VERSION            current version (compiled into all programs)
build.ps1          builds everything with the built-in csc.exe
install-agent.ps1  alternative script-based agent install
src/Common.cs      protocol, HMAC, JSON helpers                (all)
src/Client.cs      discovery, requests, auto-updater, GitHub check (MCP, panel)
src/Agent.cs       agent: commands, screen, input, files, self-update
src/AgentExtras.cs agent: system status, processes, clipboard, ask/notify, power
src/AgentUi.cs     agent tray icon and status window
src/Mcp.cs         stdio MCP server (JSON-RPC 2.0)
src/McpExtras.cs   MCP tools added in 1.1
src/Panel.cs       controller panel
src/Setup.cs       single-file installer (embeds the agent and the token)
```

## Limitations

- Windows only, on both the controller and the agents.
- When the screen is locked or a UAC prompt is showing (the secure desktop), screenshots and input can't reach it.
- Wake-on-LAN must be enabled in the PC's BIOS/UEFI and network adapter, and usually works only over Ethernet.
- The exe files are unsigned, so Windows SmartScreen warns on first run.

## Po polsku

Pozwala Claude Code sterować komputerami z Windowsem w sieci lokalnej: wykonywać komendy, robić zrzuty ekranu, sterować myszą i klawiaturą oraz przesyłać pliki.

1. Na swoim komputerze uruchom `build.ps1`.
2. Dodaj serwer MCP do Claude Code komendą `claude mcp add ...` (patrz wyżej).
3. Na każdym komputerze, którym chcesz sterować, uruchom `LanRemoteSetup.exe` i kliknij „Zainstaluj”.

Komputery wykrywają się w sieci same. Agenci aktualizują się automatycznie, a Panel pokazuje, kiedy na GitHubie jest nowa wersja.

## License

MIT
