English | [简体中文](../../zh-CN/dotrack-plugin-mirror/安装与升级.md)

# Install & Upgrade

Regardless of installation route, **`dotrack` is always the single CLI entry point** (subcommand `dotrack mirror`, short alias `dotrack m`). Controllers and agents follow the same installation steps.

## Choose Your Installation Route

```mermaid
flowchart LR
    Start["Install Dotrack Mirror"] --> HasDotrack{"Already have dotrack / .NET SDK,<br/>or planning to use multiple plugins?"}
    HasDotrack -- "No: fastest path to Mirror" --> R1["Route 1: Self-Contained Mirror Archive<br/>(dotrack bundled, extract & run)"]
    HasDotrack -- "Yes: reuse host or manage plugins" --> R2["Route 2: Install dotrack Host<br/>then Install Mirror Plugin"]
    R1 --> Entry["Single Entry Point: dotrack mirror ..."]
    R2 --> Entry
```

| Route | Best For | Requires `.NET SDK`? | Steps |
| --- | --- | --- | --- |
| **Route 1: Self-Contained Mirror Archive (All-in-One)** | Fresh machines or containers without `dotrack` | No | Download `.zip` / `.tar.gz` → extract → configure relay URL → run `dotrack mirror` |
| **Route 2: Install `dotrack` Host + Mirror Plugin** | Hosts that already have `dotrack` or `.NET SDK`, or multi-plugin users | Only for `dotnet tool` | Install `dotrack` (script / `dotnet tool` / archive) → `dotrack plugin install` (NuGet or `.nupkg`) → configure relay URL |

> Looking for the full subcommand and option catalog? See [Command Reference](command-reference.md).

---

## Route 1: Download the Self-Contained Mirror Archive (All-in-One)

The self-contained archive (`~9.5–10.0 MB`) bundles the **`dotrack` host**, **`dotrack-plugin-mirror` plugin**, and Linux headless `0600` secret-file fallback configuration—no `.NET SDK` or `libicu` required.

### Step 1: Download and Extract the Platform Archive

Download the latest release for your platform from [GitHub Releases (`dotrack-plugin-mirror`)](https://github.com/leoninew/dotrack-plugins/releases) (archives are named `dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`, published alongside `dotrack-plugin-mirror.<ver>.nupkg` and `checksums.txt`):

| OS & Architecture | RID | Archive Filename |
| --- | --- | --- |
| Windows x64 (Win 10/11, Server 2019+) | `win-x64` | `dotrack-plugin-mirror-<ver>-win-x64.zip` |
| Windows ARM64 | `win-arm64` | `dotrack-plugin-mirror-<ver>-win-arm64.zip` |
| macOS Apple Silicon (`uname -m` = `arm64`) | `osx-arm64` | `dotrack-plugin-mirror-<ver>-osx-arm64.tar.gz` |
| macOS Intel (`uname -m` = `x86_64`) | `osx-x64` | `dotrack-plugin-mirror-<ver>-osx-x64.tar.gz` |
| Linux x64 (`uname -m` = `x86_64`) | `linux-x64` | `dotrack-plugin-mirror-<ver>-linux-x64.tar.gz` |
| Linux ARM64 (`uname -m` = `aarch64`) | `linux-arm64` | `dotrack-plugin-mirror-<ver>-linux-arm64.tar.gz` |

Download and extract example (replace `<ver>` with the release version, e.g. `0.2.9`):

```bash
# Windows (replace win-x64 with win-arm64 for ARM64)
curl.exe -fLO https://github.com/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v<ver>/dotrack-plugin-mirror-<ver>-win-x64.zip
tar.exe -xf dotrack-plugin-mirror-<ver>-win-x64.zip
cd dotrack-plugin-mirror-<ver>-win-x64

# macOS (replace osx-arm64 with osx-x64 for Intel)
curl -fLO https://github.com/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v<ver>/dotrack-plugin-mirror-<ver>-osx-arm64.tar.gz
tar -xzf dotrack-plugin-mirror-<ver>-osx-arm64.tar.gz
cd dotrack-plugin-mirror-<ver>-osx-arm64

# Linux (replace linux-x64 with linux-arm64 for ARM64)
curl -fLO https://github.com/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v<ver>/dotrack-plugin-mirror-<ver>-linux-x64.tar.gz
tar -xzf dotrack-plugin-mirror-<ver>-linux-x64.tar.gz
cd dotrack-plugin-mirror-<ver>-linux-x64
```

> **Recommended finishing touches**
> - **Long-term setup**: Move the extracted folder to a version-free path (e.g. `C:/Users/<user>/AppData/Local/Programs/dotrack-mirror` on Windows or `~/dotrack-mirror` on macOS/Linux) and add it to `PATH`. Future upgrades can overwrite that folder in place without reconfiguring `PATH` or background services.
> - **macOS Gatekeeper**: If downloaded via a browser, clear quarantine flags inside the extracted directory: `xattr -dr com.apple.quarantine .`.
> - **Verify SHA-256**: Download `checksums.txt` from the same release and verify via `sha256sum --ignore-missing -c checksums.txt` (Linux), `shasum -a 256 -c checksums.txt --ignore-missing` (macOS), or `Get-FileHash -Algorithm SHA256 ./<archive>` (Windows PowerShell).

### Step 2: Verify the Installation

Run inside the extracted directory (prefix with `./` if not yet on `PATH`):

```bash
# Windows
./dotrack.exe plugin list

# macOS / Linux
./dotrack plugin list
```

Seeing `dotrack-plugin-mirror <version> [bundled] commands: mirror` confirms the archive is ready. Proceed to **Configure Your Relay URL** below.

---

## Route 2: Install the `dotrack` Host, Then the Mirror Plugin

Ideal when you already have `dotrack` or `.NET SDK` installed, or want one host managing multiple plugins.

### Step 1: Install the `dotrack` Host (Pick 1 of 3; Skip if Already Installed)

See the [Dotrack Install & Upgrade Manual](https://github.com/leoninew/dotrack/blob/develop/docs/usage/en/dotrack/install-and-upgrade.md) for full details:

- **Option 2-1: .NET Global Tool (requires .NET 8 or 10 SDK)**
  ```bash
  dotnet tool install -g Dotrack.Host
  # Offline directory feed:
  # dotnet tool install -g Dotrack.Host --add-source ./local-feed
  ```
- **Option 2-2: One-Line Installer Script (no `.NET SDK` required)**
  ```bash
  # Linux / macOS
  curl -fsSL https://raw.githubusercontent.com/leoninew/dotrack/develop/scripts/install.sh | sh
  ```
  Windows PowerShell: `irm https://raw.githubusercontent.com/leoninew/dotrack/develop/scripts/install.ps1 | iex`
- **Option 2-3: Standalone `dotrack` Host Archive (no `.NET SDK` required)**
  Download `dotrack-<ver>-<rid>.{zip,tar.gz}` from [Dotrack Releases](https://github.com/leoninew/dotrack/releases), extract `dotrack(.exe)`, and add it to `PATH`.

Verify `dotrack version` works before proceeding.

### Step 2: Install `dotrack-plugin-mirror` (Pick 1 of 2)

Mirror is a Dotrack plugin managed by `dotrack plugin install`, not a standalone `dotnet tool`:

- **Online from NuGet.org (recommended)**:
  ```bash
  dotrack plugin install dotrack-plugin-mirror
  ```
  Append `--version <ver>` or `--source <name-or-url>` as needed.

- **Offline from a local `.nupkg` file**:
  Download `dotrack-plugin-mirror.<ver>.nupkg` from [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) or [NuGet.org](https://www.nuget.org/packages/dotrack-plugin-mirror), then run:
  ```bash
  dotrack plugin install ./dotrack-plugin-mirror.<ver>.nupkg
  ```

> **File extension note**: The standalone offline plugin package is **`.nupkg`**. Platform **`.zip` / `.tar.gz`** archives are the all-in-one bundles from Route 1 with `dotrack` already included.

### Step 3: Verify the Installation

```bash
dotrack plugin list
```

Seeing `dotrack-plugin-mirror <version> [enabled] commands: mirror` confirms success.

- **Headless Linux servers / containers (Route 2 only)**:
  If prompted that no system keyring is available, enable the user-only `0600` secret file fallback once (already enabled by default in Route 1 archives):
  ```bash
  dotrack config set mirror:allowCleartextSecretFallback true --base
  ```

---

## Configure Your Relay URL (Required Once on Agent Hosts)

`dotrack-plugin-mirror` does **not** hardcode a public relay server. First deploy your own Go relay (see the [Self-Hosted Go Relay Guide](../../../../relays/dotrack-plugin-mirror-relay/README.md)) or obtain your team's relay URL.

On each **agent host**, configure the relay URL using any of these 3 methods (controllers do not need this step—`dotrack mirror join <dmj1_...>` automatically extracts and stores the relay URL from the join token):

```bash
# Method 1 (recommended): save globally across all profiles
dotrack config set mirror:relayUrl https://relay.example.com --base

# Method 2: pass -r on first `mirror up` (auto-saved to active profile)
dotrack mirror up -r https://relay.example.com

# Method 3: environment variable override (great for CI / containers)
export DOTRACK_MIRROR__RELAYURL=https://relay.example.com
```

> Teams building private internal archives can optionally bake an internal relay URL at build time via `bash scripts/build-bundle.sh --default-relay https://relay.internal.example` (public builds omit `relayUrl`).

Continue to [Connect & Multi-Host](connect-and-hosts.md).

---

## Upgrading & Uninstalling by Route

Your device identity, paired host inventory, and settings live in your user data directory and are preserved across upgrades.

### Upgrading

Use the built-in local self-update command `dotrack mirror update` (auto-detects Route 1 portable bundles vs Route 2 installed plugins, enforces `checksums.txt` SHA-256 verification, runs an isolated `DOTRACK_HOME` precheck, and rolls back automatically on swap failure; see the [Self-Update Guide](../../../guides/mirror-update-guide.md)):

```bash
# Check only (no disk writes or restarts)
dotrack mirror update --check [--source <baseUrl|github>] [--output json]

# Local self-update (defaults to GitHub Releases; configure mirror:updateBaseUrl or --source for custom endpoints)
dotrack mirror update [--version <semver|latest>] [--source <baseUrl|github>]

# Offline bundle archive or .nupkg upgrade (optional --sha256 verification)
dotrack mirror update --archive ./dotrack-plugin-mirror-<ver>-<rid>.zip [--sha256 <hex>]
```

- **Manual fallback (Route 1 archive)**:
  - Stop any running service or foreground agent (`dotrack mirror service stop` / `dotrack mirror disconnect --agent`), extract the new archive over your fixed directory, then run `dotrack mirror service start`.
  - Plugin-layer only: `dotrack plugin upgrade dotrack-plugin-mirror` (or offline `dotrack plugin install ./dotrack-plugin-mirror.<ver>.nupkg`).
- **Route 2 (Host + Plugin)**:
  - `dotrack mirror update` delegates the plugin-layer update (`dotrack plugin upgrade` or offline `.nupkg`) and prints the host upgrade hint (e.g. `dotnet tool update -g Dotrack.Host`) without modifying global tools automatically.
- **Custom source configuration (no hardcoded private endpoints)**: `dotrack config set mirror:updateBaseUrl https://releases.example.com/dotrack/bundles --base` (or env `DOTRACK_MIRROR__UPDATEBASEURL`).
- Remote single-host and fleet updates (requires remote hosts running `dotrack-plugin-mirror 0.2.8+`; direct pull first, automatic `mirror push` fallback for `--archive` or network failures, followed by `generation` + `doctor` verification):
  ```bash
  # Remote single-host update, check, or dry-run
  dotrack mirror update -t <alias|agentId> [--version <ver|latest>] [--source <baseUrl|github>] [--check|--dry-run] [--output json]

  # Remote fleet update (tag filter, bounded concurrency; offline hosts are skipped cleanly)
  dotrack mirror update --all [--tag <tag>] [--concurrency 2] [--verify-timeout 45] [--check|--dry-run] [--output json]
  ```

### Uninstalling

```bash
# 1. Stop and uninstall background service (if installed)
dotrack mirror service uninstall

# 2. Remove optional dm shortcut (if installed)
dotrack mirror shortcut uninstall

# 3. Inspect config & data paths (if you also want to wipe keys and paired hosts)
dotrack config path
```

Then finish according to your route:
- **Route 1**: Delete the extracted program folder (and optionally the config/data folders from step 3).
- **Route 2**: Run `dotrack plugin uninstall dotrack-plugin-mirror` (to remove the host too, see the [Dotrack Install & Upgrade Manual](https://github.com/leoninew/dotrack/blob/develop/docs/usage/en/dotrack/install-and-upgrade.md)).

---

Next: [Connect & Multi-Host](connect-and-hosts.md) | Full options: [Command Reference](command-reference.md) | [Mirror Home](README.md)
