English | [简体中文](../../zh-CN/dotrack-plugin-mirror/进阶与运维.md)

# Advanced, Security & Operations

This guide covers persistent background services, workspace sandboxing, zero-trust security policies, detached self/fleet updates, configuration precedence, and control-plane observability. For relay server deployment and `agents.json` administration, see the [Self-Hosted Go Relay Guide](relay.md).

---

## 1. User-Level Background Services (No Admin / No `sudo`)

Run `dotrack mirror up --background` (`-b`) on an agent host to register and start a user-level background service that auto-reconnects after network drops or sleep/wake. The launcher executes `dotrack --profile <profile> mirror up --no-join-code --skip-probe ...` with `DOTRACK_MIRROR_HOSTING_MODE=service` (preventing new join codes on reboot), writing logs (zero secrets) to `<DataDir>/mirror/logs/agent-<profile>.log`.

| Platform | User-Level Mechanism | Service Definition / Launcher Path |
| --- | --- | --- |
| Windows | User Scheduled Task `schtasks /SC ONLOGON` (headless, no console window; task `DotrackMirrorAgent-<profile>`) | `<DataDir>/mirror/service/run-agent-<profile>.cmd` |
| macOS | `launchd` LaunchAgent (`launchctl`) | `~/Library/LaunchAgents/io.dotrack.mirror.agent.<profile>.plist` |
| Linux | `systemd --user` unit (auto-falls back to a detached background process when `systemctl` or user D-Bus is unavailable) | `$XDG_CONFIG_HOME/systemd/user/dotrack-mirror-agent-<profile>.service` |

```bash
# Inspect status, tail logs (1–5000 lines, default 50), stop/start, or uninstall
dotrack mirror service status [--output json]
dotrack mirror service logs --lines 100
dotrack mirror service stop
dotrack mirror service start
dotrack mirror service uninstall
```

> **Container fallback boundary**: In Linux containers without `systemd`, `mirror up -b` falls back to a `detached` process. `service status`, `logs`, and `stop` (or `disconnect --agent`) still work, but the agent will not auto-start after a container restart unless invoked in your container entrypoint.
>
> **Applying policy or argument changes**: After editing `policy.json`, run `service stop` then `service start`. To change CLI flags (such as `--workdir` or `--allow`), run `service stop` and re-run `dotrack mirror up -b ...` with the new flags.

---

## 2. Default Workspace & Sandboxing

When `--workdir` is omitted, `mirror up` (including `-b`) and `mirror service install` automatically create and use **`~/.dotrack/workspace`** (avoiding `System32` or `/` under background schedulers).

- **Resolution precedence (highest → lowest)**: CLI `--workdir` > env `DOTRACK_MIRROR__WORKDIR` > Profile `workDir` > host config `mirror:workDir` > default `~/.dotrack/workspace` (`~` expanded; missing directory from a non-default source exits with code `2`).
- **Overlap guard**: If the workspace overlaps the host config or data directory (same, parent, or child), `stderr` warns with `[mirror:workspace_overlap]`.
- **Workspace sandbox (`--workspace-only`)**: Pass `--workspace-only` (or persist `mirror:restrictToWorkspace=true` / `DOTRACK_MIRROR__RESTRICTTOWORKSPACE=true`) to confine both `allowedCwds` and default `allowedTransferRoots` to the active workspace. Conflicting out-of-workspace `--allow-cwd` or `policy.json`/`devicePolicies` entries fail fast with exit code `2`.

```bash
# Persistent background agent locked inside a custom workspace
dotrack mirror up -b --workdir /workspace --workspace-only

# Read-only workspace inspection (path, source, free space, sandbox flag, stale update dirs)
dotrack mirror workspace [show] [--output json]

# Preview and remove top-level non-symlink .dotrack-mirror-update-* staging directories
dotrack mirror workspace clean --dry-run
dotrack mirror workspace clean --output json
```

---

## 3. Zero-Trust Security Model, Revocation & Allowlist Policies

### 3.1 Unified Ed25519 Identity & MITM-Resistant E2EE

Each machine maintains **one** Ed25519 key pair (private seed stored exclusively in `ISecretStore` under `device-private-key`; public metadata in `<DataDir>/mirror/device.json`) used for `/tunnel/v1` challenge-response auth, read-only relay API signing, pairing/short-lived token exchange, and E2EE handshake signing.

- **MITM-resistant E2EE**: Uses X25519 + HKDF-SHA256 + AES-256-GCM. The agent signs both ephemeral X25519 keys with its Ed25519 private key in `EXEC_STARTED.e2ee`; the controller verifies the signature against the pinned public key in `paired-targets.json`, failing closed with `e2ee_handshake_failed` (exit `255`) on any mismatch.
- **Silent token refresh**: After pairing, the controller caches short-lived grant tokens (`device-grant-token:<agentId>`, default 10 min TTL) and refreshes them silently via Ed25519 challenge-exchange upon expiry or agent restart.

```bash
# Initialize, inspect public key & fingerprint (for relay `agent add`), or rotate keys
dotrack mirror device init [--id <deviceId>] [--label <name>]
dotrack mirror device show [--output json]
dotrack mirror device rotate --label "Host-2026"
```

> Identifier rules: `deviceId` matches `^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$` (4–64 chars); `agentId` is 2–64 chars (defaults to `deviceId`); `alias` is 1–64 chars. Rotating keys clears cached grant tokens; agents must also update the relay via `agent rotate` and controllers must re-pair with `join --force-pair`.

### 3.2 Bidirectional Disconnect & Trust Revocation

```bash
# Agent side (inspect stream/device IDs with `dotrack mirror status` first)
dotrack mirror disconnect --stream <streamId>            # Abort one active stream
dotrack mirror disconnect --device <deviceId>            # Kick all streams for a controller (keep trust)
dotrack mirror disconnect --device <deviceId> --revoke   # Kick and permanently revoke trust
dotrack mirror disconnect --agent                        # Gracefully stop the local agent

# Agent trust registry (terminates live process trees & relay streams immediately; persists offline too)
dotrack mirror trust list [--include-revoked] [--output json]
dotrack mirror trust revoke <deviceId>

# Controller side unbind (equivalent to `mirror hosts remove`)
dotrack mirror disconnect --host <alias-or-id> [--timeout 10]
```

### 3.3 Command Allowlists & JSON Policy Files

`mirror up` defaults to `unrestricted` mode. Passing `--allow` or setting non-empty `allowedCommands` in `--policy-file` switches to strict **`allowlist` mode**: `--shell` is disabled by default, and dangerous injection env vars (`PATH`, `PATHEXT`, `LD_PRELOAD`, `LD_LIBRARY_PATH`, `LD_AUDIT`, `DYLD_*`, `NODE_OPTIONS`, `PYTHONSTARTUP`/`PYTHONPATH`/`PYTHONHOME`, `DOTNET_STARTUP_HOOKS`, `CORECLR_PROFILER*`, `BASH_ENV`, `ENV`, `IFS`, `GIT_SSH_COMMAND`, `GIT_EXEC_PATH`, `PERL5OPT`, `RUBYOPT`, `JAVA_TOOL_OPTIONS`) are blocked unless explicitly listed in `allowedEnvKeys`.

Example policy file (`/etc/mirror-agent/policy.json`; CLI flags merge/override file settings):

```json
{
  "allowShell": false,
  "allowedCommands": ["git", "dotnet", "docker"],
  "deniedCommands": ["rm", "shutdown"],
  "allowedCwds": ["/workspace", "/srv/builds"],
  "allowedEnvKeys": ["LC_ALL", "PYTHONUTF8"],
  "exposeTools": ["git", "dotnet", "docker"],
  "requireE2ee": true,
  "allowFileUpload": true,
  "allowFileDownload": true,
  "allowedTransferRoots": ["/workspace"],
  "maxFileSizeBytes": 1073741824,
  "devicePolicies": {
    "ci-readonly-a3f9c2": {
      "allowShell": false,
      "allowedCommands": ["git"],
      "allowedCwds": ["/workspace"],
      "allowFileUpload": false,
      "requireE2ee": true
    }
  }
}
```

- Omitted defaults: `allowShell` defaults to `true` in unrestricted mode and `false` in allowlist mode; `allowFileUpload` / `allowFileDownload` default to `true`; `allowedTransferRoots` inherits `allowedCwds`; non-null fields under `devicePolicies.<deviceId>` override top-level defaults per controller.
- All execution and policy decisions append to `<DataDir>/mirror/audit.jsonl` (Unix `0600`; logs env var keys only, never values or secrets).

### 3.4 Relay Discovery & Capability Inspection

```bash
# Query online agents and declared capabilities (alias: caps)
dotrack mirror targets -r https://relay.example.com --tag linux
dotrack mirror capabilities [agentId] -r https://relay.example.com --output json

# Optional: manage relay API Bearer token (when unset, registered agents auto-sign requests with Ed25519 headers)
printf '%s' "$MIRROR_RELAY_API_TOKEN" | dotrack mirror auth set relay-api-token --token-stdin
dotrack mirror auth show
dotrack mirror auth clear relay-api-token
```

---

## 4. Self-Update, Remote Fleet Update & Uninstall

### 4.1 Why In-Place Overwrite Fails (3-Stage Detached Update)

Overwriting a running remote agent over `mirror exec` fails due to **Windows file locks on `dotrack.exe` and plugin DLLs**, **process-tree kill cascades** (stopping the old agent kills any upgrade script inside its child tree), and **macOS/Linux versioned path drift**.

`dotrack mirror update` runs strictly on explicit invocation (agents never auto-update silently) using a three-stage detached handoff:

```mermaid
flowchart LR
    S1["Stage 1: Stage & Precheck<br/>Verify SHA-256 + isolated DOTRACK_HOME smoke test<br/>Old agent stays online"] --> S2["Stage 2: Detached Handoff<br/>Windows one-shot schtasks / macOS launchd / Linux systemd or new session"]
    S2 --> S3["Stage 3: Closed-Loop Verify<br/>generation++ and dotrack doctor check"]
    S2 -. On any failure .-> RB["Restore backup & restart previous service"]
```

- **Route 1 (`[bundled]` portable archive)**: Automatically downloads, verifies, prechecks, swaps binaries outside the agent tree, and restarts (macOS keeps the last 2 version folders by default; pass `--prune` to remove old ones).
- **Route 2 (standalone host + `[enabled]` plugin)**: Upgrades the plugin layer (`dotrack plugin upgrade` or offline `.nupkg`), restarts the background service out-of-tree, and prints the host upgrade hint (e.g. `dotnet tool update -g Dotrack.Host`) without mutating global tools unexpectedly.

### 4.2 Local & Remote Fleet Update Commands

```bash
# Local check, online update, or offline archive/.nupkg update
dotrack mirror update --check [--source <baseUrl|github>] [--output json]
dotrack mirror update [--version <semver|latest>] [--source <baseUrl|github>]
dotrack mirror update --archive ./dotrack-plugin-mirror-<ver>-<rid>.zip [--sha256 <hex>]

# Single remote host update or dry-run (requires remote 0.2.8+; tries direct download first, falls back to mirror push)
dotrack mirror update -t win [--version <ver|latest>] [--check|--dry-run] [--verify-timeout 45] [--output json]

# Fleet update (tag filter, concurrency 1–8 default 2; offline hosts are skipped as skipped_offline without failing the batch; exits 255 only if any online host fails, else 0)
dotrack mirror update --all [--tag prod] [--concurrency 2] [--check|--dry-run] [--output json]
```

**Update source precedence (highest → lowest) & custom `--source` layout**:
1. `--archive <path>` (offline `.zip`/`.tar.gz`/`.tgz`/`.nupkg`)
2. `--source <baseUrl|github>`
3. Environment variable `DOTRACK_MIRROR__UPDATEBASEURL`
4. Plugin Profile setting
5. Host config (`dotrack config set mirror:updateBaseUrl https://releases.example.com/dotrack/bundles --base`)
6. Default: GitHub Releases (`leoninew/dotrack-plugins`, highest non-prerelease SemVer matching `dotrack-plugin-mirror-v*`)

Custom `--source <baseUrl>` enforces `https://` (`--allow-insecure-http` for test servers only) and mandatory `checksums.txt` SHA-256 verification. Explicit `--version <ver>` probes `<baseUrl>/dotrack-plugin-mirror-v<ver>/checksums.txt` → `<baseUrl>/<ver>/checksums.txt` → `<baseUrl>/checksums.txt`; `--version latest` reads `<baseUrl>/latest.json` (`{"version":"..."}`) and falls back to flat `checksums.txt`.

**Safety guards**:
- Refuses to stop an unmanaged foreground `mirror up` process (`[mirror:foreground_agent_running]`) unless `--allow-foreground-stop` is passed;
- Blocks updates when `[linked]` local dev plugin is active (`[mirror:linked_plugin_blocked]`);
- Persists non-secret state in `<DataDir>/mirror/update-state.json`. For manual Route 1 fallback, run `service stop` and `disconnect --agent` before overwriting, then `service start`.

### 4.3 Uninstall

```bash
dotrack mirror service uninstall     # Stop & remove background service (if installed)
dotrack mirror shortcut uninstall    # Remove dm shim (if installed)
dotrack config path                  # Locate config/data directories if you want a full wipe
```

Finish by route: for Route 1, delete the extracted program directory; for Route 2, run `dotrack plugin uninstall dotrack-plugin-mirror`.

---

## 5. Configuration Precedence, Control Plane & Storage Paths

### Non-Secret Configuration Precedence (Highest → Lowest)

1. Explicit CLI flag (`-r`, `-t`, etc.)
2. Environment variable (`DOTRACK_MIRROR__*`, e.g. `DOTRACK_MIRROR__RELAYURL`)
3. Paired target entry (`<DataDir>/mirror/paired-targets.json`)
4. Plugin Profile (`<DataDir>/mirror/profiles/<profile>.json`)
5. Host `IConfiguration` (user `config.json` via `--base`, plus read-only `defaults/config.json`)
6. Built-in default (**`relayUrl` has no built-in default** and must be supplied by layers 1–5)

### Secret Storage (`ISecretStore` Scope `dotrack.mirror`)

Secrets are never written in plaintext to `config.json` (DPAPI on Windows, Keychain on macOS, `0600` file fallback on headless Linux when enabled):

| Secret Key | Environment Variable | Purpose |
| --- | --- | --- |
| `device-private-key` | None | Local 32-byte Ed25519 private seed |
| `device-grant-token:<agentId>` | None | Cached short-lived device grant token per agent |
| `relay-api-token` | `DOTRACK_MIRROR_RELAY_API_TOKEN` | Optional Bearer token for `GET /v1/agents*` |

### Control-Plane Observability & Relay Binary Helper

```bash
# Aggregate device identity, live agent state/sessions, workspace, and host summary (schemaVersion: 1, zero secrets)
dotrack mirror status [--output json]

# Stream NDJSON lifecycle events to stderr in foreground mode
dotrack mirror up --events-json

# Relay binary helper (official GitHub Releases do not publish relay binaries; pass your own mirror via --base-url, or run locally built binaries via --binary / --no-download)
dotrack mirror relay download --version 0.1.0 --base-url https://artifacts.internal.example/relay/0.1.0
dotrack mirror relay path --version 0.1.0 --output json
dotrack mirror relay start --binary /opt/dotrack-plugin-mirror-relay --allow-insecure-http --listen 127.0.0.1:8080
dotrack mirror relay status -r http://127.0.0.1:8080
```

Active agents atomically update `<DataDir>/mirror/runtime-state.json` (`pid`, `processStartTimeUtc`, `hostingMode`, `state`, `generation`, `activeSessions`) and consume `<DataDir>/mirror/control-commands.json` for decoupled tooling/UI integration.

### Default Config & Data Directories

Run `dotrack config path` anytime (or set `DOTRACK_HOME` to consolidate everything under one folder):

| Platform | Config Directory | Data & Logs Directory |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%/dotrack/config` | `%LOCALAPPDATA%/dotrack/data` |
| macOS | `~/Library/Application Support/dotrack/config` | `~/Library/Application Support/dotrack/data` |
| Linux | `~/.config/dotrack` | `~/.local/share/dotrack` |

Mirror data lives under `<DataDir>/mirror/`, and the default workspace lives at `~/.dotrack/workspace`.

---

Previous: [Daily Usage](daily-usage.md) | Next: [Command Reference & Troubleshooting](reference-and-troubleshooting.md) | [Quick Start](quickstart.md)
