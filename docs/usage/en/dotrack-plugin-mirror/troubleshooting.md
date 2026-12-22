English | [简体中文](../../zh-CN/dotrack-plugin-mirror/常见问题.md)

# Troubleshooting

Common issues organized by symptom and error code for quick resolution.

## Installation & Startup

### `mirror up` fails with `Relay URL is required`

`dotrack-plugin-mirror` does not bundle a hardcoded public relay. Prepare your self-hosted relay URL (see [Self-Hosted Go Relay Guide](../../../../relays/dotrack-plugin-mirror-relay/README.md)) and configure it once:

```bash
# Recommended: save globally across all profiles
dotrack config set mirror:relayUrl https://relay.example.com --base

# Or pass -r on first `mirror up` (auto-saved to active profile)
dotrack mirror up -r https://relay.example.com
```

### macOS `./dotrack` prints `exec format error`

The downloaded archive does not match your OS or CPU architecture (for example, Linux archive on macOS or Intel build on Apple Silicon).

Check `uname -m`:
- `arm64` → download `osx-arm64`
- `x86_64` → download `osx-x64`

See [Install & Upgrade](install-and-upgrade.md).

### macOS blocks `./dotrack` ("cannot be opened")

Browser-downloaded archives carry macOS Gatekeeper quarantine attributes. Clear them inside the extracted folder:

```bash
xattr -dr com.apple.quarantine .
```

### Windows reports file-in-use errors while extracting an upgrade

An existing `dotrack.exe` background service or foreground `mirror up` process is still running. Stop it before overwriting, then restart if needed:

```bash
./dotrack.exe mirror service stop
./dotrack.exe mirror disconnect --agent
# After extracting the new archive over the folder:
./dotrack.exe mirror service start
```

### `Unrecognized command or argument 'up'` or plugin conflict

An older version of `dotrack-plugin-mirror`, the legacy package ID `dotrack-mirror-plugin`, or an older `dotrack` binary earlier on `PATH` may be taking precedence.

1. Run `./dotrack.exe plugin list` (Windows) or `./dotrack plugin list` (macOS/Linux) from the extracted directory to inspect loaded plugins.
2. Remove the legacy package ID if present:
   ```bash
   dotrack plugin uninstall dotrack-mirror-plugin
   ```
3. If an older user-installed `dotrack-plugin-mirror` shadows a newer `[bundled]` copy, run `dotrack plugin uninstall dotrack-plugin-mirror` or `dotrack plugin upgrade dotrack-plugin-mirror`.

## Connectivity, Pairing & Privacy

### Can the relay server read my commands or file contents?

No. After pairing, Mirror enables MITM-resistant end-to-end encryption (X25519 + AES-256-GCM + Ed25519 handshake transcript signature) by default. Commands, outputs, and file bytes are encrypted between your two endpoints; the relay forwards opaque ciphertext and never stores your files or device private keys.

### Cannot reach relay (`[mirror:relay_unreachable]`)

1. Check the exact relay URL printed in the error message. If an old URL is cached in your profile or Dotrack config, update it:
   ```bash
   # Pass the new URL once to update the active Mirror profile
   dotrack mirror up -r https://relay.example.com

   # Also update global Dotrack config
   dotrack config set mirror:relayUrl https://relay.example.com --base
   ```
2. Verify HTTPS reachability to `/healthz` (expect `200 OK`):
   ```bash
   curl -i https://relay.example.com/healthz
   ```
3. If your network restricts outbound port 443 or requires a proxy, configure `HTTPS_PROXY` or verify firewall rules.

### Invalid or expired join token (`[mirror:join_code_invalid]` / `[mirror:pairing_expired]`)

Join tokens expire after 15 minutes by default, allow 1 use, and burn after 5 wrong attempts. Clock skew greater than 5 minutes between hosts also fails validation.

Fix: Verify system clocks on both hosts, run `dotrack mirror up` again on the agent (or press `i` + Enter in a foreground session), and run `dotrack mirror join` with the fresh token.

### Fingerprint mismatch or E2EE handshake failure (`[mirror:agent_identity_mismatch]` / `[mirror:e2ee_handshake_failed]`)

Usually caused by key rotation, wiping the agent's data directory, or stale pinned keys on the controller.

Verify the agent's fingerprint out-of-band with `dotrack mirror device show`, issue a new token with `dotrack mirror up`, and re-pair on the controller using `--force-pair`:

```bash
dotrack mirror join <new-token> --as <alias> --force-pair
```

### Untrusted or revoked device (`[mirror:device_not_trusted]` / `[mirror:device_revoked]`)

The controller is either unpaired or was revoked from one side.

1. On controller: `dotrack mirror hosts remove <alias>`
2. On agent: `dotrack mirror up`
3. On controller: `dotrack mirror join <new-token> --as <alias> --force-pair`

### Authentication failed (`[mirror:auth_failed]`)

An explicit `-a <agentId>` is already registered under another key on the relay, or the agent rotated its key without updating relay registration.

Fix: Omit `-a` (to use the unique device ID automatically), choose a distinct agent ID, or rotate the agent's key in the relay via `dotrack-plugin-mirror-relay agent rotate`.

## Execution & File Transfer

### Why do `vim`, `top`, or password prompts hang?

Interactive PTY/TUI programs are not currently supported. Use `mirror cp` to edit files locally, or use non-interactive flags (e.g. `top -b -n 1`, stdin pipes, or environment variables).

### Why can't `--detach` and `--e2ee` be combined?

Detached jobs write output to local files on the agent for later retrieval via `mirror jobs logs`, so `--detach` disables E2EE for that execution. Passing both `--detach` and `--e2ee` fails locally; agents started with `--require-e2ee` reject `--detach`.

### Common File Transfer Errors

| Error Code | Cause | Fix |
| --- | --- | --- |
| `[mirror:file_exists]` | Destination file already exists | Pass `--overwrite` if safe to replace |
| `[mirror:is_directory]` | Source is a directory without recursive flag | Pass uppercase `-R` (`-r` is `--relay`) |
| `[mirror:path_denied]` | Path falls outside allowed policy roots | Check `allowedTransferRoots` (falls back to `--allow-cwd`) |
| `[mirror:checksum_mismatch]` | Source file changed during resume | Pass `--no-resume` to restart from byte 0 |
| `[mirror:policy_denied]` | Blocked by agent allowlist/denylist/shell policy | Check `--allow` / `--deny` / `--no-shell` and inspect agent `mirror/audit.jsonl` |

## Background Service & Secret Storage

### Service install/start failed (`[mirror:service_install_failed]` / `[mirror:service_start_failed]`)

Inspect the log path printed in the error or run `dotrack mirror service logs`. For temporary sessions, run in the default foreground mode (`dotrack mirror up`).

### Headless Linux secret store unavailable (`[mirror:secret_store_error]`)

Occurs with Route 2 (`dotrack plugin install`) on headless Linux servers/containers without a desktop keyring.

Two fixes:
- Use the Route 1 self-contained archive (enables user-only `0600` secret file fallback by default), or
- Enable the `0600` fallback globally once:
  ```bash
  dotrack config set mirror:allowCleartextSecretFallback true --base
  ```

## Exit Code Quick Reference

| Exit Code | Meaning |
| --- | --- |
| `0–255` | Remote exit code returned by `mirror exec` |
| `2` | Local CLI usage or validation error (missing `--`, unconfigured relay URL, conflicting options) |
| `124` | Remote execution timeout |
| `127` | Remote executable not found |
| `130` | Local `Ctrl+C` interruption |
| `255` | Transport, auth, policy, E2EE, or file transfer failure |

> To distinguish a remote exit code `2`/`255` from a local Mirror error, check whether `stderr` carries a `[mirror:...]` prefix, or inspect `transportOk` under `--output json`.

---

Previous: [Background & Security](background-and-security.md) | [Mirror Home](README.md)
