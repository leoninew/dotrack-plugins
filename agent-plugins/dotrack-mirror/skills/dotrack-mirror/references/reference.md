English | [简体中文](reference.zh-CN.md)

# Dotrack Mirror Deep Reference

Deep reference companion for the `dotrack-mirror` skill covering platform distribution channels, exit and error code contracts, agent policy JSON, configuration precedence, local state inventory, and self-hosted Go relay operations.

## 1. Distribution & Installation Channels

Both controller and agent hosts use the same self-contained archive (`~9.5–10.0 MiB`, bundling the `dotrack` host, `dotrack-plugin-mirror [bundled]`, and `defaults/config.json` with `allowCleartextSecretFallback: true`, requiring neither `.NET SDK` nor `libicu`). Archives are named `dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`, published alongside `dotrack-plugin-mirror.<ver>.nupkg` (for offline installation into an existing `dotrack` host) and unified `checksums.txt`.

- **GitHub Releases**: <https://github.com/leoninew/dotrack-plugins/releases>
- **NuGet.org**: <https://www.nuget.org/packages/dotrack-plugin-mirror>

Supported platform RIDs (`6` targets):
- `win-x64` (`dotrack-plugin-mirror-<ver>-win-x64.zip`)
- `win-arm64` (`dotrack-plugin-mirror-<ver>-win-arm64.zip`)
- `osx-arm64` (`dotrack-plugin-mirror-<ver>-osx-arm64.tar.gz`)
- `osx-x64` (`dotrack-plugin-mirror-<ver>-osx-x64.tar.gz`)
- `linux-x64` (`dotrack-plugin-mirror-<ver>-linux-x64.tar.gz`)
- `linux-arm64` (`dotrack-plugin-mirror-<ver>-linux-arm64.tar.gz`)

> - Clear macOS Gatekeeper quarantine after browser download: `xattr -dr com.apple.quarantine .`
> - Configure your relay URL once on each agent host: `dotrack config set mirror:relayUrl https://<your-relay> --base` (or pass `-r https://<your-relay>` on first `mirror up`).

## 2. Exit Codes & `[mirror:<errorCode>]` Contract

### Exit Codes

| Exit Code | Meaning | Notes |
| --- | --- | --- |
| `0–255` | Remote process exit code | Passed through verbatim after `EXEC_EXIT` (clamped `0–255`) |
| `2` | Local CLI usage/validation error | Missing relay URL, missing `--target` or command after `--`, conflicting options, invalid `--env`/`--timeout`/`--chunk-size`/`--window-size` |
| `124` | Remote execution timeout | Exceeded `min(--timeout, agent --max-timeout)`; agent terminates process tree (`timedOut: true`) |
| `127` | Remote command not found | Executable does not exist on agent |
| `130` | Local `Ctrl+C` interruption | `exec` sends `EXEC_SIGNAL(SIGINT)` (3s grace); `push`/`pull` preserves `.part` for resume |
| `255` | Transport/auth/policy/E2EE/transfer/job error | `stderr` prints `[mirror:<errorCode>] <message>`; `--output json` sets `transportOk: false` |

### Error Code Groups

- **Identity & pairing**: `join_code_invalid`, `pairing_expired`, `agent_identity_mismatch`, `device_not_trusted`, `device_revoked`, `invalid_device_auth`, `auth_failed`.
- **Encryption & policy**: `e2ee_required`, `e2ee_handshake_failed`, `policy_denied` (see `policyReason` in agent `audit.jsonl`).
- **Transfer & jobs**: `file_not_found`, `file_exists`, `is_directory`, `path_denied`, `file_too_large`, `insufficient_space`, `checksum_mismatch`, `transfer_aborted`, `transfer_timeout`, `job_not_found`.
- **Infrastructure**: `relay_unreachable`, `agent_offline`, `service_install_failed`, `service_start_failed`, `secret_store_error`.
- **Self-update (local & remote)**: `update_source_invalid`, `update_version_invalid`, `unsupported_platform`, `download_failed`, `checksum_not_found`, `invalid_checksum_manifest`, `archive_invalid`, `update_precheck_failed`, `foreground_agent_running`, `linked_plugin_blocked`, `update_rollback_failed`, `update_failed`, `update_verify_timeout`.

## 3. Agent Policy JSON & Security Rules

Load via `dotrack mirror up --policy-file <path>` (CLI flags `--allow`/`--deny`/`--allow-cwd`/`--no-shell`/`--allow-env`/`--expose`/`--require-e2ee` merge/override policy file fields):

```json
{
  "allowShell": false,
  "allowedCommands": ["git", "dotnet", "docker"],
  "deniedCommands": ["rm", "shutdown"],
  "allowedCwds": ["/workspace", "/srv/builds"],
  "allowedEnvKeys": ["LC_ALL", "DOTNET_CLI_TELEMETRY_OPTOUT"],
  "exposeTools": ["git", "dotnet", "docker"],
  "requireE2ee": false,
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

- In `allowlist` mode, `allowShell` defaults to `false` and dangerous injection env vars (`PATH`, `PATHEXT`, `LD_PRELOAD`, `LD_LIBRARY_PATH`, `LD_AUDIT`, `DYLD_INSERT_LIBRARIES`, `DYLD_LIBRARY_PATH`, `DYLD_FRAMEWORK_PATH`, `NODE_OPTIONS`, `PYTHONSTARTUP`, `PYTHONPATH`, `PYTHONHOME`, `DOTNET_STARTUP_HOOKS`, `COMPLUS_StartupHooks`, `CORECLR_PROFILER`, `CORECLR_PROFILER_PATH`, `BASH_ENV`, `ENV`, `IFS`, `GIT_SSH_COMMAND`, `GIT_EXEC_PATH`, `PERL5OPT`, `RUBYOPT`, `JAVA_TOOL_OPTIONS`) are blocked unless explicitly listed in `allowedEnvKeys`.
- `allowedTransferRoots` defaults to `allowedCwds` and resolves symlinks component-by-component to prevent `..` or symlink escape.
- Both `EXEC_OPEN.Cwd` and `FILE_OPEN.RemotePath` expand `~`, `~/`, and `~\` (never `~otheruser`) **before** canonicalization, symlink resolution, and policy boundary enforcement.
- Enabling `--workspace-only` or `mirror:restrictToWorkspace=true` locks `allowedCwds` (and fallback `allowedTransferRoots`) to the active workspace, rejects out-of-workspace base or `devicePolicies` overrides with exit code `2`, and normalizes empty per-device root arrays to `null` so overrides cannot silently bypass the sandbox.

## 4. Configuration Precedence, Secrets & Local Files

### Non-Secret Precedence (Highest → Lowest)

1. CLI options (`-r`, `-t`, `--workdir`, etc.)
2. Environment variables (`DOTRACK_MIRROR__RELAYURL`, `DOTRACK_MIRROR__DEFAULTTARGET`, `DOTRACK_MIRROR__AGENTID`, `DOTRACK_MIRROR__WORKDIR`, `DOTRACK_MIRROR__RESTRICTTOWORKSPACE`, `DOTRACK_MIRROR__ALLOWCLEARTEXTSECRETFALLBACK`, `DOTRACK_MIRROR__UPDATEBASEURL`)
3. Paired host inventory (`<DataDir>/mirror/paired-targets.json`, per-host `relayUrl` and pinned public key)
4. Plugin profile (`<DataDir>/mirror/profiles/<profile>.json`, including `workDir`, `restrictToWorkspace`)
5. Host `IConfiguration` (user `config.json` > archive `<AppDir>/defaults/config.json`, including `mirror:workDir`, `mirror:restrictToWorkspace`)
6. Code defaults (no built-in hardcoded relay URL; default workspace `~/.dotrack/workspace`, default `restrictToWorkspace=false`)

### Secret Store (`ISecretStore`, scope `dotrack.mirror`)

- `device-private-key`: stored exclusively in `ISecretStore` (Windows DPAPI / macOS Keychain isolated by `DOTRACK_HOME` hash / Linux headless `0600` file).
- `device-grant-token:<agentId>`: 10-minute short-lived `mdt_` token cache, auto-renewed and cleaned on unbind/revocation.
- `relay-api-token` (env `DOTRACK_MIRROR_RELAY_API_TOKEN`): optional relay management Bearer token managed via `dotrack mirror auth <set|show|clear>`.

### Default Paths (Override All via `DOTRACK_HOME`)

| Platform | `<DataDir>` | `<ConfigDir>` |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%/dotrack/data` | `%LOCALAPPDATA%/dotrack/config` |
| Linux | `~/.local/share/dotrack` | `~/.config/dotrack` |
| macOS | `~/Library/Application Support/dotrack/data` | `~/Library/Application Support/dotrack/config` |

Key files under `<DataDir>/mirror/`: `device.json`, `profiles/<profile>.json`, `paired-targets.json`, `aliases.json`, `trusted-devices.json`, `join-codes.json` (`0600`), `runtime-state.json`, `control-commands.json`, `update-state.json`, `audit.jsonl` (`0600`), `logs/agent-<profile>.log`, `logs/update-<updateId>.log`.
Default business workspace: `~/.dotrack/workspace` (physically isolated from `<ConfigDir>` / `<DataDir>`; overlapping paths emit `[mirror:workspace_overlap]` warnings on `stderr`).

### Identifier Constraints

- `deviceId`: `^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$` (default `<hostname-slug>-<6hex>`, fallback `host-<6hex>`)
- `agentId`: `^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$` (defaults to local `deviceId` when `-a` is omitted)
- `alias`: `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`

## 5. Self-Hosted Go Relay Operations (`dotrack-plugin-mirror-relay`)

`dotrack-plugin-mirror-relay serve` requires exactly one mutually exclusive deployment mode:

| Mode | Use Case | Required Flags |
| --- | --- | --- |
| `direct_tls` | Direct public TLS termination | `--tls-cert <pem> --tls-key <pem>` |
| `trusted_proxy` | Behind Nginx / Caddy / Traefik TLS proxy (recommended) | `--trusted-proxy --public-origin https://...` (plus `--trusted-proxy-cidrs`) |
| `http` | Local / isolated LAN testing only | `--allow-insecure-http` |

```bash
# Local plaintext test relay
dotrack-plugin-mirror-relay serve --listen 127.0.0.1:8080 --allow-insecure-http --agents-file ./agents.json

# Production behind reverse proxy (strict pre-registration mode)
dotrack-plugin-mirror-relay serve \
  --listen 127.0.0.1:8443 \
  --trusted-proxy \
  --public-origin https://relay.example.com \
  --trusted-proxy-cidrs 127.0.0.1,10.0.0.0/8 \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json \
  --auto-register=false

# agents.json Schema v2 management (Ed25519 public keys & fingerprints only)
dotrack-plugin-mirror-relay agent list --agents-file ./agents.json --json
dotrack-plugin-mirror-relay agent add --agents-file ./agents.json --id <agentId> --device-id <devId> --public-key <pubKey>
dotrack-plugin-mirror-relay agent rotate --agents-file ./agents.json --id <agentId> --device-id <devId> --public-key <newPubKey>
dotrack-plugin-mirror-relay agent revoke --agents-file ./agents.json --id <agentId>
```

> Reverse proxies must forward WebSocket headers (`Upgrade`/`Connection`), set `X-Forwarded-Proto: https`, disable response buffering (Nginx `proxy_buffering off` / Caddy `flush_interval -1`), and set read/write timeouts above the heartbeat interval.
