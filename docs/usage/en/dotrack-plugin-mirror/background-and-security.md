English | [简体中文](../../zh-CN/dotrack-plugin-mirror/后台运行与权限管理.md)

# Background Hosting & Security Policies

This guide covers persistent background agent hosting, live status inspection, disconnecting or revoking controllers, and restricting remote execution with allowlist policies.

## Running the Agent in the Background

Pass `-b` (`--background`) to host the agent persistently without administrator/`sudo` privileges. When `--workdir` is omitted, Mirror automatically creates and uses **`~/.dotrack/workspace`** (avoiding ephemeral launch directories, Windows `System32`, or macOS `/`). Pass `--workdir` and/or `--workspace-only` to customize or lock down the workspace:

```bash
# Persist in background using default ~/.dotrack/workspace
dotrack mirror up --background

# Custom workspace locked down with sandbox mode
dotrack mirror up --background --workdir /workspace --workspace-only
```

Workspace precedence (highest → lowest): CLI `--workdir` > env `DOTRACK_MIRROR__WORKDIR` > profile `workDir` > host config `mirror:workDir` > default `~/.dotrack/workspace` (expands `~`, `~/`, `~\`, never `~otheruser`; missing non-default directories exit with code `2`). If the workspace overlaps host config or data directories, a `[mirror:workspace_overlap]` security warning is emitted to `stderr`.

The background agent automatically reconnects after network hiccups, Wi-Fi switches, or sleep/wake cycles.

Default user-level hosting by platform:

- **Windows**: Current-user Scheduled Task (`schtasks`) launched headlessly via `conhost.exe --headless` (no console window); starts automatically on user logon.
- **macOS**: Current-user `LaunchAgent`; starts automatically on user logon.
- **Linux**: Prefers `systemd --user`; in containers or minimal environments without `systemd`/user D-Bus, automatically falls back to a detached background process without failing.

### Managing the Background Service (`mirror service`)

```bash
# Inspect service state and live tunnel status
dotrack mirror service status

# Tail background logs (default 50 lines; range 1–5000)
dotrack mirror service logs --lines 100

# Stop / start the service
dotrack mirror service stop
dotrack mirror service start

# Gracefully stop and uninstall the user-level service
dotrack mirror service uninstall
```

> In Linux containers that fall back to a detached background process, `service status`, `service logs`, and `service stop` (or `disconnect --agent`) still work cleanly; however, the process does not auto-start after a container restart—re-run `dotrack mirror up --background`.

## Live Status (`status`) & Workspace (`workspace`)

Inspect local device ID, agent runtime state, active streams, workspace details (`workspace`: `path`, `source`, `exists`, `isDefault`, `restrictToWorkspace`; reflects live `RuntimeState.WorkDir` when the agent is running), and paired host count on any machine:

```bash
dotrack mirror status
dotrack mirror status --output json

# Read-only workspace inspection (path, source, free disk space, sandbox flag, overlap warnings, stale update dirs)
dotrack mirror workspace
dotrack mirror workspace show --output json

# Preview / remove direct non-symlink .dotrack-mirror-update-* staging dirs inside the workspace
dotrack mirror workspace clean --dry-run
dotrack mirror workspace clean --output json
```

## Disconnecting & Revoking Access

Either the **agent** or the **controller** can disconnect or revoke trust.

### On the Agent Host

Check active stream IDs (`stream=...`) or controller device IDs (`device=...`) via `dotrack mirror status` or `dotrack mirror trust list`:

```bash
# Abort a single running command or file transfer stream
dotrack mirror disconnect --stream <streamId>

# Kick all active sessions from a controller (keeps trust record)
dotrack mirror disconnect --device <deviceId>

# Kick and permanently revoke a controller (immediately terminates active tasks)
dotrack mirror disconnect --device <deviceId> --revoke

# Gracefully stop the local agent process
dotrack mirror disconnect --agent
```

Manage the trust store directly (applies whether the agent is online or offline):

```bash
# List authorized controllers (add --include-revoked to show revoked entries)
dotrack mirror trust list
dotrack mirror trust list --include-revoked

# Permanently revoke a controller's access
dotrack mirror trust revoke <deviceId>
```

### On the Controller Host

Unbind a remote host (both commands are equivalent):

```bash
dotrack mirror hosts remove <alias-or-deviceId>
dotrack mirror disconnect --host <alias-or-deviceId>
```

- **When the agent is online**: The controller sends an Ed25519-signed self-revocation so the agent revokes trust and cancels active sessions before cleaning local records and cached tokens.
- **When the agent is offline**: Local records are cleaned immediately without blocking, and a follow-up `dotrack mirror trust revoke <controllerDeviceId>` command is displayed for the agent.

## Restricting Remote Commands & Directories (Security Policy)

By default, authorized controllers can run commands and access files permitted to the OS user running the agent. To lock down a server or build machine to **specific commands and directories**, pass policy flags or a policy file on `mirror up`.

### Quick CLI Policy Flags

Specifying allowed commands (`--allow` or non-empty `allowedCommands` in a policy file) automatically switches the agent into strict **allowlist mode**, disabling `--shell` by default and blocking dangerous injection environment variables:

```bash
dotrack mirror up --workdir /workspace --allow git,dotnet,python3 --deny rm,shutdown --allow-cwd /workspace --no-shell --allow-env LC_ALL,PYTHONUTF8 --require-e2ee
```

Key policy options:

| Option | Description |
| --- | --- |
| `--allow <commands>` | Allow only these executables (comma-separated or repeatable) |
| `--deny <commands>` | Explicitly block these executables (overrides `--allow`) |
| `--allow-cwd <dirs>` | Restrict command working directories (and file transfer roots unless `allowedTransferRoots` is set) |
| `--workspace-only` | Lock `allowedCwds` (and default `allowedTransferRoots`) to the active workspace; also configurable via `mirror:restrictToWorkspace=true` or `DOTRACK_MIRROR__RESTRICTTOWORKSPACE=true`. Rejects out-of-workspace base or `devicePolicies` overrides with exit code `2` and normalizes empty per-device lists to `null` |
| `--no-shell` | Unconditionally disallow remote `--shell` execution |
| `--allow-env <keys>` | Environment variable names permitted from controllers in allowlist mode |
| `--require-e2ee` | Require end-to-end encryption for all commands and transfers (rejects `--detach`) |
| `--policy-file <path>` | Load full JSON policy rules (including file transfer and per-device overrides) |

### JSON Policy File (File Transfer & Per-Device Rules)

Create a policy file (for example `/etc/mirror-agent/policy.json`):

```json
{
  "allowShell": false,
  "allowedCommands": ["git", "dotnet", "docker"],
  "deniedCommands": ["rm", "shutdown"],
  "allowedCwds": ["/workspace", "/srv/builds"],
  "allowedEnvKeys": ["LC_ALL", "PYTHONUTF8"],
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

Defaults and rules:
- `allowShell`: defaults to `true` in unrestricted mode, `false` when `allowedCommands` is configured.
- `allowFileUpload` / `allowFileDownload`: default to `true`.
- `allowedTransferRoots`: inherits `allowedCwds` if omitted.
- `requireE2ee`: defaults to `false`.
- `devicePolicies`: keyed by controller device ID (check via `dotrack mirror device show` on that controller); non-empty fields override the top-level base policy.

### Applying Policy Changes to Background Services

`mirror up --background` persists `--policy-file`, `--allow`, `--workdir`, and other policy flags into the service definition:

```bash
dotrack mirror up --background --workdir /workspace --policy-file /etc/mirror-agent/policy.json
```

- **Edited `policy.json` only**: Restart the service (`dotrack mirror service stop` then `dotrack mirror service start`).
- **Changed CLI flags**: Stop the service (`dotrack mirror service stop`) and re-run `dotrack mirror up --background ...` with the updated flags.

Blocked requests fail immediately and are logged in `<DataDir>/mirror/audit.jsonl`.

## Inspecting or Rotating Local Identity (`device`)

```bash
# Display local device ID, label, and public key fingerprint (never prints private key)
dotrack mirror device show

# Rotate key pair (preserves device ID; existing peers must re-pair)
dotrack mirror device rotate --label "Office-PC-2026"
```

> After rotating an agent's key, run `dotrack mirror up` to issue a new token, verify the new fingerprint out-of-band, and re-bind on each controller with `dotrack mirror join <new-token> --force-pair`.

## Where Data & Secrets Are Stored

Run `dotrack config path` at any time to see active directories (or override everything with `DOTRACK_HOME`):

| Platform | Config Directory | Data & Logs Directory |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%/dotrack/config` | `%LOCALAPPDATA%/dotrack/data` |
| macOS | `~/Library/Application Support/dotrack/config` | `~/Library/Application Support/dotrack/data` |
| Linux | `~/.config/dotrack` | `~/.local/share/dotrack` |

- **Mirror data files**: Stored under `<DataDir>/mirror/` (paired hosts, trust store, aliases, `logs/agent-<profile>.log`, `audit.jsonl`).
- **Mirror default workspace**: `~/.dotrack/workspace` (physically isolated from host config/data directories; avoid pointing `--workdir` at `<ConfigDir>` or `<DataDir>` or their parent/child directories).
- **Private keys & short-lived tokens**: Never written in plaintext to `config.json`—protected by DPAPI on Windows, Login Keychain on macOS, or user-only `0600` files on headless Linux when enabled.

---

Previous: [Exec & File Transfer](exec-and-transfer.md) | Next: [Troubleshooting](troubleshooting.md) | [Mirror Home](README.md)
