English | [简体中文](../../zh-CN/dotrack-plugin-mirror/命令速查.md)

# Command Reference

Standalone command and option reference for Dotrack Mirror, organized by command group with defaults, mutual-exclusion rules, and exit codes. For task-oriented guides, see [Connect & Multi-Host](connect-and-hosts.md), [Exec & File Transfer](exec-and-transfer.md), and [Background & Security](background-and-security.md).

## Entry Points & Shorthands

Regardless of installation route, `dotrack` is always the primary entry point:

| Syntax | Description |
| --- | --- |
| `dotrack mirror <subcommand> [options]` | Canonical entry point |
| `dotrack m <subcommand> [options]` | Built-in `mirror` shorthand |
| `dotrack m x -- <remote-cmd>` | Built-in `dotrack mirror exec` shorthand |
| `dm <command>` | Optional local shim (`dotrack mirror shortcut install`, delegates to `dotrack mirror`) |

## Subcommand Overview

| Group | Subcommand | Purpose |
| --- | --- | --- |
| Agent Online | `up` | Bring this host online (foreground default, `-b` background) and issue a `dmj1_...` join token |
| Pairing & Hosts | `join <token>` | Pair with an agent using a `dmj1_...` token |
| | `hosts` (alias `ls`) | List paired hosts; subcommands `rename`, `remove`/`rm`, `--probe` |
| | `use <selector>` | Set the default target host (alias or device ID) for the active profile |
| | `ping [target]` | End-to-end reachability and RTT probe |
| | `status` | Show local device ID, agent runtime state, active streams, workspace info, and paired host summary |
| | `disconnect` | Cancel a stream, kick/revoke a controller, stop the local agent, or unbind a remote host |
| | `workspace` | Inspect workspace (`show`, read-only) or clean stale `.dotrack-mirror-update-*` staging directories (`clean [--dry-run]`) |
| Remote Exec & Jobs | `exec` (alias `x`) | Run a remote command (place remote command & args after `--`) |
| | `jobs` | Manage `--detach` jobs: `list`/`ls`, `status`, `logs`, `cancel` |
| | `alias` / `run <name>` | Manage (`set`/`list`/`show`/`remove`/`export-shims`) and run saved remote command aliases |
| File Transfer | `cp <src> <dst>` | `scp`-style transfer between local path and `<alias>:<remote-path>` |
| | `push <local> [remote]` | Upload file or directory (`-R`) to default/specified host |
| | `pull <remote> [local]` | Download file or directory (`-R`) from default/specified host |
| Service, Identity & Trust | `service` | Manage user-level background service: `install`, `uninstall`, `start`, `stop`, `status`, `logs` |
| | `trust` | Manage agent trust store: `list`, `revoke <deviceId>` |
| | `device` | Manage local Ed25519 identity: `init`, `show`, `rotate` |
| | `shortcut` | Manage optional `dm` shim: `install`, `uninstall`, `status` |
| | `update` | Local or remote (`-t`/`--all`, requires remote `0.2.8+`) update check, dry-run, and decoupled self-update (bundles & plugins) |
| Relay & Discovery | `relay` | Self-hosted relay helper: `download`, `path`, `start`, `status` |
| | `auth` | Manage optional relay API Bearer token: `set`, `show`, `clear` |
| | `targets` | Query currently online agents from the relay (authenticated) |
| | `capabilities` (alias `caps`) | Inspect an online agent's policy mode, tags, E2EE requirement, and exposed tools |

---

## `mirror up` Full Option Reference

`dotrack mirror up [options]` runs in the **foreground** by default and prints a 15-minute, single-use `dmj1_...` join token.

- **Single-instance tunnel reuse**: If an active agent process/service with the same `agentId` is already running locally, re-running `dotrack mirror up` reuses the existing tunnel, issues a fresh join token, and exits without displacing the tunnel.
- **Foreground hotkeys** (type line + Enter): `i` (`invite`) issues a new token, `s` (`status`) prints status, `q` (`quit`/`exit`) stops gracefully.
- **Relay resolution precedence**: `-r/--relay` > `DOTRACK_MIRROR__RELAYURL` > active profile (`default`) > host `config.json` / custom bundle `defaults/config.json` (**no hardcoded built-in default relay**; configure once via `dotrack config set mirror:relayUrl <url> --base` or pass `-r <url>`).
- **Mutually exclusive**: `--list-codes`, `--clear-codes`, `-b/--background`, and `--events-json` cannot be combined.

### Hosting Mode

| Option | Description | Default |
| --- | --- | --- |
| `-b, --background` | Install and start user-level background service (detached fallback on Linux without `systemd`), then exit | Off (foreground) |
| `--events-json` | Emit single-line NDJSON lifecycle events (`schemaVersion: 1`) to `stderr` (foreground only) | Off |
| `--dotrack-path <path>` | Override the `dotrack` executable path written to service scripts | Auto-detected |

### Connectivity & Identity

| Option | Description | Default |
| --- | --- | --- |
| `-r, --relay <url>` | Relay base URL (persisted to active profile) | Inherited by precedence (required) |
| `-a, --agent-id <id>` | Explicit agent ID (`^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`) | Profile value or local device ID |
| `--workdir <dir>` | Default remote working directory (supports `~`/`~/`/`~\`; persisted only when passed explicitly; defaults to auto-created `~/.dotrack/workspace`) | `~/.dotrack/workspace` |
| `--workspace-only` | Enable workspace sandbox restricting commands and file transfers to the active workspace (exit code `2` on conflict with out-of-workspace `--allow-cwd`/`--policy-file`) | `mirror:restrictToWorkspace` (default off) |
| `--label <label>` | Display label stored when initializing `device.json` | System hostname |
| `--tag <tag>` | Capability/routing tag announced to relay (repeatable or comma-separated) | None |
| `--expose <tool>` | Tool name probed and advertised to clients (repeatable or comma-separated) | None |
| `--skip-probe` | Skip pre-start `GET /healthz` relay check | Off |
| `--timeout <sec>` | Relay health probe timeout in seconds | `15` |

### Join Token Controls

| Option | Description | Default |
| --- | --- | --- |
| `--no-join-code` | Connect without issuing a new `dmj1_...` token | Off |
| `--join-code-ttl <sec>` | Token lifetime in seconds (`30–3600`) | `900` (15 min) |
| `--join-code-uses <n>` | Maximum successful uses (`1–20`) | `1` |
| `--list-codes` | List active code metadata (never prints plaintext) and exit; filterable with `-a` | Off |
| `--clear-codes` | Revoke all pending codes and exit; filterable with `-a` | Off |

### Security Policy

| Option | Description | Default |
| --- | --- | --- |
| `--require-e2ee` | Require E2EE for all exec and transfer streams (rejects `--detach`) | Off |
| `--policy-file <path>` | Load full execution and file-transfer policy JSON | None (unrestricted) |
| `--allow <cmd>` | Command allowlist (repeatable/CSV; switches agent to allowlist mode) | None |
| `--deny <cmd>` | Command denylist (repeatable/CSV; overrides `--allow`) | None |
| `--allow-cwd <dir>` | Allowed working directory roots (repeatable/CSV) | None (locked to workspace with `--workspace-only`) |
| `--no-shell` | Unconditionally disallow `--shell` | Off (disabled in allowlist mode) |
| `--allow-env <key>` | Allowed controller-supplied environment variable names (repeatable/CSV) | None |
| `--allow-cleartext-fallback` | Permit user-only `0600` secret file on headless Unix without a keyring | Config (on in archives) |

---

## Frequently Used Commands

### Pairing, Inventory & Disconnect

| Command | Common Options | Notes |
| --- | --- | --- |
| `dotrack mirror join [<token>]` | `--as <alias>`, `--tag <tag>`, `--label <name>`, `--no-default`, `--no-e2ee`, `--force-pair`, `--skip-probe`, `--timeout <sec>` (default `120`) | Pass `-` to read from stdin, or omit to read `DOTRACK_MIRROR_JOIN_TOKEN` |
| `dotrack mirror hosts` | `--tag <tag>`, `--probe`, `--timeout <sec>` (default `5`) | Alias `ls`; subcommands `rename <old> <new>`, `remove\|rm <target>` |
| `dotrack mirror use <selector>` | — | Set active profile's default target |
| `dotrack mirror ping [target]` | `-t/--target`, `-r/--relay`, `--timeout <sec>` (default `10`) | End-to-end RTT probe |
| `dotrack mirror status` | — | Local agent + controller runtime summary and `workspace` block (`path`, `source`, `exists`, `isDefault`, `restrictToWorkspace`) |
| `dotrack mirror workspace [show\|clean]` | `clean --dry-run` | Defaults to read-only `show` (path, source, free disk space, sandbox flag, overlap warnings, stale update dirs); `clean` removes only direct non-symlink `.dotrack-mirror-update-*` directories |
| `dotrack mirror disconnect` | `--stream <id>`, `--device <id> [--revoke]`, `--agent`, `--host <target> [--timeout 10]` | Mutually exclusive targeted disconnect actions |

### Execution & Background Jobs

| Command | Common Options | Notes |
| --- | --- | --- |
| `dotrack mirror exec [opts] -- <cmd...>` | `-t/--target`, `-r/--relay`, `--cwd <dir>`, `--timeout <sec>`, `--shell`, `--raw`, `--no-stdin`, `-e/--env K=V`, `--e2ee`/`--no-e2ee`, `--detach` | Alias `m x`; `--detach` disables E2EE and cannot be combined with `--e2ee` |
| `dotrack mirror jobs <subcmd>` | `list\|ls`, `status <jobId>`, `logs <jobId> [--tail-bytes <n>]`, `cancel <jobId>` | All support `-t/--target` and `-r/--relay` |
| `dotrack mirror alias <subcmd>` | `set <name> [opts] -- <cmd...>`, `list`, `show <name>`, `remove\|rm <name>`, `export-shims --dir <dir> [--force]` | Manage local command aliases |
| `dotrack mirror run <name> [-- <args...>]` | `-r/--relay`, `--cwd`, `--timeout` | Run a saved alias with extra arguments |

### File & Directory Transfer (`cp` / `push` / `pull`)

| Option | Description | Default |
| --- | --- | --- |
| `-t, --target <host>` / `-r, --relay <url>` | Target host or relay override (`cp` uses `<host>:<path>`) | Active default target & its relay |
| `-R, --recursive` | Recursively transfer directories (streaming PAX tar; uppercase `-R`) | Off |
| `-z, --compress` / `--compress-force` | Streaming Gzip compression (auto-skips pre-compressed single files unless forced) | Off |
| `--exclude <glob>` | Directory exclusion patterns (repeatable/CSV, max 64) | None |
| `--overwrite` | Allow overwriting existing destination files | Off |
| `--resume` / `--no-resume` | Single-file resume via `.part` checkpoint | On |
| `--e2ee` / `--no-e2ee` | End-to-end encryption (X25519 + AES-256-GCM) | Paired default (on) |
| `--chunk-size` / `--window-size` | Chunk (`64k–512k`, default `64k`) / window (`512k–4m`, default `512k`) | `64k` / `512k` |
| `--idle-timeout <sec>` | Idle transfer timeout in seconds | `60` |
| `--no-progress` / `--progress-json` | Silence progress or emit NDJSON progress to `stderr` | Text progress to `stderr` |

### Service, Identity & Helpers

| Command | Subcommands | Notes |
| --- | --- | --- |
| `dotrack mirror service` | `install [--workdir <dir>] [--workspace-only]`, `uninstall`, `start`, `stop`, `status`, `logs [--lines <n>]` | Manage user-level background agent service (writes `--workdir ~/.dotrack/workspace` by default) |
| `dotrack mirror trust` | `list [--include-revoked]`, `revoke <deviceId>` | Inspect or permanently revoke trusted controllers |
| `dotrack mirror device` | `init`, `show`, `rotate [--label <name>]` | Manage local Ed25519 device identity |
| `dotrack mirror shortcut` | `install [--dir <dir>]`, `uninstall`, `status` | Manage optional `dm` shortcut shim |
| `dotrack mirror update` | `--check`, `--local`, `-t/--target <host>`, `--all [--tag <tag>]`, `--dry-run`, `--concurrency <1-8>`, `-r/--relay <url>`, `--verify-timeout <1-600>`, `--version <ver\|latest>`, `--source <url\|github>`, `--archive <path> [--sha256 <hex>]`, `--no-restart`, `--allow-foreground-stop`, `--allow-insecure-http`, `--prune`, `--force` | Supports local decoupled self-update and remote single-host/fleet orchestration (`--local`/`-t`/`--all` mutually exclusive; `--tag` requires `--all`; `--dry-run`/`-r` are remote-only; `--check` conflicts with mutating flags and `--dry-run`; `--sha256` requires `--archive`; `--archive` conflicts with `--source`) |
| `dotrack mirror relay` | `download`, `path`, `start`, `status` | Self-hosted relay binary helper & health check |
| `dotrack mirror auth` | `set relay-api-token`, `show`, `clear relay-api-token` | Manage optional relay API Bearer token via secret store |

---

## Global Host Options & Exit Codes

### Global Options (Supported by Every `dotrack` Command)

| Option | Description |
| --- | --- |
| `--profile <name>` | Configuration profile name (default `default`) |
| `--output text\|json` (`--output-format`) | Switch output format (`json` emits a single JSON document on `stdout`) |
| `--verbose` | Emit detailed diagnostic logs to `stderr` |
| `--no-plugin` | Skip plugin loading (useful for diagnosing or uninstalling broken plugins) |
| `-h, --help` | Print built-in help for any command or subcommand |

### Common Exit Codes

| Exit Code | Meaning |
| --- | --- |
| `0–255` | Remote exit code passed through verbatim by `mirror exec` |
| `2` | Local CLI usage or validation error (e.g. missing `--`, unconfigured relay URL, conflicting flags) |
| `124` | Remote execution timed out |
| `127` | Remote executable not found |
| `130` | Local `Ctrl+C` cancellation |
| `255` | Transport, pairing/auth, policy, E2EE, or file transfer error (`stderr` prefixed with `[mirror:...]`) |

---

Back: [Install & Upgrade](install-and-upgrade.md) | [Mirror Home](README.md)
