English | [简体中文](../../zh-CN/dotrack-plugin-mirror/命令速查与排障.md)

# Command Reference & Troubleshooting

Quick lookup for all subcommands, option defaults, mutual-exclusion rules, exit codes, and symptom-based troubleshooting. For guided walkthroughs, see [Quick Start](quickstart.md), [Daily Usage](daily-usage.md), and [Advanced, Security & Operations](advanced.md).

---

## 1. Entry Points & Subcommand Catalog

The CLI entry point is always `dotrack`: `dotrack mirror` aliases to `dotrack m`, `dotrack mirror exec` aliases to `dotrack m x`, and the optional `dm` shim forwards commands after `dotrack mirror shortcut install`.

| Group | Subcommand | Purpose |
| --- | --- | --- |
| Agent Online | `up` | Bring host online (foreground default, `-b` background) and issue `dmj1_...` token |
| Pairing & Hosts | `join <token>` | Pair with an agent using `dmj1_...` token and Ed25519 fingerprint pinning |
| | `hosts` (alias `ls`) | List paired hosts (`--probe`, `rename`, `remove`/`rm`) |
| | `use <selector>` | Set default target host for the active profile |
| | `ping [target]` | End-to-end reachability and RTT check |
| | `status` | Show device ID, live agent state/sessions, workspace info, and host summary |
| | `disconnect` | Abort a stream, kick/revoke a controller, stop local agent, or unbind a host |
| | `workspace` | Inspect default workspace (`show`) or remove stale update dirs (`clean [--dry-run]`) |
| Exec & Jobs | `exec` (alias `x`) | Execute a remote command (place remote command & args after `--`) |
| | `jobs` | Manage `--detach` jobs: `list`/`ls`, `status`, `logs`, `cancel` |
| | `alias` / `run <name>` | Manage local remote-command aliases (`set`/`list`/`show`/`remove`/`export-shims`) and run them |
| File Transfer | `cp <src> <dst>` | `scp`-style transfer between local paths and `<alias>:<remotePath>` |
| | `push` / `pull` | Upload/download files or directories (`-R`) with the default or `-t` host |
| Ops & Security | `service` | Manage user-level background service: `install`, `uninstall`, `start`, `stop`, `status`, `logs` |
| | `trust` | Manage trusted controllers on the agent: `list [--include-revoked]`, `revoke <deviceId>` |
| | `device` | Manage local Ed25519 identity: `init`, `show`, `rotate` |
| | `shortcut` | Manage optional `dm` shim: `install`, `uninstall`, `status` |
| | `update` | Local or remote (`-t`/`--all`, remote `0.2.8+`) check, dry-run, and detached update |
| Relay & Discovery | `relay` | Self-hosted relay helper: `download`, `path`, `start`, `status` |
| | `auth` | Manage optional `relay-api-token`: `set`, `show`, `clear` |
| | `targets` / `capabilities` (`caps`) | Query online agents and declared capabilities on the relay (`--tag`) |

---

## 2. `mirror up` Full Option Reference

Runs in the foreground by default and issues a 15-minute single-use `dmj1_...` token (reuses an existing tunnel for the same `agentId` to issue a fresh token). Foreground hotkeys: `i` new token, `s` status, `q` quit. Mutually exclusive flags: `--list-codes`, `--clear-codes`, `-b/--background`, `--events-json`.

| Category | Flag | Description | Default |
| --- | --- | --- | --- |
| Run Mode | `-b, --background` | Install & start user-level background service (detached fallback on non-systemd Linux) | Off (foreground) |
| | `--events-json` | Stream NDJSON lifecycle events to `stderr` (foreground only) | Off |
| | `--dotrack-path <path>` | Override `dotrack` binary path written into service launchers | Auto-detected |
| Connection & Identity | `-r, --relay <url>` | Relay URL (persisted to active Profile) | Resolved via config precedence (required) |
| | `-a, --agent-id <id>` | Custom agent ID (2–64 chars) | Profile setting or local `deviceId` |
| | `--workdir <dir>` | Default workspace (`~` expanded; persisted when passed explicitly) | `~/.dotrack/workspace` |
| | `--workspace-only` | Restrict command cwd and file transfers to active workspace | Follows `mirror:restrictToWorkspace` (off) |
| | `--label` / `--tag` / `--expose` | Device display name / routing tags / declared tools (repeatable or comma-separated) | Hostname / None / None |
| | `--skip-probe` / `--timeout <sec>` | Skip `/healthz` pre-check / health probe timeout in seconds | Off / `15` |
| Join Codes | `--no-join-code` | Skip issuing a new join token on startup | Off |
| | `--join-code-ttl <sec>` / `--join-code-uses <n>` | Token TTL (`30–3600`) / max uses (`1–20`) | `900` / `1` |
| | `--list-codes` / `--clear-codes` | List unexpired code metadata (no plaintext) / invalidate all pending codes | Off |
| Security Policy | `--require-e2ee` | Require E2EE on all interactive commands and transfers (rejects `--detach`) | Off |
| | `--policy-file <path>` | Load JSON execution and file transfer policy | None |
| | `--allow` / `--deny <cmd>` | Command allowlist (enables strict allowlist mode) / denylist (overrides allow) | None |
| | `--allow-cwd <dir>` / `--no-shell` | Allowed working directory roots / block `--shell` | None / auto-blocked in allowlist mode |
| | `--allow-env <key>` | Allowed environment variable names in allowlist mode | None |
| | `--allow-cleartext-fallback` | Allow `0600` secret file fallback on headless Unix | Follows config (enabled in portable bundle) |

---

## 3. High-Frequency Commands & Shared Transfer Options

### Pairing, Execution & Operations

| Command | Key Options & Rules |
| --- | --- |
| `mirror join [<token>]` | `--as <alias>`, `--tag`, `--label`, `--no-default`, `--no-e2ee`, `--force-pair`, `--skip-probe`, `--timeout <sec>` (default `120`); `-` reads stdin, omitted falls back to `DOTRACK_MIRROR_JOIN_TOKEN` |
| `mirror exec [opts] -- <cmd...>` | `-t/--target`, `-r/--relay`, `--cwd`, `--timeout` (defaults to agent cap `3600s`), `--shell`, `--raw`, `--no-stdin`, `-e K=V`, `--e2ee`/`--no-e2ee`, `--detach` (`--detach` and `--e2ee` are mutually exclusive) |
| `mirror jobs <subcmd>` | `list\|ls`, `status <id>`, `logs <id> [--tail-bytes <n>]` (default `65536`, max `262144`), `cancel <id>`; all accept `-t` / `-r` |
| `mirror disconnect` | `--stream <id>`, `--device <id> [--revoke]`, `--agent`, `--host <target> [--timeout 10]` (4 modes mutually exclusive; `--revoke` requires `--device`) |
| `mirror update` | `--check`, `--local` (default when `-t`/`--all` omitted), `-t <host>`, `--all [--tag <tag>]`, `--dry-run`, `--concurrency <1-8>` (default `2`), `--verify-timeout <1-600>` (default `45`), `-r <url>`, `--version <ver\|latest>`, `--source <url\|github>`, `--archive <path> [--sha256 <hex>]`, `--no-restart`, `--allow-foreground-stop`, `--allow-insecure-http`, `--prune`, `--force` |

> `mirror update` mutual exclusions (exit code `2`): `--local`/`-t`/`--all` are mutually exclusive; `--tag` requires `--all`; `--dry-run` and `-r` are remote-only; `--check` conflicts with mutating flags and `--dry-run`; `--sha256` requires `--archive`; `--archive` conflicts with `--source`.

### Shared File Transfer Options (`cp` / `push` / `pull`)

| Option | Description | Default |
| --- | --- | --- |
| `-t, --target` / `-r, --relay` | Target host or relay override (`cp` encodes target in `<alias>:<path>`) | Default target & relay |
| `-R, --recursive` | Recursive directory transfer (uppercase `-R`) | Off |
| `-z, --compress` / `--compress-force` | Streaming gzip (auto-skips compressed single files / force gzip) | Off |
| `--exclude <glob>` | Exclude globs for `-R` (repeatable or comma-separated, max 64) | None |
| `--overwrite` | Allow overwriting existing destination files | Off (refuses overwrite) |
| `--resume` / `--no-resume` | Single-file resume via `.part` temp file | Enabled |
| `--e2ee` / `--no-e2ee` | End-to-end encryption toggle | Follows pairing default (on) |
| `--chunk-size` / `--window-size` / `--idle-timeout` | Chunk (`64k–512k`) / window (`512k–4m`) / idle timeout (sec) | `64k` / `512k` / `60` |
| `--no-progress` / `--progress-json` | Disable progress / emit NDJSON progress to `stderr` | Text progress on `stderr` |

### Global Host Flags & Exit Codes

- **Global host flags**: `--profile <name>` (default `default`), `--output text|json` (`stdout` emits one JSON object in `json` mode), `--verbose`, `--no-plugin`, `-h/--help`.

| Exit Code | Meaning | Notes |
| --- | --- | --- |
| `0–255` | Remote exit code | Passed through verbatim from `mirror exec` |
| `2` | Local usage / argument error | Missing `--`, missing relay URL, conflicting flags, invalid value/path |
| `124` | Remote execution timeout | Agent terminates the entire process tree (`timedOut: true`) |
| `127` | Remote executable not found | Target command missing on agent |
| `130` | Local `Ctrl+C` interrupt | Sends `SIGINT` for `exec`; keeps `.part` for resumable `push`/`pull` |
| `255` | Transport, auth, policy, E2EE, transfer, or job error | `stderr` carries `[mirror:<errorCode>]`; `--output json` sets `transportOk: false` |

---

## 4. Troubleshooting

### Install, Upgrade & Startup

| Symptom / Error | Cause & Fix |
| --- | --- |
| `Relay URL is required` | No public relay is built in. Run `dotrack config set mirror:relayUrl https://relay.example.com --base` or pass `-r <url>` on first `mirror up`. |
| `exec format error` on macOS | Wrong OS/architecture archive. Check `uname -m`: `arm64` → `osx-arm64`, `x86_64` → `osx-x64`. |
| macOS Gatekeeper warning / blocked binary | Browser quarantine attribute. Run `xattr -dr com.apple.quarantine .` inside the extracted folder. |
| Windows file lock during manual archive overwrite | `dotrack.exe` is still running. Run `./dotrack.exe mirror service stop` and `./dotrack.exe mirror disconnect --agent`, extract, then `service start` (or use `dotrack mirror update`). |
| `Unrecognized command or argument 'up'` | Stale `dotrack` on `PATH` or legacy `dotrack-mirror-plugin` package. Check `dotrack plugin list`, run `dotrack plugin uninstall dotrack-mirror-plugin`, or remove an older user-installed plugin shadowing `[bundled]`. |
| `[mirror:secret_store_error]` (headless Linux) | No desktop keyring available. Use the Mirror portable archive (enabled by default) or run `dotrack config set mirror:allowCleartextSecretFallback true --base`. |
| `[mirror:service_install_failed]` / `service_start_failed` | Inspect the log path in the error or run `dotrack mirror service logs`; use foreground `dotrack mirror up` as a quick fallback. |
| `[mirror:workspace_overlap]` (warning) | Workspace overlaps host config/data directory (same, parent, or child); choose a separate `--workdir` (recommended default: `~/.dotrack/workspace`). |
| `[mirror:foreground_agent_running]` | `mirror update` detected an unmanaged foreground `mirror up` process; pass `--allow-foreground-stop` if safe to stop, or stop it manually first. |
| `[mirror:linked_plugin_blocked]` | Active `[linked]` local dev plugin detected; `mirror update` refuses to overwrite it (use local builds or `dotrack plugin unlink` first). |

### Connectivity, Pairing & Auth

| Symptom / Error | Cause & Fix |
| --- | --- |
| `[mirror:relay_unreachable]` | 1) Verify the relay URL printed in the error (if switching relays, run `mirror up -r <new-url>` and `dotrack config set mirror:relayUrl <new-url> --base`); 2) Test `curl -i <relay-url>/healthz` and check outbound port 443 / `HTTPS_PROXY`. See [Self-Hosted Go Relay Guide](relay.md) for proxy setup. |
| `[mirror:join_code_invalid]` / `[mirror:pairing_expired]` | Tokens expire after 15 min, allow 1 use, lock after 5 bad tries, and require clock skew <= 5 min. Sync clocks and issue a fresh token with `mirror up` (or `i` in foreground). |
| `[mirror:agent_identity_mismatch]` / `[mirror:e2ee_handshake_failed]` | Agent rotated keys or wiped its data dir. Verify the fingerprint via `mirror device show` on the agent, issue a new token with `mirror up`, and re-bind with `mirror join <token> --as <alias> --force-pair`. |
| `[mirror:device_not_trusted]` / `[mirror:device_revoked]` | Controller is unpaired or revoked. Run `mirror hosts remove <alias>` on controller, `mirror up` on agent, then `mirror join <token> --as <alias> --force-pair`. |
| `[mirror:auth_failed]` | Explicit `-a <agentId>` is already registered to a different key on the relay. Omit `-a` to use the unique local `deviceId`, or run `dotrack-plugin-mirror-relay agent rotate` on the relay. |

### Remote Execution & Transfers

| Symptom / Error | Cause & Fix |
| --- | --- |
| `vim`, `top`, or password prompt hangs | Interactive PTY/TUI is unsupported. Pull files with `mirror cp` to edit locally, or pass non-interactive flags (`top -b -n 1`). |
| `--e2ee` conflicts with `--detach` | Detached jobs store logs on agent disk and cannot combine with `--e2ee`; agents with `--require-e2ee` reject `--detach`. |
| `[mirror:file_exists]` | Destination already exists; pass `--overwrite` if safe to replace. |
| `[mirror:is_directory]` | Source is a directory; add uppercase **`-R`** (lowercase `-r` is `--relay`). |
| `[mirror:path_denied]` / `[mirror:policy_denied]` | Blocked by `allowedTransferRoots`, `--allow-cwd`, `--workspace-only`, or command allowlist. Check `policyReason` in the agent's `mirror/audit.jsonl`. |
| `[mirror:checksum_mismatch]` | Source file changed during a resumed transfer; re-run with `--no-resume`. |

---

Previous: [Advanced, Security & Operations](advanced.md) | [Self-Hosted Relay](relay.md) | [Quick Start](quickstart.md)
