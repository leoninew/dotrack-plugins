English | [简体中文](mirror-usage.zh-CN.md)

# Dotrack Mirror Usage and Operations Guide

This guide covers **`dotrack-plugin-mirror`** (project `Dotrack.Plugin.Mirror`, top-level command `dotrack mirror`, short alias `dotrack m`) and the lightweight Go relay `dotrack-plugin-mirror-relay`: dual-channel installation (self-contained bundled archives and NuGet plugin installation), one-step self-hosted relay configuration, three-step pairing (`up`/`join`), one-to-many multi-host management (`hosts`/`use`/`cp <alias>:`), user-level background service hosting (`service`), the cross-platform `dm` shim (`shortcut`), UI-ready control-plane observability and symmetric disconnect (`status`/`disconnect`/`--events-json`/`runtime-state.json`), unified dual-role Ed25519 device identity, zero-trust device pairing and revocation, execution policy allowlists and capability discovery, anti-MITM end-to-end encryption (E2EE), background async jobs, production relay deployment, and local build/test workflows.

Related docs: [User Guide](../usage/en/dotrack-plugin-mirror/README.md) · [`mirror-v1` Protocol Specification](../../protocol/mirror-v1/SPEC.md) · [Go Relay Self-Hosting README](../../relays/dotrack-plugin-mirror-relay/README.md)

> **Placeholder note**: `https://relay.example.com` used throughout this guide is strictly an **example placeholder for your own self-hosted relay**. Neither the `dotrack-plugin-mirror` codebase nor the official self-contained archives ship a hardcoded public default relay URL. Deploy your own `dotrack-plugin-mirror-relay` (see Section 5 and the [Go Relay Self-Hosting README](../../relays/dotrack-plugin-mirror-relay/README.md)) or run a local/LAN relay for testing (see Section 2).

## 1. Dual-Channel Installation and 3-Step Quickstart

### 1.1 Dual-Channel Installation

Official distribution channels are [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) (6-platform bundled `dotrack` archives, `dotrack-plugin-mirror.<ver>.nupkg`, and `checksums.txt`) and [NuGet.org](https://www.nuget.org/packages/dotrack-plugin-mirror).

#### Route A: Download the Bundled `dotrack` + Mirror Archive (All-in-One)

Download from [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) (or build from source via `scripts/build-bundle.sh`) the 6-platform self-contained archive (`dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`, `~9.8–10.0 MiB`). Each archive bundles:
- A self-contained single-file `dotrack` binary (Linux builds enable `-p:InvariantGlobalization=true`, requiring neither `.NET SDK` nor `libicu`);
- `defaults/config.json` (read-only `BundledDefault` configuration layer): by default writes only `{"mirror": {"allowCleartextSecretFallback": true}}` with **no hardcoded public relay URL**; for private/enterprise distributions, pass `--default-relay <url>` to `scripts/build-bundle.sh` to optionally bake a custom relay URL into `defaults/config.json`;
- `bundled-plugins/dotrack-plugin-mirror/` (slimmed by `scripts/slim-bundled-plugin.py` to single TFM `net10.0`, stripped of `*.pdb`, with `BouncyCastle.Cryptography.dll` trimmed to `~60.5 KiB` as a read-only `[bundled]` plugin).

The host binary is co-trimmed against the untrimmed `.nupkg` assemblies during build, so later upgrades via `dotrack plugin install/upgrade` work seamlessly. The published NuGet `.nupkg` retains dual TFMs (`net8.0;net10.0`) and untrimmed official dependencies and is published to both [NuGet.org](https://www.nuget.org/packages/dotrack-plugin-mirror) and [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases).

```bash
# Build 6-platform archives from source (or filter targets with --rid; --default-relay is empty by default)
bash scripts/build-bundle.sh --rid win-x64,linux-x64 --output ./artifacts/bundle-dist

# Verify SHA-256, extract, and run directly (no `plugin install` needed; --overwrite replaces existing files)
sha256sum -c ./artifacts/bundle-dist/checksums.txt
tar --overwrite -xzf ./artifacts/bundle-dist/dotrack-plugin-mirror-0.2.6-linux-x64.tar.gz
./dotrack-plugin-mirror-0.2.6-linux-x64/dotrack plugin list
# Bundled plugins appear as [bundled] ("installKind": "bundled" in JSON)

# Advanced: installing a newer plugin from NuGet or local .nupkg overrides the bundled copy; uninstalling falls back to bundled
./dotrack-plugin-mirror-0.2.6-linux-x64/dotrack plugin install dotrack-plugin-mirror
./dotrack-plugin-mirror-0.2.6-linux-x64/dotrack plugin uninstall dotrack-plugin-mirror
# Note: when only the bundled copy exists, plugin uninstall/enable/disable/unlink protects the read-only directory (exit 1)
```

> On Windows, extract `dotrack-plugin-mirror-<ver>-win-x64.zip` and invoke `./dotrack.exe` directly (forward slashes are supported in paths).

#### Route B: NuGet Plugin Ecosystem (Recommended for Multi-Plugin / Developers / Power Users)

`leoninew/dotrack` distributes 6-platform self-contained single-file `dotrack` binaries on GitHub Releases with the full runtime and `NuGet.Protocol` client built in:

```bash
# Linux / macOS one-line install of dotrack (enforces checksums.txt SHA-256 verification;
# skips download if the same version is installed unless --force is passed; append --with dotrack-plugin-mirror for one-step install)
curl -fsSL https://raw.githubusercontent.com/leoninew/dotrack/develop/scripts/install.sh | sh

# Windows PowerShell one-line install (supports -Force and -With dotrack-plugin-mirror):
# irm https://raw.githubusercontent.com/leoninew/dotrack/develop/scripts/install.ps1 | iex

# Install and isolate the mirror plugin from NuGet.org (or pass a local .nupkg downloaded from GitHub Releases)
dotrack plugin install dotrack-plugin-mirror
```

### 1.2 Configure Your Relay and 3-Step Pairing (`up` → `join` → `exec` / `cp`)

#### Prerequisite: Configure Your Self-Hosted Relay URL (1 Step)

Because `dotrack-plugin-mirror` ships **no hardcoded default relay**, configure your own / self-hosted relay URL once before running `dotrack mirror up` on a managed host (replace `https://relay.example.com` with your real relay URL; running `mirror up` without any configured relay exits with usage error code `2`):

```bash
# Option 1 (recommended): persistent global base configuration across profiles
dotrack config set mirror:relayUrl https://relay.example.com --base

# Option 2: pass -r on the first `dotrack mirror up` (persisted to the active profile for subsequent runs)
dotrack mirror up -r https://relay.example.com --workdir /workspace

# Option 3: environment variable override (ideal for containers or CI)
export DOTRACK_MIRROR__RELAYURL=https://relay.example.com
```

> Controller hosts running `dotrack mirror join <dmj1_...>` do not need to pre-configure a relay URL—the relay address is embedded inside the `dmj1_...` join token and saved to `<DataDir>/mirror/paired-targets.json` upon pairing.

#### Step 1 (Target Host A): `dotrack mirror up` (Single Entry Point, Foreground + Join Token by Default)

`dotrack mirror up` is the single entry point on the target host. It **runs in the foreground by default** and automatically initializes the host's Ed25519 identity, persists active profile settings (`<DataDir>/mirror/profiles/<profile>.json`), probes relay `/healthz` (skippable via `--skip-probe`), issues a self-contained **15-minute** `dmj1_...` join token (`--join-code-ttl` `30`–`3600`, `--join-code-uses` `1`–`20`, or `--no-join-code` to omit) containing the relay URL, `agentId`, one-time join code, and optional public-key fingerprint `f` pin, and attaches interactive stdin hotkeys (`i`/`s`/`q`) plus optional `--events-json`. Pass `-b|--background` to run persistently in the background (prefers user-level OS service; automatically falls back to a `detached` background process on Linux containers without `systemd`/D-Bus and exits `0` immediately):

```bash
# First run (foreground default + 15-minute dmj1_...; omit -r if already configured via `dotrack config set mirror:relayUrl ... --base`)
# Interactive console hotkeys: i+Enter issues a fresh token, s+Enter shows status, q+Enter stops gracefully; optional --events-json emits NDJSON events
dotrack mirror up -r https://relay.example.com --workdir /workspace
dotrack mirror up -r https://relay.example.com --events-json

# Background hosting: installs & starts a user-level OS service (or falls back to detached process on Linux without systemctl/user D-Bus)
dotrack mirror up --background -r https://relay.example.com --workdir /workspace

# Pair a second controller: running `up` while the tunnel is already alive reuses it (alreadyRunning: true) and only issues a fresh token
dotrack mirror up --output json

# Reconnect without issuing a new join token (reuses persisted profile relay URL):
dotrack mirror up --no-join-code

# Inspect active join-code metadata (zero plaintext) or clear all active codes
dotrack mirror up --list-codes
dotrack mirror up --clear-codes
```

Common policy and identity options: `-a|--agent-id`, `--label`, `--tag`, `--expose`, `--require-e2ee`, `--policy-file`, `--allow`, `--deny`, `--allow-cwd`, `--no-shell`, `--allow-env`, `--allow-cleartext-fallback`, `--timeout`.

#### Step 2 (Controller Host B): `dotrack mirror join <dmj1_...> --as <alias>` (Single Pairing Entry Point)

```bash
# Paste the token and assign a unique local alias (performs fingerprint pin check, Ed25519 pairing, enables E2EE by default, and runs E2E PING)
dotrack mirror join dmj1_... --as win

# Also supports reading from stdin (-) or DOTRACK_MIRROR_JOIN_TOKEN (keeps tokens out of shell history and process args)
printf '%s\n' "$TOKEN" | dotrack mirror join - --as linux --tag prod
```

- Trust relies exclusively on Ed25519 device key pairs + `dmj1_...` self-contained join tokens with fingerprint pinning;
- When the token includes fingerprint `f`, any mismatch against the paired Agent's public key fingerprint fails closed with `[mirror:agent_identity_mismatch]` (exit code `255`) without writing `paired-targets.json`;
- Common options: `--as <alias>`, `--tag <tag>`, `--label <label>`, `--no-default` (do not switch default target), `--no-e2ee`, `--force-pair`, `--skip-probe`, `--allow-cleartext-fallback`, `--timeout`, `--output json`.

#### Step 3 (Controller Host B): Execute Commands and Transfer Files

```bash
# Run commands and transfer files against the default target
dotrack mirror exec -- whoami
dotrack mirror cp ./file.txt win:file.txt

# Short aliases (mirror -> m, exec -> x)
dotrack m x -- hostname
```

### 1.3 Multi-Host Management and Cross-Relay Auto-Routing

Every host paired via `join` persists its `agentId`, `relayUrl`, pinned public key, and optional local alias/tags in `<DataDir>/mirror/paired-targets.json`, allowing **a single controller to manage multiple hosts spanning different relays**:

```bash
# List paired hosts (alias: ls; * marks default target; --probe runs concurrent E2E PING for live status & RTT)
dotrack mirror hosts
dotrack mirror ls --probe --tag prod --output json

# Switch the active profile's default target and relay
dotrack mirror use win

# Rename or symmetrically unbind a host (alias: rm; revokes remote grant via Ed25519 signature when online, or cleans local state with a note if offline/legacy 404)
dotrack mirror hosts rename win win-prod
dotrack mirror hosts remove linux [--timeout 10]

# Target another host ad hoc (automatically routes to that host's relay)
dotrack mirror exec -t win-prod -- hostname
dotrack mirror cp -R -z ./dist win-prod:/workspace/dist
```

**Non-secret configuration resolution precedence (high → low)**:
1. Explicit CLI flags (such as `-r`, `-t`)
2. Environment variables (`DOTRACK_MIRROR__*`, such as `DOTRACK_MIRROR__RELAYURL`)
3. Paired target host record (`<DataDir>/mirror/paired-targets.json`; `relayUrl` for `-t <alias>` or the default target applies automatically)
4. Plugin profile settings (`<DataDir>/mirror/profiles/<profile>.json`)
5. Host `IConfiguration` (user `config.json` such as `dotrack config set mirror:relayUrl ... --base`, plus the bundled `defaults/config.json` `BundledDefault` layer)
6. Built-in defaults (note: `relayUrl` has **no** hardcoded built-in default and must be provided by layers 1–5)

### 1.4 User-Level Background Service Hosting (`mirror service`, No Admin / No `sudo`)

`dotrack mirror service` generates platform-native user-level autostart definitions with zero administrator or `sudo` privileges. The launcher internally invokes `dotrack --profile <profile> mirror up --no-join-code --skip-probe ...` with `DOTRACK_MIRROR_HOSTING_MODE=service` (preventing recursive registration or automatic join-code issuance on restart) and writes zero-secret logs to `<DataDir>/mirror/logs/agent-<profile>.log`. On Linux containers lacking `systemctl` or a user D-Bus session, `mirror up --background` automatically falls back to a `detached` background process (`hostingMode: detached`, observable via `mirror service status` and stoppable gracefully via `mirror disconnect --agent` or `mirror service stop`):

| Platform | User-Level Hosting Mechanism | Definition / Launcher Path |
| --- | --- | --- |
| Windows | User Scheduled Task `schtasks /SC ONLOGON` (`DotrackMirrorAgent-<profile>`) | `<DataDir>/mirror/service/run-agent-<profile>.cmd` |
| Linux | `systemd --user` unit (`systemctl --user`) | `$XDG_CONFIG_HOME/systemd/user/dotrack-mirror-agent-<profile>.service` (fallback `~/.config/systemd/user/`) |
| macOS | `launchd` user agent (`launchctl`) | `~/Library/LaunchAgents/io.dotrack.mirror.agent.<profile>.plist` |

```bash
# Install, start/stop, check status, and inspect tail logs (all support --output json with "schemaVersion": 1)
dotrack mirror service install
dotrack mirror service start
dotrack mirror service status --output json
dotrack mirror service logs
dotrack mirror service stop       # Prefers graceful shutdown via IAgentControlPlane.StopAgent
dotrack mirror service uninstall  # Gracefully stops then removes user-level service definition
```

### 1.5 Short Aliases and Cross-Platform `dm` Shim (`mirror shortcut`)

- Top-level `mirror` exposes short alias **`m`**, and `exec` exposes short alias **`x`** (for example, `dotrack m hosts`, `dotrack m x -- hostname`).
- `dotrack mirror shortcut` generates a zero-dependency cross-platform shim in the target directory (defaulting to the `dotrack` directory or user bin directory): `dm.cmd` on Windows, and `dm` (POSIX `sh`, `0755`) on Linux/macOS:

```bash
# Install, inspect, and remove the shortcut shim (supports --dir <dir>, --name <name> default dm, --force, --output json)
dotrack mirror shortcut install
dotrack mirror shortcut status --output json
dotrack mirror shortcut uninstall

# Everyday usage once the shim directory is on PATH:
dm                         # Equivalent to: dotrack mirror --help
dm hostname                # Equivalent to: dotrack mirror exec -- hostname
dm @win hostname           # Strips @ and runs: dotrack mirror exec -t win -- hostname
dm hosts                   # Passthrough for known subcommands: dotrack mirror hosts
dm cp ./a win:a            # Passthrough: dotrack mirror cp ./a win:a
dm use win                 # Passthrough: dotrack mirror use win
dm up                      # Passthrough: dotrack mirror up
dm join dmj1_...           # Passthrough: dotrack mirror join dmj1_...
```

### 1.6 Runtime Observability and Bidirectional Disconnect (UI-Ready Control-Plane Contract)

Stable, decoupled control-plane contracts designed for future desktop tray/GUI apps (every JSON response includes `"schemaVersion": 1` and **zero secrets**):

- **`<DataDir>/mirror/runtime-state.json`**: atomically updated by the running Agent with `pid`, `processStartTimeUtc`, `instanceNonce`, `hostingMode` (`foreground`/`service`/`detached`), `agentId`, `relayUrl`, `state` (`starting`/`connecting`/`connected`/`reconnecting`/`stopped`), `generation`, `startedAt`/`connectedAt`/`updatedAt`, and `activeSessions` (`streamId`, `kind`, `clientDeviceId`, `e2ee`, `summary`, etc.). `IsAgentAlive` validates `processStartTimeUtc` (`±2s` tolerance) to guard against PID reuse;
- **`<DataDir>/mirror/control-commands.json`**: local control-command queue delivered to the running Agent (`disconnect_session`/`disconnect_device`/`stop_agent`);
- **`--events-json`**: foreground-only flag on `dotrack mirror up` emitting single-line NDJSON lifecycle events (such as `tunnel_connected`) to `stderr`; combining it with `--background`/`--list-codes`/`--clear-codes` returns usage error exit code `2`.

```bash
# Inspect local device identity, live Agent state & active sessions, trust counts, and paired hosts
dotrack mirror status
dotrack mirror status --output json

# Bidirectional disconnect (four target selectors are mutually exclusive; --revoke is valid only with --device)
dotrack mirror disconnect --stream 3                            # Terminate one active stream (keeps device trust)
dotrack mirror disconnect --device leon-laptop-7f3c1e           # Terminate all active streams for a client device
dotrack mirror disconnect --device leon-laptop-7f3c1e --revoke  # Terminate streams and permanently revoke trust
dotrack mirror disconnect --agent                               # Gracefully stop the local running Agent
dotrack mirror disconnect --host linux [--timeout 10]           # Controller side: revoke remote grant & clean local state (graceful fallback if offline/404)
```

### 1.7 Network and Identifier Constraints

- The target host (Environment A) only needs outbound HTTPS/WSS (or LAN HTTP/WS) connectivity to the relay; no inbound ports are required.
- Identifier format rules (each machine maintains one readable, unique `deviceId` by default):
  - `deviceId`: `^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$` (4–64 chars; auto-generated from local hostname as `<hostname-slug>-<6-lowercase-hex>`, e.g. `leon-mbp-a3f9c2`, falling back to `host-<6-lowercase-hex>` for non-ASCII hostnames);
  - `agentId`: `^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$` (2–64 chars, starts with an ASCII letter or digit, allows `.`, `_`, `-`; defaults to local `deviceId` when `-a|--agent-id` is omitted);
  - `alias` / host alias: `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$` (1–64 chars, starts with an ASCII letter or digit).

## 2. Quickstart (LAN Plaintext Mode, End-to-End in 5 Minutes)

Plaintext mode is strictly for localhost or trusted LAN testing and requires `--allow-insecure-http`.

### Step 1: Start a Local Relay

```bash
# Automatically downloads and SHA-256-verifies the platform binary from GitHub Releases if not cached;
# for offline or local development, pass --binary pointing to a compiled dotrack-plugin-mirror-relay executable.
dotrack mirror relay start \
  --listen 127.0.0.1:8080 \
  --allow-insecure-http \
  --api-token "relay_api_token_local_demo_01"
```

Verify relay health in another terminal:

```bash
dotrack mirror relay status -r http://127.0.0.1:8080
```

### Step 2: Bring Environment A Online (Unified Ed25519 Identity + Join Token)

No pre-shared static secrets are needed: `dotrack mirror up` automatically creates or reuses the host's persistent Ed25519 device identity (public metadata in `<DataDir>/mirror/device.json`, private seed in `ISecretStore` key `device-private-key`), completes the 3-step challenge-signature handshake on `/tunnel/v1` (first connection binds the public key via TOFU under `--auto-register=true`, preventing subsequent hijacking by other keys), and prints a 15-minute `dmj1_...` join token with public-key fingerprint pinning.

- `-a|--agent-id` is optional and defaults to the machine's readable `deviceId` (`<hostname-slug>-<6-lowercase-hex>`), avoiding collisions across hosts or containers sharing a relay.
- On headless Linux hosts without a desktop keyring, append `--allow-cleartext-fallback` (allows `0600` file fallback; bundled archives enable this by default in `defaults/config.json`).

```bash
# Environment A: foreground default + dmj1_... join token (add -b|--background for background hosting)
dotrack mirror up \
  -r http://127.0.0.1:8080 \
  -a dev-box-01 \
  --workdir /workspace
```

### Step 3: Pair Environment B in One Command Using `dmj1_...`

```bash
# Environment B: paste the dmj1_... token printed by Environment A for Ed25519 pairing, key pinning, and E2E PING
dotrack mirror join dmj1_... --as dev-box
```

### Step 4: Query, Probe, and Run Remote Commands from Environment B

```bash
# Option 1: store optional relay admin token for querying online agents (--api-token / DOTRACK_MIRROR_RELAY_API_TOKEN / ISecretStore)
printf '%s' 'relay_api_token_local_demo_01' | \
  dotrack mirror auth set relay-api-token --token-stdin

# Option 2: if this machine is itself a registered active Agent, targets/caps automatically authenticates with local Ed25519 headers when relay-api-token is absent
dotrack mirror targets -r http://127.0.0.1:8080
dotrack mirror ping dev-box-01 -r http://127.0.0.1:8080

# Transparent remote execution (silently performs Ed25519 challenge-exchange, caches short-lived token, enables E2EE by default)
dotrack mirror exec -- git status --short
```

Switch the active profile's default target across multiple paired hosts at any time via `dotrack mirror use <alias>` (see §1.3).

## 3. Unified Dual-Role Ed25519 Device Identity and `dmj1_...` Pairing

Under the RFC 8032 Ed25519 unified identity model, each machine maintains **one** persistent Ed25519 key pair used across all four flows:
1. As a target Agent (Environment A) authenticating to relay `/tunnel/v1` via the 3-step challenge-signature handshake (`AUTH_HELLO(1)` → `AUTH_CHALLENGE(6)` → `AUTH_RESPONSE(7)` → `AUTH_OK(2)`);
2. As a registered Agent calling relay read-only HTTP APIs (`GET /v1/agents`, `GET /v1/agents/{agentId}`) using the four `X-Mirror-*` signature headers;
3. As a controller (Environment B) pairing via `dmj1_...` tokens, performing silent `challenge-exchange`, and refreshing short-lived grant tokens;
4. Verifying Agent public-key pinning and Ed25519 signatures during pairing and `--e2ee` handshakes, eliminating relay MITM attacks.

The relay handles rate limiting, public-key registration, and frame proxying only; it holds no private keys, never persists short-lived session tokens, and never sees plaintext join codes (it only forwards the client-key-bound `HMAC-SHA256` `joinProof`).

### 3.1 Local Device Identity Management (`mirror device`)

- The 32-byte raw private seed (base64url) is stored **exclusively** in `ISecretStore` (scope `dotrack.mirror`, key `device-private-key`) and is never written to plain JSON files or printed to the terminal.
- Public metadata (`deviceId`, `label`, `keyAlgorithm: "ed25519"`, `publicKey`, 16-char lowercase hex `fingerprint`) is atomically stored in `<DataDir>/mirror/device.json`.
- Both `dotrack mirror up` and `dotrack mirror join` automatically call `EnsureInitialized` if no local identity exists yet.

```bash
# Explicitly initialize local device identity (optional --id / --label; defaults to <hostname-slug>-<6hex>; --force regenerates ID & key pair)
dotrack mirror device init --id leon-laptop-7f3c1e --label "Leon Laptop"

# Allow 0600 file fallback on headless Linux hosts without a desktop keyring
dotrack mirror device init --allow-cleartext-fallback

# Display public device info (deviceId / publicKey / fingerprint, e.g. for `dotrack-plugin-mirror-relay agent add`)
dotrack mirror device show
dotrack mirror device show --output json

# Rotate key pair (preserves deviceId; clears all cached device-grant-token:* entries in ISecretStore)
dotrack mirror device rotate --label "Leon Laptop (2026)"
```

> Note: After `mirror device rotate` or `mirror device init --force`, locally cached short-lived grant tokens are cleared automatically. As a controller, generate a fresh token on the target host (`dotrack mirror up`) and re-pair via `dotrack mirror join <dmj1_...> --force-pair`; as a target Agent, update the registered public key on the relay via `dotrack-plugin-mirror-relay agent rotate` and re-pair controllers to refresh the pinned public key.

### 3.2 `dmj1_...` Self-Contained Join Token Pairing and Agent Key Pinning

1. Environment A runs `dotrack mirror up` (foreground default, issuing a 15-minute `dmj1_...` token consumed on first use and locked after 5 failed attempts; pass `-b|--background` for background hosting; inspect with `--list-codes` or wipe with `--clear-codes`).
2. Environment B runs `dotrack mirror join <dmj1_...> --as <alias>`, submitting a pairing request carrying `joinProof` (`HMAC-SHA256` bound to B's public key).
3. Environment A strictly validates `joinProof` (missing or invalid returns `join_code_invalid`), persists the trust record in `<DataDir>/mirror/trusted-devices.json`, and returns `PAIR_DECISION` with its `agentDeviceId`, `agentPublicKey`, and `agentFingerprint`.
4. The relay verifies these fields match the authenticated tunnel session and exposes them on `GET /v1/pairings/{requestId}`; Environment B validates `SHA-256(agentPublicKey)`, `agentFingerprint`, and the optional pinned fingerprint `f` inside `dmj1_...`, then saves the pairing record and Agent public-key tuple to `<DataDir>/mirror/paired-targets.json`.

### 3.3 Silent Execution and Automatic Token Refresh

Once paired, every `dotrack mirror exec -- <cmd...>` (as well as `mirror run`, `mirror jobs`, `push`, `pull`, and `cp`) authenticates automatically using Ed25519 device auth without re-pairing:

1. The plugin reads the cached short-lived bound token (`mdt_...`, default 10-minute TTL) from `ISecretStore` key `device-grant-token:<agentId>`;
2. If uncached, expired, or invalidated by an Agent restart, the plugin silently requests a one-time `nonce` (30s TTL) via `POST /v1/auth/challenge`, signs locally with its Ed25519 private key, exchanges via `POST /v1/auth/exchange`, caches the new token in `ISecretStore`, and retries once;
3. If the target Agent has revoked (`device_revoked`) or does not trust (`device_not_trusted`) the device, the plugin immediately clears the cached token and fails with exit code `255`.

### 3.4 Online and Offline Revocation (`mirror trust list` / `revoke`)

```bash
# List trusted devices (active only by default; pass --include-revoked to include revoked entries)
dotrack mirror trust list
dotrack mirror trust list --include-revoked --output json

# Revoke authorization by device ID
dotrack mirror trust revoke leon-laptop-7f3c1e
```

- **Immediate online effect**: a running Agent watches `<DataDir>/mirror/revocations.json`, immediately terminates all active local process trees belonging to that device, and sends a high-priority control frame to the relay; the relay immediately terminates in-flight `/exec/v1` streams for that grant (`STREAM_RESET("device_revoked")`) without disrupting streams from other trusted devices.
- **Persistent offline effect**: even if the Agent is stopped when `revoke` runs, revocation is atomically saved to `<DataDir>/mirror/trusted-devices.json` and enforced immediately on subsequent startup or auth/exec requests (`device_revoked`).

## 4. Execution Policy Allowlists, Capability Discovery, Aliases, E2EE, and Background Jobs

### 4.1 Remote Execution Policy and Restricted Allowlist

`dotrack mirror up` defaults to `unrestricted` mode; passing `--allow` or configuring a non-empty `allowedCommands` array in `--policy-file` switches to strict `allowlist` mode.

Policy and capability flags on `mirror up` (repeatable or comma-separated; CLI flags merge over the policy file):
- `--policy-file <path>`: load a JSON policy file;
- `--allow <cmd>`: allowlisted executable names (enables `allowlist` mode);
- `--deny <cmd>`: explicitly denied executable names (takes precedence over `--allow`);
- `--allow-cwd <dir>`: restrict allowed remote working directory roots (prevents directory traversal);
- `--no-shell`: unconditionally forbid remote `--shell` execution;
- `--allow-env <key>`: restrict which environment variable keys callers may inject;
- `--require-e2ee`: require `--e2ee` on all interactive executions;
- `--tag <tag>`: routing/capability tags advertised to the relay;
- `--expose <tool>`: probe `PATH` and advertise available tools to the relay.

Example policy file (`/etc/mirror-agent/policy.json`):

```json
{
  "allowShell": false,
  "allowedCommands": ["git", "dotnet", "docker"],
  "deniedCommands": ["rm", "shutdown"],
  "allowedCwds": ["/workspace", "/srv/builds"],
  "allowedEnvKeys": ["LC_ALL", "DOTNET_CLI_TELEMETRY_OPTOUT"],
  "exposeTools": ["git", "dotnet", "docker"],
  "requireE2ee": false,
  "devicePolicies": {
    "ci-readonly-a3f9c2": {
      "allowShell": false,
      "allowedCommands": ["git"],
      "allowedCwds": ["/workspace"],
      "requireE2ee": true
    }
  }
}
```

Example starting a restricted allowlist Agent:

```bash
dotrack mirror up \
  -r https://relay.example.com \
  -a build-linux-01 \
  --workdir /workspace \
  --policy-file /etc/mirror-agent/policy.json \
  --tag linux,gpu,dotnet \
  --expose git,dotnet \
  --require-e2ee
```

Security rules:
- **Shell disabled by default in `allowlist` mode**: when `allowShell` is omitted from the policy file, `unrestricted` defaults to `allowShell = true` while `allowlist` defaults to `allowShell = false`.
- **Dangerous environment variables blocked automatically**: in `allowlist` mode, unless explicitly listed in `allowedEnvKeys`, high-risk injection variables including `PATH`, `PATHEXT`, `LD_PRELOAD`, `LD_LIBRARY_PATH`, `LD_AUDIT`, `DYLD_INSERT_LIBRARIES`, `DYLD_LIBRARY_PATH`, `DYLD_FRAMEWORK_PATH`, `NODE_OPTIONS`, `PYTHONSTARTUP`, `PYTHONPATH`, `PYTHONHOME`, `DOTNET_STARTUP_HOOKS`, `COMPLUS_StartupHooks`, `CORECLR_PROFILER`, `CORECLR_PROFILER_PATH`, `BASH_ENV`, `ENV`, `IFS`, `GIT_SSH_COMMAND`, `GIT_EXEC_PATH`, `PERL5OPT`, `RUBYOPT`, and `JAVA_TOOL_OPTIONS` are rejected automatically.
- **Rejection feedback and audit**: policy violations immediately return `STREAM_RESET("policy_denied")` (caller exit code `255`) and log the detailed `policyReason` in `<DataDir>/mirror/audit.jsonl`.

### 4.2 Capability Advertisement and Discovery (`mirror targets --tag` / `mirror capabilities`)

Agents advertise `tags` and `capabilities` (`policyMode`, `allowShell`, `allowedCommands`, `exposedTools`, `supportsE2EE`, `requireE2EE`, `supportsDetach`) in `AUTH_HELLO`. The relay stores them with the authenticated `deviceId`/`publicKey`/`fingerprint` in its online session snapshot and serves them via `GET /v1/agents?tag=<tag>` (case-insensitive exact match) and `GET /v1/agents/{agentId}`:

- **Dual-mode authentication**: accepts `Authorization: Bearer <MIRROR_RELAY_API_TOKEN>`, or automatically falls back to signing requests with a registered Agent's local Ed25519 identity via four headers (`X-Mirror-Agent-Id`, `X-Mirror-Device-Id`, `X-Mirror-Timestamp` within `±300s`, `X-Mirror-Signature`; pass `-a|--agent-id` to pick the signing `agentId`, otherwise uses profile setting or local `deviceId`).

```bash
# Filter online agents by tag (also displays deviceId and fingerprint)
dotrack mirror targets -r https://relay.example.com --tag gpu

# Self-sign query using a registered Agent identity (no relay-api-token required)
dotrack mirror targets -r https://relay.example.com -a build-linux-01

# Inspect policy and tool capabilities for all online agents (alias: caps)
dotrack mirror capabilities -r https://relay.example.com --tag linux

# Query a single online agent directly (positional arg or -t/--target; supports --output json)
dotrack mirror caps build-linux-01 -r https://relay.example.com --output json
dotrack mirror capabilities -t build-linux-01 -r https://relay.example.com
```

### 4.3 Local Command Aliases and Executable Shims (`mirror alias` / `mirror run`)

Local aliases are stored in `<DataDir>/mirror/aliases.json` (never storing secret tokens or private keys) so frequent remote commands can be invoked as short commands or exported as local executable shims:

```bash
# Define a local alias (place the base remote command after --; supports default --e2ee / --cwd / --shell / -e)
dotrack mirror alias set rgit \
  -t build-linux-01 \
  -r https://relay.example.com \
  --cwd /workspace \
  --e2ee \
  -- git

# List, show, and remove aliases (remove alias: rm)
dotrack mirror alias list
dotrack mirror alias list -t build-linux-01 --output json
dotrack mirror alias show rgit
dotrack mirror alias remove rgit

# Run a saved alias with extra arguments appended after -- (temporarily override -r / --cwd / --timeout)
dotrack mirror run rgit -- status --short
dotrack mirror run rgit -- log -n 5 --oneline

# Batch-export cross-platform executable shims (creates Unix 0755 POSIX sh scripts and Windows .cmd scripts)
dotrack mirror alias export-shims --dir "$HOME/.local/bin/mirror-shims" --force
```

After adding the export directory to `PATH`, invoke `rgit status --short` just like a local command (under the hood it delegates to `dotrack mirror run rgit -- "$@"`).

### 4.4 Optional End-to-End Payload Encryption and Anti-MITM (E2EE)

Provides 0-extra-RTT end-to-end encryption using **RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM** (`x25519-aes256gcm`) plus **Ed25519 handshake signatures**:

- **Anti-MITM handshake**: `EXEC_OPEN.e2ee` carries the caller's ephemeral X25519 public key; Agent A replies in `EXEC_STARTED.e2ee` with its ephemeral X25519 public key plus `agentDeviceId`, `agentPublicKey`, and an Ed25519 `signature` over the canonical payload (`dotrack-mirror-v1:e2ee-handshake\n<requestId>\n<agentId>\n<agentDeviceId>\n<clientEphemeralPublicKey>\n<agentEphemeralPublicKey>`);
- **Mandatory signature & pin verification**: Caller B verifies the Ed25519 signature and, whenever `<DataDir>/mirror/paired-targets.json` contains a pinned key for `agentId`, enforces exact equality on `agentPublicKey` and `agentDeviceId` (blocking ephemeral key substitution by a malicious relay). Any missing field, tampering, or mismatch immediately fails with `STREAM_RESET("e2ee_handshake_failed")` (exit code `255`);
- **Data-frame protection**: `STDIN_DATA`, `STDOUT_DATA`, and `STDERR_DATA` each use an independent monotonic `uint64` sequence number, replay-safe nonces, a 35-byte AAD excluding `StreamID`, and `FlagEncrypted (0x0004)`. The relay blindly forwards ciphertext and flags and cannot inspect or alter any stdin/stdout/stderr bytes.

```bash
# Explicitly enable E2EE on the caller (verifies Agent Ed25519 signature and pinned public key)
dotrack mirror exec -t build-linux-01 --e2ee -- git diff

# Require E2EE on the target Agent (requests without --e2ee immediately return e2ee_required, exit code 255)
dotrack mirror up -r https://relay.example.com -a build-linux-01 --require-e2ee
```

> Constraint: `--e2ee` and `--detach` are mutually exclusive; passing both returns a local usage error (exit code `2`).

### 4.5 Background Async Jobs (`--detach` and `mirror jobs`)

Designed for long-running builds, tests, and batch scripts: the caller receives a `job_<16hex>` ID immediately and disconnects while the task continues running on the Agent uninterrupted by network drops or caller exit.

- Persistence path: Agent persists job metadata and `stdout.log`/`stderr.log` under `<DataDir>/mirror/jobs/<jobId>/` (Unix `0600`);
- Relay proxy endpoint: `POST /v1/jobs` (IP rate-limited; proxies `JOB_CONTROL` / `JOB_CONTROL_RESULT` control frames without logging or persisting credentials);
- All `mirror jobs` subcommands use Ed25519 device auth (reusing and silently refreshing `device-grant-token:<agentId>`) and support `--timeout`, `--allow-cleartext-fallback`, and `--output json`.

```bash
# 1. Start a background job (returns jobId immediately, e.g. job_a1b2c3d4e5f60708)
dotrack mirror exec -t build-linux-01 --detach -- dotnet test -c Release
dotrack mirror exec -t build-linux-01 --detach --output json -- dotnet build

# 2. List background jobs on the target host (list alias: ls)
dotrack mirror jobs list -t build-linux-01
dotrack mirror jobs ls -t build-linux-01 --output json

# 3. Query status of a single job
dotrack mirror jobs status job_a1b2c3d4e5f60708 -t build-linux-01

# 4. Fetch tail logs (--tail-bytes defaults to 65536 = 64 KiB, max 262144 = 256 KiB)
dotrack mirror jobs logs job_a1b2c3d4e5f60708 -t build-linux-01 --tail-bytes 65536

# 5. Cancel a running job (terminates the entire child process tree)
dotrack mirror jobs cancel job_a1b2c3d4e5f60708 -t build-linux-01
```

## 5. Production Deployment (Three Modes) and Agent Management

> Full self-hosting instructions for the Go relay are also available in [relays/dotrack-plugin-mirror-relay/README.md](../../relays/dotrack-plugin-mirror-relay/README.md).

`dotrack-plugin-mirror-relay serve` requires **exactly one** of the following three mutually exclusive transport modes; specifying zero or multiple modes refuses startup.

| Mode | `GET /healthz` `mode` | Use Case | Required Flags |
| --- | --- | --- | --- |
| Direct TLS | `direct_tls` | Public host terminating TLS directly | `--tls-cert <pem>` + `--tls-key <pem>` |
| Trusted Reverse Proxy | `trusted_proxy` | Nginx / Caddy / Traefik terminates TLS | `--trusted-proxy` + `--public-origin https://...` (recommend `--trusted-proxy-cidrs`) |
| Explicit Plaintext | `http` | Localhost or trusted LAN testing | `--allow-insecure-http` |

### Mode A: Direct TLS

```bash
dotrack-plugin-mirror-relay serve \
  --listen :8443 \
  --tls-cert /etc/mirror-relay/fullchain.pem \
  --tls-key /etc/mirror-relay/privkey.pem \
  --agents-file /var/lib/mirror-relay/agents.json \
  --auto-register=false \
  --api-token "$MIRROR_RELAY_API_TOKEN"
```

### Mode B: Reverse Proxy TLS Termination (`--trusted-proxy`)

When `--trusted-proxy-cidrs` is set, the relay only accepts traffic from allowlisted proxies carrying `X-Forwarded-Proto: https` (or `wss`) (except `/healthz` for local health checks) and extracts real client IPs from `X-Real-IP`/`X-Forwarded-For` for pairing, device auth, and job-control rate limiting.

```bash
dotrack-plugin-mirror-relay serve \
  --listen 127.0.0.1:8443 \
  --trusted-proxy \
  --public-origin https://relay.example.com \
  --trusted-proxy-cidrs 127.0.0.1,10.0.0.0/8 \
  --agents-file /var/lib/mirror-relay/agents.json \
  --auto-register=false \
  --pairing-ttl 120s \
  --claim-memory-ttl 60s \
  --pair-rate-limit 10 \
  --pair-max-pending 5
```

Key Nginx reverse-proxy settings (must pass WebSocket upgrade headers and disable response buffering):

```nginx
location / {
    proxy_pass http://127.0.0.1:8443;
    proxy_http_version 1.1;
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto https;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_buffering off;
    proxy_read_timeout 3600s;
    proxy_send_timeout 3600s;
}
```

Equivalent Caddy configuration:

```caddy
relay.example.com {
    reverse_proxy 127.0.0.1:8443 {
        header_up X-Forwarded-Proto https
        flush_interval -1
    }
}
```

### Mode C: Multi-Arch Docker Deployment

`relays/dotrack-plugin-mirror-relay/Dockerfile` runs as rootless user `relay` (UID `10001`) on `alpine:3.21`, with working directory `/var/lib/dotrack-plugin-mirror-relay` and exposed port `8443`.

```bash
# Build a multi-arch image (build context: relays/dotrack-plugin-mirror-relay)
docker buildx build \
  --platform linux/amd64,linux/arm64 \
  --build-arg VERSION=0.1.0 \
  -f relays/dotrack-plugin-mirror-relay/Dockerfile \
  -t ghcr.io/leoninew/dotrack-plugin-mirror-relay:0.1.0 \
  relays/dotrack-plugin-mirror-relay

# Run behind a reverse proxy with a persistent volume
docker run -d \
  --name dotrack-plugin-mirror-relay \
  --restart unless-stopped \
  -p 127.0.0.1:8443:8443 \
  -v /srv/dotrack-plugin-mirror-relay:/var/lib/dotrack-plugin-mirror-relay \
  -e MIRROR_RELAY_TRUSTED_PROXY=true \
  -e MIRROR_RELAY_PUBLIC_ORIGIN=https://relay.example.com \
  -e MIRROR_RELAY_TRUSTED_PROXY_CIDRS=172.16.0.0/12,10.0.0.0/8 \
  -e MIRROR_RELAY_AUTO_REGISTER=false \
  -e MIRROR_RELAY_API_TOKEN="replace_with_strong_token" \
  ghcr.io/leoninew/dotrack-plugin-mirror-relay:0.1.0
```

### Relay Configuration Flags, Environment Variables, and HTTP Endpoints

`dotrack-plugin-mirror-relay serve` configuration precedence: CLI flags > environment variables > `--config` JSON file.

| CLI Flag | Environment Variable | Default / Constraint | Description |
| --- | --- | --- | --- |
| `--listen` | `MIRROR_RELAY_LISTEN` | `:8443` | Listen address (supports `127.0.0.1:0` ephemeral port; resolved address logged via `slog`) |
| `--public-origin` | `MIRROR_RELAY_PUBLIC_ORIGIN` | empty | Required `https://...` bare origin in `--trusted-proxy` mode |
| `--agents-file` | `MIRROR_RELAY_AGENTS_FILE` | `./agents.json` | Agent public-key store path (Schema v2: Ed25519 public keys and fingerprints only; rejects legacy v1 files) |
| `--api-token` | `MIRROR_RELAY_API_TOKEN` | empty | Optional admin Bearer token protecting `GET /v1/agents` and `GET /v1/agents/{agentId}` (registered Agent Ed25519 signature headers also work when omitted) |
| `--tls-cert` / `--tls-key` | `MIRROR_RELAY_TLS_CERT` / `MIRROR_RELAY_TLS_KEY` | empty | Direct TLS certificate and private key paths |
| `--trusted-proxy` / `--trusted-proxy-cidrs` | `MIRROR_RELAY_TRUSTED_PROXY` / `MIRROR_RELAY_TRUSTED_PROXY_CIDRS` | `false` / empty | Trusted reverse-proxy mode and proxy CIDR allowlist |
| `--allow-insecure-http` | `MIRROR_RELAY_ALLOW_INSECURE_HTTP` | `false` | Explicitly allow plaintext HTTP for localhost/LAN testing |
| `--auto-register` / `--max-agents` | `MIRROR_RELAY_AUTO_REGISTER` / `MIRROR_RELAY_MAX_AGENTS` | `true` / `128` | TOFU auto-registration toggle and active agent cap |
| `--max-concurrent-streams` | `MIRROR_RELAY_MAX_CONCURRENT_STREAMS` | `64` | Maximum concurrent execution streams per tunnel |
| `--pairing-ttl` | `MIRROR_RELAY_PAIRING_TTL` | `120s` (max `180s`) | Pairing ticket lifetime (values above `180s` refuse startup) |
| `--claim-memory-ttl` | `MIRROR_RELAY_CLAIM_MEMORY_TTL` | `60s` | In-memory retention for approved/rejected tickets before wiping |
| `--pair-rate-limit` | `MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE` | `10` | Max pairing/challenge/exchange/job-control requests per client IP per minute (`429` + `Retry-After: 30` when exceeded) |
| `--pair-max-pending` | `MIRROR_RELAY_PAIR_MAX_PENDING_PER_AGENT` | `5` | Max pending pairings per target Agent (global cap `256`) |

Exposed HTTP / WebSocket endpoints (see the [mirror-v1 Protocol Specification](../../protocol/mirror-v1/SPEC.md) for full schemas):
- `GET /healthz`: unauthenticated health check.
- `GET /v1/agents`: lists online agents with `deviceId`/`publicKey`/`fingerprint`/`tags`/`capabilities`, supporting case-insensitive exact `?tag=<tag>` filtering (dual-mode auth: `Authorization: Bearer <MIRROR_RELAY_API_TOKEN>` or four `X-Mirror-*` Ed25519 headers from a registered non-revoked Agent; canonical `PATH` excludes query string).
- `GET /v1/agents/{agentId}`: single-agent detail & capability query (same dual-mode auth; `200 {"agent": ...}` when online, `404 agent_offline` when offline).
- `GET /tunnel/v1` (WSS): outbound persistent tunnel from Agent A enforcing the 3-step Ed25519 challenge-signature handshake: `AUTH_HELLO(1)` → `AUTH_CHALLENGE(6)` → `AUTH_RESPONSE(7)` → `AUTH_OK(2)` (failure sends `AUTH_ERROR(3)` and closes WS `4401`; monotonic `generation` atomically replaces previous connections with WS `4001`).
- `GET /exec/v1` (WSS): streaming command execution (blindly proxies `FlagEncrypted` frames and signed `EXEC_STARTED.e2ee`), native chunked file transfers, and end-to-end `PING` probes.
- `POST /v1/pairings`: creates a pairing ticket and sends `PAIR_REQUEST` to the target online Agent.
- `GET /v1/pairings/{requestId}`: polls pairing state (requires constant-time `X-Mirror-Claim-Secret` header; returns relay-verified `agentDeviceId`/`agentPublicKey`/`agentFingerprint` once approved).
- `POST /v1/auth/challenge`: proxies device auth challenge RPC to the target online Agent.
- `POST /v1/auth/exchange`: proxies Ed25519 signature verification to exchange for a short-lived device token (relay MUST NEVER log or persist `deviceToken`).
- `POST /v1/auth/revoke`: statelessly proxies controller-signed Ed25519 self-revoke requests to the target online Agent (zero relay persistence).
- `POST /v1/jobs`: proxies `JOB_CONTROL` (`list`/`status`/`logs`/`cancel`) RPCs to the target online Agent (IP rate-limited; never logs or persists credentials).

### Agent Public-Key Management (`dotrack-plugin-mirror-relay agent`, Schema v2)

`agents.json` uses **Schema v2** (`"version": 2`), storing only `agentId`, `deviceId`, `keyAlgorithm: "ed25519"`, `publicKey` (32-byte raw base64url), `fingerprint`, and status timestamps via same-directory temp file + `fsync` + atomic rename (Unix `0600`). Startup refuses legacy v1 files (no forward compatibility—delete or recreate as Schema v2).

```bash
# 1. Obtain the host's Ed25519 deviceId and publicKey on Environment A
dotrack mirror device init   # if not yet initialized
dotrack mirror device show --output json

# 2. Pre-register the agent's public key on the relay (--secret has been removed)
dotrack-plugin-mirror-relay agent add \
  --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01 \
  --device-id build-linux-01-a3f9c2 \
  --public-key PUAXw-hDiVqStwqnTRt-vJyYLM8uxJaMwM1V8Sr0Zgw

# 3. List all registered agents with fingerprints and status (supports --json)
dotrack-plugin-mirror-relay agent list --agents-file /var/lib/mirror-relay/agents.json --json

# 4. Rotate public key for a non-revoked agent (old private key & API signatures stop working immediately)
dotrack-plugin-mirror-relay agent rotate \
  --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01 \
  --device-id build-linux-01-a3f9c2 \
  --public-key <new-ed25519-public-key-base64url>

# 5. Revoke an agent (immediately invalidates tunnel access & Ed25519 API auth; never resurrected even if --auto-register=true)
dotrack-plugin-mirror-relay agent revoke \
  --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01
```

`--auto-register=true` is enabled by default (TOFU binds the public key atomically after `AUTH_RESPONSE` signature verification, bounded by `--max-agents` default `128`, blocking subsequent hijacking by different keys). For public production deployments, disable `--auto-register=false` and explicitly register trusted public keys with `dotrack-plugin-mirror-relay agent add`.

## 6. On-Demand Relay Binary Download and Offline/Mirror Fallbacks

The plugin includes a multi-platform relay manager caching single-file binaries at `<DataDir>/mirror/relay/<version>/<assetName>`:

- Default repository: `leoninew/dotrack-plugins` (overridable via `mirror:relayRepo` or `--repo`)
- Default version: `0.1.0` (overridable via `mirror:relayVersion` or `--version`)
- Default base URL: `https://github.com/<repo>/releases/download/dotrack-plugin-mirror-relay-v<version>`
- Supported asset filenames:
  - `dotrack-plugin-mirror-relay-<version>-linux-amd64`
  - `dotrack-plugin-mirror-relay-<version>-linux-arm64`
  - `dotrack-plugin-mirror-relay-<version>-windows-amd64.exe`
  - `dotrack-plugin-mirror-relay-<version>-darwin-arm64`
  - `dotrack-plugin-mirror-relay-<version>-darwin-amd64`
- Strict verification: downloads `checksums.txt` (standard `sha256sum` format) first, streams the binary to a temp file, and performs constant-time SHA-256 verification. On mismatch, the temp file is deleted immediately with `checksum_mismatch`; only verified binaries receive executable permissions (Unix `0755`) and are atomically renamed into place.

```bash
# Download and verify only, without starting
dotrack mirror relay download --version 0.1.0

# Inspect resolved local path and cache status
dotrack mirror relay path --version 0.1.0 --output json

# Internal mirror / artifact repository fallback (URL must host both checksums.txt and the target binary)
dotrack mirror relay download \
  --version 0.1.0 \
  --base-url https://artifacts.internal.example.com/dotrack-plugin-mirror-relay/0.1.0

# Fully offline fallback: point directly to a pre-installed executable
dotrack mirror relay start \
  --binary /opt/dotrack-plugin-mirror-relay/dotrack-plugin-mirror-relay \
  --allow-insecure-http \
  --listen 127.0.0.1:8080

# Disable automatic download (fails if cache misses)
dotrack mirror relay start --no-download --allow-insecure-http --listen 127.0.0.1:8080
```

## 7. Credential Security, Precedence, and Audit Logging

### 7.1 `ISecretStore` Keys and Resolution Precedence

All plugin secrets are stored via `ISecretStore` (scope `dotrack.mirror`) or environment variables and are **never written to `config.json`**. `mirror auth` manages only the optional `relay-api-token` (for relay HTTP admin queries).

| Secret / Scoped Key | Environment Variable | Purpose |
| --- | --- | --- |
| `device-private-key` | None (`ISecretStore` only) | Persistent 32-byte Ed25519 private seed (used for `/tunnel/v1` auth, relay read-only API signing, device pairing/challenge-exchange, and E2EE handshake signing) |
| `device-grant-token:<agentId>` | None (managed automatically) | Short-lived cached device grant token for the target Agent |
| `relay-api-token` (global, no `-a`) | `DOTRACK_MIRROR_RELAY_API_TOKEN` | Optional admin Bearer token for `GET /v1/agents*` |

`relay-api-token` resolution precedence (high → low):
1. Explicit CLI flag (`dotrack mirror targets --api-token` and `dotrack mirror capabilities --api-token` only)
2. Environment variable (`DOTRACK_MIRROR_RELAY_API_TOKEN`)
3. `ISecretStore` key (`relay-api-token`)

Note: `dotrack mirror targets` and `dotrack mirror capabilities` prefer a resolved `relay-api-token` (`Authorization: Bearer`); when absent and a local Ed25519 identity is initialized, they automatically authenticate with the four `X-Mirror-*` Ed25519 signature headers.

Inspect active credential sources (never prints plaintext) and clear stored credentials:

```bash
dotrack mirror auth show
dotrack mirror auth clear relay-api-token
dotrack mirror auth clear --all
```

### 7.2 Blind Relay Passthrough and Local Audit Log (`audit.jsonl`)

- `dotrack-plugin-mirror-relay` MUST NEVER validate, log, or persist any device auth token or `claimSecret`, and blindly proxies `FlagEncrypted` frame payloads and flags.
- Target Agent A appends every execution request in JSON Lines format to `<DataDir>/mirror/audit.jsonl` (Unix `0600`), recording:
  - Core fields: `timestamp`, `requestId`, `agentId`, `generation`, `outcome`, `argv`, `shell`, `cwd`, `envKeys` (injected variable **names only**, never values), `exitCode`, `durationMs`, `timedOut`, `cancelled`, `errorCode`;
  - Auth fields: `clientDeviceId`, `authMethod` (`device`), and internal grant tracking fields;
  - Policy field: `policyReason` (populated when execution is blocked by policy).
- Audit logs never record private keys, `deviceAuthToken`, or environment variable values.

## 8. `mirror exec` Details

### 8.1 `--` Passthrough Contract and Common Options

`mirror exec` enables `AllowUnmatchedTokens = true`: place local options before `--` and the remote executable plus all its arguments after `--` so remote flags (such as `-v`, `--help`, `-h`) are not intercepted by the local CLI parser.

```bash
# Default direct argv[] execution (no shell interpretation, preventing command injection; Ed25519 device auth end-to-end)
dotrack mirror exec -t dev-box-01 -- git log -n 5 --oneline

# Enable E2EE (--e2ee and --detach are mutually exclusive; E2EE defaults to on after `join`, pass --no-e2ee to disable per call)
dotrack mirror exec -t dev-box-01 --e2ee -- git status --short

# Launch a background async job and return jobId immediately
dotrack mirror exec -t dev-box-01 --detach -- dotnet test -c Release

# Run pipes/redirection via remote platform shell (Windows: cmd.exe /d /s /c; Unix: /bin/sh -c)
dotrack mirror exec -t dev-box-01 --shell -- 'ls -la | head -n 5'

# Specify remote working directory, timeout (seconds), and injected environment variables
dotrack mirror exec -t dev-box-01 \
  --cwd /workspace/app \
  --timeout 120 \
  -e LC_ALL=C.UTF-8 \
  -e BUILD_ENV=ci \
  -- dotnet test -c Release

# Stream local stdin (auto-forwarded when stdin is redirected; pass --no-stdin to close immediately)
cat payload.bin | dotrack mirror exec -t dev-box-01 -- sha256sum
dotrack mirror exec -t dev-box-01 --no-stdin -- my-tool

# Clean structured JSON output for scripts or agents (stdout emits a single JSON object)
dotrack mirror exec -t dev-box-01 --output json -- uname -a

# Force raw binary byte streaming even when global output format is JSON
dotrack mirror exec -t dev-box-01 --raw -- cat archive.tar.gz > local.tar.gz
```

`--output json` fields: `transportOk`, `agentId`, `requestId`, `remoteExitCode`, `durationMs`, `timedOut`, `cancelled`, `stdout`, `stderr`, `errorCode`, `errorMessage` (plus `jobId` when `--detach` is used).

### 8.2 Exit Code and Error Code Contract

| Exit Code | Meaning | Details |
| --- | --- | --- |
| `0–255` | Remote process exit code | Propagated verbatim (clamped to `0–255`) upon receiving `EXEC_EXIT` |
| `2` | Local CLI usage/argument error | Missing relay URL (`--relay` / `mirror:relayUrl` / `DOTRACK_MIRROR__RELAYURL`), missing `--target`, missing command after `--`, `--e2ee` combined with `--detach`, conflicting flags (`--resume --no-resume`, `--e2ee --no-e2ee`, mutually exclusive `--list-codes`/`--clear-codes`/`--background`, `--events-json` with `--background`/`--list-codes`/`--clear-codes`), invalid `--env`/`--timeout`/`--chunk-size`/`--window-size` |
| `124` | Remote execution timeout | Exceeded `min(--timeout, agent --max-timeout)`; Agent A terminates the process tree and returns `timedOut: true` |
| `127` | Remote command not found | Remote executable does not exist; Agent A writes diagnostic to `stderr` and returns `exitCode: 127` |
| `130` | Local `Ctrl+C` interrupt | `exec` sends `EXEC_SIGNAL(SIGINT)` (3s grace window); `push`/`pull` preserves partial `.part` files for resume and exits `130` |
| `255` | Transport / auth / policy / E2EE / file / job error | Relay unreachable, agent offline, `device_not_trusted`, `device_revoked`, `policy_denied`, `e2ee_required`, `e2ee_handshake_failed`, `job_not_found`, `join_code_invalid`, `agent_identity_mismatch`, `file_not_found`, `file_exists`, `is_directory`, `path_denied`, `file_too_large`, `insufficient_space`, `checksum_mismatch`, `transfer_aborted`, `transfer_timeout`, tunnel disconnect, or concurrency limit exceeded; prints `[mirror:<errorCode>] <message>` to `stderr` and sets `transportOk: false` in `--output json` |

### 8.3 Windows / Unix Console Encoding Notes

- Default streaming mode (and `--raw`) proxies `stdin`, `stdout`, and `stderr` **byte-for-byte without transcoding** through `ICommandStreams`, preserving binary payloads and NUL (`0x00`) bytes intact.
- Cross-platform text calls (such as calling a UTF-8 Linux/macOS host from a legacy Windows code-page console, or calling Windows `cmd.exe` outputting GBK/CP936 from Linux) may show garbled non-ASCII characters if console encodings differ:
  - On Windows terminals (controller or target), enable UTF-8 (for example, `chcp 65001` or `[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new()` in PowerShell);
  - Pass `-e LC_ALL=C.UTF-8` or `-e PYTHONUTF8=1` when needed to force UTF-8 output on the remote tool;
  - `--output json` always decodes captured `stdout`/`stderr` as UTF-8 JSON strings.

### 8.4 Native Chunked File and Directory Transfers (`mirror push` / `mirror pull` / `mirror cp`)

Built on `mirror-v1` file-stream frames (`FILE_OPEN(30)` / `FILE_READY(31)` / `FILE_CHUNK(32)` / `FILE_DONE(33)`), reusing the existing `/exec/v1` tunnel, E2EE, and zero-trust device auth stack with blind, zero-disk relay forwarding (`--max-transfer-streams` defaults to 8 concurrent transfer streams to protect small-memory containers against OOM).

```bash
# Upload a local file to the remote default working directory (resume enabled, no silent overwrite, inherits profile defaultE2ee)
dotrack mirror push ./release.bin

# Specify remote path, chunk/window size, and allow overwriting an existing destination file
dotrack mirror push ./release.bin /workspace/artifacts/release.bin \
  --chunk-size 256k \
  --window-size 2m \
  --overwrite

# Download a remote file into a local directory (automatically appends filename)
dotrack mirror pull /workspace/artifacts/release.bin ./downloads/

# Recursively transfer directories with streaming Gzip compression and exclude globs (built-in System.Formats.Tar, no external tar needed)
dotrack mirror push -R -z --exclude .git --exclude "node_modules/**" ./dist /workspace/dist
dotrack mirror pull -R -z /workspace/logs ./local-logs

# scp-style `mirror cp` sugar (handles Windows drive letters C:\... and <agentId>:<remotePath>)
dotrack mirror cp ./release.bin dev-box-01:/workspace/release.bin
dotrack mirror cp -R -z dev-box-01:/workspace/dist ./dist-copy

# Disable resume to restart from byte 0, or disable E2EE; force compression on already-compressed extensions via --compress-force
dotrack mirror push ./release.bin /workspace/release.bin --no-resume --no-e2ee
dotrack mirror push -z --compress-force ./data.zip /workspace/data.zip

# Script & UI-friendly mode: single clean JSON object on stdout, NDJSON progress events on stderr (or --no-progress to silence)
dotrack mirror pull /workspace/release.bin ./release.bin --output json --progress-json
```

Key behaviors and policies:
- **Chunking and flow control**: default chunk size `64 KiB` (`64k`–`512k`), default sliding window `512 KiB` (`512k`–`4m`; replenishes `STREAM_WINDOW` every half-window to balance low-bandwidth anti-bufferbloat and high throughput; high-BDP links can raise up to `--chunk-size 256k --window-size 4m`), default idle timeout `60s` (`--idle-timeout`);
- **Default resume and corruption prevention (single files)**: receivers write to a hidden sibling `.mirror-<sha256[..12]>.part` (Unix `0600`); subsequent runs default to `--resume` and verify the existing `.part` prefix `SHA-256`, resuming from offset on match or rejecting modified upload sources with `checksum_mismatch` (retry with `--no-resume`); atomic move into destination occurs only after full-stream `SHA-256` verification passes;
- **Recursive directory transfer (`-R|--recursive`) and Tar Slip defense**: short flag is uppercase `-R` (`-r|--relay` is reserved); senders stream PAX Tar via `.NET`'s built-in `System.Formats.Tar` (no full temporary tar archive), supporting `--exclude` globs (max 64) and empty directories; receivers enforce strict Tar Slip checks (rejecting absolute paths, Windows drive letters, NUL bytes, `..`, `SymbolicLink`/`HardLink`, and parent symlink escapes, plus `MaxDirectoryEntries` and `maxFileSizeBytes` limits) and verify end-to-end uncompressed Tar stream `SHA-256`;
- **Streaming compression (`-z|--compress`)**: applied strictly before E2EE; single-file mode auto-skips already-compressed extensions (`.zip`/`.gz`/`.tgz`/`.bz2`/`.xz`/`.zst`/`.7z`/`.nupkg`/`.jpg`/`.png`/`.mp4`, etc.) unless `--compress-force` is passed; enabling Gzip sets `resumeOffset = 0`, and `SHA-256` always hashes the uncompressed source stream;
- **Default overwrite protection**: both single-file and directory transfers reject existing destination files with `file_exists` (exit code `255`) unless `--overwrite` is explicitly passed; passing a directory without `-R` returns `is_directory`;
- **Progress reporting**: TTY `stderr` renders a throttled single-line progress bar (bar, percentage, transferred/total size, speed, ETA, file count, `(gzip, E2EE)` tags); non-TTY falls back to plain milestone lines; `--output json` keeps `stdout` a single JSON object (including `entryType`/`compression`/`filesTransferred`/`wireBytesTransferred`);
- **Agent policy and revocation**: `--policy-file` and `devicePolicies` support `allowFileUpload` (default `true`), `allowFileDownload` (default `true`), `allowedTransferRoots` (falls back to `allowedCwds`, resolving symlinks component-by-component to prevent traversal), and `maxFileSizeBytes`. Live `dotrack mirror trust revoke <deviceId>` immediately aborts in-flight file transfers and records the event in `<DataDir>/mirror/audit.jsonl`.

## 9. Local Build, Dual-Target Packaging, and Cross-Language Testing

### 9.1 Go Relay Tests and 5-Platform Build

```bash
# Full Go relay test suite: protocol fixtures (frames, device_auth, stage3, unified_identity, join_code, file_transfer, file_transfer_ext, join_token, symmetric_unbind),
# Ed25519 handshakes & API signing, pairing rate limits, concurrency/backpressure/reconnect/revocation/jobs/file streams
cd relays/dotrack-plugin-mirror-relay
go vet ./...
go test -race -count=1 ./...

# Return to repository root and build 5-platform binaries + checksums.txt (with automatic verification)
cd ../..
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
```

> Note: on Windows without a C compiler (`gcc`), run `-race` inside Docker: `docker run --rm -v "$(pwd):/src" -w /src/relays/dotrack-plugin-mirror-relay golang:1.25 go test -race -count=1 ./...`.

### 9.2 .NET Plugin Dual-Target Build, Test, and Packaging (`net8.0` & `net10.0`)

If `Dotrack.Sdk 0.0.3` has not yet been pushed to public NuGet.org, generate a local feed from the sibling `../dotrack` repository first:

```bash
bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed
```

Build and run the full test suite (cross-language fixtures, unit tests, and cross-process E2E tests):

```bash
dotnet build Dotrack.Plugins.sln -c Release \
  -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"

dotnet test Dotrack.Plugins.sln -c Release --no-build
```

Pack all plugins (or target one via `--plugin dotrack-plugin-mirror`) into `.nupkg` packages (auto-detects `./artifacts/dotrack-feed`, runs unit tests by default, and outputs SHA-256):

```bash
bash scripts/pack-plugins.sh --output ./artifacts/packages

# Build 6-platform self-contained archives (dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz})
# No relayUrl is baked by default (only allowCleartextSecretFallback: true); pass --default-relay https://relay.example.com for private builds
bash scripts/build-bundle.sh --rid win-x64,linux-x64 --output ./artifacts/bundle-dist
```

Pass `--skip-tests` to skip tests during packing, `--plugin <name>` to filter by project name or PackageId, `--version <semver>` to override the package version, and `--default-relay <url>` to optionally bake a default relay URL into custom bundle builds.
