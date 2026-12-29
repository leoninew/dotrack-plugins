English | [简体中文](../../zh-CN/dotrack-plugin-mirror/快速开始.md)

# Dotrack Mirror Quick Start (End-to-End)

Dotrack Mirror is the cross-network remote execution and file transfer plugin for Dotrack (`dotrack mirror`, short alias `dotrack m`).

As long as both machines can reach your own lightweight Go relay (`dotrack-plugin-mirror-relay`), they can connect across NAT and firewalls—**no public IP, router port forwarding, or inbound firewall rules required**. It runs across Windows, macOS, and Linux with end-to-end encryption (E2EE) enabled by default.

> **Boundaries**: One machine can act as both an agent and a controller simultaneously. Interactive PTY/TUI apps (`vim`, `top`, interactive password prompts) are not supported, and no public relay is hardcoded.

## How It Works End-to-End

```mermaid
flowchart LR
    B["Controller B<br/>(mirror join / exec / cp)"] <-->|"HTTPS / WSS<br/>(E2EE ciphertext by default)"| R["Self-Hosted Go Relay<br/>(dotrack-plugin-mirror-relay)"]
    A["Agent A<br/>(mirror up)"] -->|"Outbound WSS only<br/>(zero inbound ports)"| R
```

- **Agent A**: Connects outbound to your relay and issues a 15-minute single-use `dmj1_...` join token (embedding the relay URL and public key fingerprint).
- **Controller B**: Pastes the token to pair with Ed25519 fingerprint pinning, then executes commands and transfers files without separate relay configuration.
- **Self-Hosted Relay**: Handles authentication registry and blind ciphertext forwarding; it never stores private keys, plaintext commands, or file contents.

---

## Five Steps from Zero to Working

Below, **Host A** is the remote agent and **Host B** is your controller.

### Step 1: Prepare Your Relay URL

`dotrack-plugin-mirror` ships with no hardcoded public relay, and GitHub Releases does not publish prebuilt relay binaries (build from `relays/dotrack-plugin-mirror-relay/` using Go 1.24+ or Docker). Pick one setup:

- **Cross-network / Production (Recommended)**: Deploy `dotrack-plugin-mirror-relay` via Docker or a single binary following the [Self-Hosted Go Relay Guide](relay.md) to get an HTTPS endpoint (for example `https://relay.example.com`).
- **Local / Trusted LAN Quick Trial** (trusted networks only): After building `dotrack-plugin-mirror-relay` per the [Self-Hosted Go Relay Guide](relay.md), start plain HTTP mode explicitly:
  ```bash
  # Use 127.0.0.1:18080 for same-host testing, or 0.0.0.0:18080 and the host LAN IP when connecting from a second LAN machine
  ./dotrack-plugin-mirror-relay serve --listen 127.0.0.1:18080 --allow-insecure-http
  ```

Confirm the relay is healthy (replace with your actual relay URL; expected `{"status":"ok",...}`):

```bash
curl -fsS https://relay.example.com/healthz
# For local plain HTTP trial: curl -fsS http://127.0.0.1:18080/healthz
```

### Step 2: Install Mirror on Host A and Host B

Both hosts use the same installation route, and the CLI entry point is always `dotrack`:

| Route | Best For | `.NET SDK` Needed | How to Install |
| --- | --- | --- | --- |
| **Route 1: All-in-One Archive (`.zip` / `.tar.gz`)** | No `dotrack` yet; extract and run on any machine or container | No | Download the platform archive (`~9.5–10 MiB`, bundles `dotrack` + headless Linux `0600` key fallback) from [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) |
| **Route 2: Existing `dotrack` Host + Plugin** | Already have `dotrack` / `.NET SDK`, or managing multiple plugins | Only for `dotnet tool` | Install `dotrack`, then run `dotrack plugin install` |

#### Route 1: Using the Platform Archive (`.zip` / `.tar.gz`, Ready Out of the Box)

Download the matching archive from [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) (replace `<ver>`, e.g. `0.2.9`):

| OS & Architecture | Archive Filename |
| --- | --- |
| Windows x64 / ARM64 | `dotrack-plugin-mirror-<ver>-win-x64.zip` / `win-arm64.zip` |
| macOS Apple Silicon / Intel (`uname -m`: `arm64` / `x86_64`) | `dotrack-plugin-mirror-<ver>-osx-arm64.tar.gz` / `osx-x64.tar.gz` |
| Linux x64 / ARM64 (`uname -m`: `x86_64` / `aarch64`) | `dotrack-plugin-mirror-<ver>-linux-x64.tar.gz` / `linux-arm64.tar.gz` |

```bash
# Windows (use win-arm64 on ARM64)
curl.exe -fLO https://github.com/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v<ver>/dotrack-plugin-mirror-<ver>-win-x64.zip
tar.exe -xf dotrack-plugin-mirror-<ver>-win-x64.zip && cd dotrack-plugin-mirror-<ver>-win-x64
./dotrack.exe plugin list

# macOS (use osx-x64 on Intel; if Gatekeeper blocks browser downloads, run `xattr -dr com.apple.quarantine .`)
curl -fLO https://github.com/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v<ver>/dotrack-plugin-mirror-<ver>-osx-arm64.tar.gz
tar -xzf dotrack-plugin-mirror-<ver>-osx-arm64.tar.gz && cd dotrack-plugin-mirror-<ver>-osx-arm64
./dotrack plugin list

# Linux (use linux-arm64 on ARM64)
curl -fLO https://github.com/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v<ver>/dotrack-plugin-mirror-<ver>-linux-x64.tar.gz
tar -xzf dotrack-plugin-mirror-<ver>-linux-x64.tar.gz && cd dotrack-plugin-mirror-<ver>-linux-x64
./dotrack plugin list
```

- Run commands right from the extracted directory with `./dotrack.exe` (Windows) or `./dotrack` (macOS/Linux); for long-term use, move the folder to a version-free path and add it to `PATH` (examples below write `dotrack`).
- Expected `plugin list` output includes `dotrack-plugin-mirror <version> [bundled]`. Optional SHA-256 verification via `checksums.txt`: `sha256sum --ignore-missing -c checksums.txt` (Linux) or `shasum -a 256 -c checksums.txt --ignore-missing` (macOS).

#### Route 2: Existing `dotrack` Host + Plugin

If `dotrack` is not installed yet, choose any method (full details in the [Dotrack Install & Upgrade Manual](https://github.com/leoninew/dotrack/blob/develop/docs/usage/en/dotrack/install-and-upgrade.md)):
- `.NET` global tool: `dotnet tool install -g Dotrack.Host`
- Installer script (no `.NET SDK`): Linux/macOS `curl -fsSL https://raw.githubusercontent.com/leoninew/dotrack/develop/scripts/install.sh | sh`; Windows PowerShell `irm https://raw.githubusercontent.com/leoninew/dotrack/develop/scripts/install.ps1 | iex`

Then install and verify the plugin (expected output includes `dotrack-plugin-mirror <version> [enabled]`):

```bash
# Online from NuGet.org (or offline: dotrack plugin install ./dotrack-plugin-mirror.<ver>.nupkg)
dotrack plugin install dotrack-plugin-mirror
dotrack plugin list
```

On headless Linux servers using Route 2, if secret storage is unavailable, enable the `0600` file fallback once:

```bash
dotrack config set mirror:allowCleartextSecretFallback true --base
```

### Step 3: Configure Your Relay and Bring Host A Online

Set your relay URL once on Agent A (`--base` applies across all profiles) and bring it online:

```bash
# Configure once globally (or pass -r https://relay.example.com on first `mirror up`)
dotrack config set mirror:relayUrl https://relay.example.com --base

# Come online in foreground and print a 15-minute single-use dmj1_... join token
dotrack mirror up
```

Expected output (while running in foreground, press `i`+Enter for a new token, `s`+Enter for status, or `q`+Enter to stop cleanly):

```text
  Version     : 0.2.9
  Agent ID    : win-office-a3f9c2
  Relay       : https://relay.example.com
  Fingerprint : 0123456789abcdef
  Expires At  : 2026-12-29T08:45:00Z (900s, uses=1)
Run on client host:
  dotrack mirror join dmj1_eyJ2Ijox...
```

> To run Host A persistently as a user-level background service (no admin/`sudo` required, starts on login), use `dotrack mirror up --background` (`-b`).

### Step 4: Pair from Host B

Paste the `dmj1_...` token on Controller B and assign a short local alias with `--as` (the relay URL is embedded in the token, so no relay config is needed here):

```bash
dotrack mirror join dmj1_eyJ2Ijox... --as win
```

Pairing automatically verifies the agent's Ed25519 fingerprint, enables E2EE by default, runs an end-to-end ping, and sets `win` as your default target.

> To keep tokens out of shell history, pass via stdin or env var: `printf '%s\n' '<dmj1_...>' | dotrack mirror join - --as win` or `DOTRACK_MIRROR_JOIN_TOKEN='<dmj1_...>' dotrack mirror join --as win`.

### Step 5: Run Remote Commands and Transfer Files

```bash
# Run commands on Host A (always place remote commands and flags after --)
dotrack mirror exec -- hostname
dotrack mirror exec -- whoami

# Upload and download files (relative remote paths resolve against Host A's ~/.dotrack/workspace)
dotrack mirror cp ./notes.txt win:notes.txt
dotrack mirror cp win:notes.txt ./notes-back.txt
```

Want shorter commands? Add `dotrack` to your `PATH` and run `dotrack mirror shortcut install` once—then use `dm hostname`, `dm @win whoami`, and `dm cp ./notes.txt win:notes.txt`.

---

## Manual Map (Where to Go Next)

| Guide | What It Covers |
| --- | --- |
| **[Daily Usage](daily-usage.md)** | Multi-host management across relays, inviting extra controllers, `dm` shortcuts & command aliases, remote `exec`/`--shell`/`--detach` jobs, and `cp`/`push`/`pull` file & directory transfers |
| **[Advanced, Security & Operations](advanced.md)** | User-level background services, workspace & sandboxing, Ed25519/E2EE & allowlist policies, revocation & disconnect, 3-stage detached self/fleet updates, config precedence, and uninstall |
| **[Command Reference & Troubleshooting](reference-and-troubleshooting.md)** | Complete subcommand catalog, full `mirror up` & common options/defaults, exit & `[mirror:...]` error codes, and symptom-based troubleshooting |
| **[Self-Hosted Go Relay Guide](relay.md)** | Relay build, Docker/TLS/Nginx & Caddy deployment, `agents.json` Schema v2 registry, and complete flags/endpoints |
