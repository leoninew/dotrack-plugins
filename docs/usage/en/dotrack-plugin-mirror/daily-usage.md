English | [简体中文](../../zh-CN/dotrack-plugin-mirror/日常使用.md)

# Daily Usage

After completing the [Quick Start](quickstart.md), this guide covers everyday workflows: managing multiple hosts, shortcuts and aliases, remote commands and detached jobs, and streaming file/directory transfers.

---

## 1. Multi-Host Management Across Relays

On first run, each host generates a readable, unique device ID (`<hostname-slug>-<6hex>`, falling back to `host-<6hex>` for non-ASCII hostnames). The controller persists each paired host's alias, tags, pinned public key, and relay URL in `<DataDir>/mirror/paired-targets.json`, allowing **one controller to manage multiple agents across different relays seamlessly**.

### Inviting Additional Controllers & Managing Join Codes

When an agent is already online, you do not need to restart it:
- If running `dotrack mirror up` in the foreground, press `i`+Enter to issue a fresh token;
- If running in the background or from another terminal, **run `dotrack mirror up` again**—it detects and reuses the active tunnel (`alreadyRunning: true`) and prints only a new token.

```bash
# Reconnect an already-paired agent without issuing a new join token
dotrack mirror up --no-join-code

# Issue a multi-use token valid for 1 hour / 5 controllers (TTL: 30–3600s, uses: 1–20; auto-invalidated after 5 failed attempts)
dotrack mirror up --join-code-ttl 3600 --join-code-uses 5

# Inspect unexpired code metadata (no plaintext) or revoke all pending codes
dotrack mirror up --list-codes
dotrack mirror up --clear-codes
```

> `--list-codes`, `--clear-codes`, `-b/--background`, and `--events-json` are mutually exclusive.

### Working with Multiple Paired Hosts

```bash
# Pair an additional host without changing your current default target
dotrack mirror join <dmj1_...> --as staging --tag linux --no-default

# List paired hosts (* marks the default; alias: ls; --probe checks live reachability & RTT concurrently)
dotrack mirror hosts
dotrack mirror ls --probe --tag linux --output json

# Switch default target, rename an alias, ping, or target a specific host (auto-routes to its relay)
dotrack mirror use staging
dotrack mirror hosts rename win win-office
dotrack mirror ping -t win-office
dotrack mirror exec -t win-office -- whoami

# Unbind a host (when online, sends a signed self-revocation to the agent first; when offline, cleans local state and prints a follow-up revoke command)
dotrack mirror hosts remove staging
```

---

## 2. Shortcuts and Local Command Aliases

### Built-in Shorthands & the `dm` Shim

- Built-in shorthands: `dotrack mirror` → `dotrack m`, `dotrack mirror exec` → `dotrack m x`.
- Install the zero-dependency `dm` (`dm.cmd` on Windows) shim on your controller (defaults to `dotrack`'s directory; pass `--dir` for any directory already on `PATH`):

```bash
dotrack mirror shortcut install
dotrack mirror shortcut install --dir ~/.local/bin
dotrack mirror shortcut status
dotrack mirror shortcut uninstall
```

Once the shim directory is on `PATH`:

```bash
dm hostname                          # Equivalent to: dotrack mirror exec -- hostname
dm @win whoami                       # Equivalent to: dotrack mirror exec -t win -- whoami
dm hosts --probe                     # Known subcommands pass straight through
dm cp ./release.bin win:release.bin  # File transfers pass straight through
```

### Saving Frequent Remote Commands (`alias` / `run`)

Aliases are stored in `<DataDir>/mirror/aliases.json` (no secrets), bind default target/workdir/E2EE flags, and can be exported as standalone local executables:

```bash
# Define an alias (base remote command goes after --)
dotrack mirror alias set rgit -t build --cwd /workspace --e2ee -- git

# Run the alias with extra arguments (override -r / --cwd / --timeout per call)
dotrack mirror run rgit -- status --short
dotrack mirror run rgit -- log -n 5 --oneline

# List, inspect, remove, or export executable shims (add the directory to PATH to run `rgit status --short` directly)
dotrack mirror alias list
dotrack mirror alias show rgit
dotrack mirror alias remove rgit
dotrack mirror alias export-shims --dir ~/.local/bin/mirror-shims --force
```

---

## 3. Remote Execution and Detached Background Jobs

### Remote Execution (`exec`)

Always place the remote command and its arguments after `--` so remote flags (`-v`, `--help`, etc.) are not parsed locally. Commands run directly via `argv[]` (no shell interpretation) with E2EE enabled by default after `join`.

```bash
# Direct execution
dotrack mirror exec -- git status --short

# Use --shell for pipes, redirects, &&, or Windows cmd built-ins
dotrack mirror exec --shell -- "ls -la | head -n 20"
dotrack mirror exec -t win --shell -- "dir && ver"

# Specify target, working directory (~ expands to the agent user's home), env vars, and timeout
dotrack mirror exec -t build --cwd ~/app -e APP_ENV=prod -e PYTHONUTF8=1 --timeout 60 -- make test

# Lossless raw binary piping, or disable stdin forwarding in loops/scripts
cat input.bin | dotrack mirror exec --raw -- sha256sum
dotrack mirror exec --no-stdin -- hostname

# Structured JSON output (stdout emits exactly one JSON object)
dotrack mirror exec --output json -- uname -a
```

**Notes & Boundaries**:
- **No interactive PTY/TUI**: `vim`, `top`, and interactive password prompts are unsupported. Pull files with `mirror cp` to edit locally, or pass non-interactive flags (e.g. `top -b -n 1`).
- **Cross-OS text encoding**: Default and `--raw` modes forward bytes verbatim. If non-ASCII text looks garbled between Windows and Unix, enable UTF-8 on Windows (`chcp 65001`) and pass `-e PYTHONUTF8=1` or `-e LC_ALL=C.UTF-8` as needed. `--output json` always decodes captured streams as UTF-8.

### Detached Background Jobs (`--detach` & `jobs`)

For long builds, tests, or syncs, pass `--detach` to receive a `job_<16hex>` ID immediately. The job keeps running on the agent even if your controller disconnects (logs persist under `<DataDir>/mirror/jobs/<jobId>/`, Unix `0600`):

```bash
# 1. Start a detached job
dotrack mirror exec -t build --detach -- dotnet test -c Release

# 2. List, inspect status, read tail logs (default 64 KiB, max 256 KiB), or cancel
dotrack mirror jobs list -t build
dotrack mirror jobs status <jobId> -t build
dotrack mirror jobs logs <jobId> -t build --tail-bytes 65536
dotrack mirror jobs cancel <jobId> -t build
```

> **Encryption constraint**: Because `--detach` writes logs to agent disk for later retrieval, it automatically disables E2EE for that job and **cannot** be combined with `--e2ee` (exit code `2`). Agents started with `--require-e2ee` reject `--detach` requests. To fetch full logs beyond 256 KiB, use `mirror pull` on the job log file.

---

## 4. Streaming File & Directory Transfer (`cp` / `push` / `pull`)

Transfers multiplex over `/exec/v1` with zero disk buffering on the relay, **E2EE on by default**, **single-file resumable transfers**, and **overwrite protection** (existing destinations fail unless `--overwrite` is passed).

Relative remote paths resolve against the agent workspace (default `~/.dotrack/workspace` or `--workdir`). Remote paths expand `~`, `~/`, and `~\` to the agent user's home directory (`~otheruser` is not expanded) before normalization, symlink checks, and sandbox policy enforcement.

### `cp` (`scp`-style) and `push` / `pull`

- `cp` addresses remote paths as `<alias>:<remotePath>` (one side must be local, one remote; agent-to-agent direct copy is not supported) and recognizes Windows drive letters (e.g. `win:C:/data/release.bin`).
- `push` and `pull` operate against the default target (or `-t <target>`).

```bash
# Single-file upload and download
dotrack mirror cp ./release.bin win:release.bin
dotrack mirror cp ./release.bin win:C:/data/release.bin
dotrack mirror cp win:release.bin ./downloads/
dotrack mirror push ./release.bin /workspace/release.bin
dotrack mirror pull /workspace/release.bin ./downloads/

# Recursive directory transfer (uppercase -R; lowercase -r is --relay) with gzip, excludes, and overwrite
dotrack mirror cp -R -z --exclude .git --exclude "node_modules/**" --overwrite ./dist win:./dist
dotrack mirror pull -R -z /workspace/logs ./local-logs
```

### Resume, Compression, Tuning & Script Output

- **Resumable transfers**: Interrupted single-file transfers leave a hidden `.mirror-<sha256[..12]>.part` file beside the destination. Re-run the exact same command to resume; if the source file changed mid-transfer, `checksum_mismatch` prevents corruption (pass `--no-resume` to restart from byte 0).
- **Streaming compression (`-z`)**: Compresses before E2EE; SHA-256 always verifies uncompressed bytes. Already-compressed single files (`.zip`, `.gz`, `.nupkg`, `.mp4`, etc.) auto-skip compression to preserve resume (`--compress-force` overrides); compressed transfers always start from byte 0.
- **Directory safety**: `-R` streams built-in PAX tar archives (no full temporary tar file on disk), supports up to 64 `--exclude` globs, and blocks Tar Slip (`..`, absolute paths, symlinks/hardlinks).
- **High-bandwidth tuning & machine-readable progress**:

```bash
# Larger chunk (64k–512k, default 64k) and window (512k–4m, default 512k); idle timeout defaults to 60s
dotrack mirror push ./big.tar /workspace/big.tar --chunk-size 256k --window-size 2m --overwrite

# Single JSON result on stdout + NDJSON progress on stderr (or --no-progress)
dotrack mirror pull /workspace/release.bin ./release.bin --output json --progress-json
```

---

Previous: [Quick Start](quickstart.md) | Next: [Advanced, Security & Operations](advanced.md) | Full options: [Command Reference & Troubleshooting](reference-and-troubleshooting.md)
