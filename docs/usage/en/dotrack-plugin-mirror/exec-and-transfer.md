English | [简体中文](../../zh-CN/dotrack-plugin-mirror/命令执行与文件传输.md)

# Remote Execution & File Transfer

Once paired, this guide covers daily workflows: running remote commands, launching detached background jobs, streaming files and directories, and saving reusable command aliases.

## Remote Command Execution (`exec`)

Place the remote command and all of its arguments after `--` so remote flags like `-v` or `--help` are never consumed by the local CLI:

```bash
dotrack mirror exec -- hostname
dotrack mirror exec -- git status --short
dotrack mirror exec -- python3 -c "print('hello')"
```

### Pipes, Redirections, and Shell Built-ins

By default, commands execute directly via `argv[]` with no remote shell interpretation. To use pipes `|`, redirections `>`, `&&`, or shell built-ins like Windows `dir` / `ver`, pass `--shell` and quote the command string:

```bash
# Linux / macOS
dotrack mirror exec --shell -- "ls -la | head -n 20"

# Windows
dotrack mirror exec -t win --shell -- "dir && ver"
```

### Target Host, Working Directory, Environment Variables, and Timeout

```bash
dotrack mirror exec -t build --cwd /workspace -e APP_ENV=prod -e PYTHONUTF8=1 --timeout 60 -- make test
```

### Common Execution Patterns

```bash
# Lossless binary stdin/stdout piping
cat input.bin | dotrack mirror exec --raw -- sha256sum

# Disable stdin forwarding (helpful inside loops or scripts)
dotrack mirror exec --no-stdin -- hostname

# Structured JSON output on stdout for automation
dotrack mirror exec --output json -- hostname
```

### Common Options

| Option | Description | Default |
| --- | --- | --- |
| `-t, --target <alias\|ID>` | Target host for this run | Active default host |
| `--cwd <path>` | Remote working directory (expands `~`/`~/`/`~\` on the agent, never `~otheruser`; checked after expansion against policy and symlink escapes) | Agent workspace (default `~/.dotrack/workspace`) |
| `-e, --env KEY=VALUE` | Inject environment variable into remote process (repeatable) | None |
| `--shell` | Execute via remote shell (`cmd.exe` on Windows, `/bin/sh` on Unix) | Off |
| `--timeout <sec>` | Execution timeout; kills remote process tree on expiry | Agent default |
| `--raw` | Pass raw binary stdin/stdout without text/newline transformation | Off |
| `--no-stdin` | Do not forward local stdin | Off |
| `--e2ee` / `--no-e2ee` | Explicitly enable or disable E2EE for this run | Paired default (on) |
| `--detach` | Launch as a detached background job and return job ID immediately | Off |

> **Tips**
> - **Interactive PTY/TUI apps are not supported**: Tools like `vim`, `top`, or interactive password prompts are unsupported. Pull files with `mirror cp` to edit locally, or pass non-interactive flags (e.g. `top -b -n 1`).
> - **Cross-OS UTF-8 output**: When invoking commands between Windows and Linux/macOS with non-ASCII output, prefer explicit UTF-8 (e.g. `-e PYTHONUTF8=1` or `-e LC_ALL=C.UTF-8`).

## Detached Background Jobs (`--detach` & `jobs`)

For long-running builds, tests, or sync scripts, add `--detach` to get a job ID immediately—the remote job keeps running even if your controller disconnects:

```bash
# 1. Submit a background job (returns e.g. job_a1b2c3d4e5f60708)
dotrack mirror exec -t build --detach -- dotnet test -c Release

# 2. List jobs on the host (alias: ls)
dotrack mirror jobs list -t build

# 3. Inspect a job's status
dotrack mirror jobs status <jobId> -t build

# 4. Tail job logs (default 64 KiB, max 256 KiB)
dotrack mirror jobs logs <jobId> -t build
dotrack mirror jobs logs <jobId> -t build --tail-bytes 65536

# 5. Cancel a running job
dotrack mirror jobs cancel <jobId> -t build
```

> Detached jobs persist output locally on the agent under `<DataDir>/mirror/jobs/<jobId>/` so `jobs logs` can retrieve it later (for full logs beyond 256 KiB, use `mirror pull`). Therefore `--detach` automatically disables E2EE for that job and cannot be combined with `--e2ee`; agents started with `--require-e2ee` reject `--detach` requests.

## File & Directory Transfer (`cp` / `push` / `pull`)

Transfers support chunked sliding-window streaming, automatic single-file resume, end-to-end encryption by default, and overwrite protection by default.

Relative remote paths resolve against the agent's workspace (default `~/.dotrack/workspace`, or `--workdir`). Remote paths also expand `~`, `~/`, and `~\` against the agent user's home directory (never `~otheruser`) **before** canonicalization, symlink resolution, and `allowedTransferRoots` / `--workspace-only` enforcement.

### Using `cp` (`scp`-Style Syntax)

Specify remote paths as `<alias>:<remote-path>` (one side local, one side remote; remote-to-remote is not supported). Windows drive letters work right after the alias colon, e.g. `win:C:/data/release.bin`:

```bash
# Upload a single file to host 'win'
dotrack mirror cp ./release.bin win:release.bin
dotrack mirror cp ./release.bin win:C:/data/release.bin

# Download a single file into a local directory
dotrack mirror cp win:release.bin ./downloads/

# Recursively upload a directory with streaming gzip, exclusions, and overwrite enabled
dotrack mirror cp -R -z --exclude .git --exclude "node_modules/**" --overwrite ./dist win:./dist

# Recursively download a remote directory
dotrack mirror cp -R -z win:/workspace/logs ./local-logs
```

### Using `push` / `pull` (Targeting the Default Host)

Skip the `<host>:` prefix when transferring to/from your active default host (or pass `-t` to target another host):

```bash
# Single file upload / download
dotrack mirror push ./release.bin /workspace/release.bin
dotrack mirror pull /workspace/release.bin ./downloads/

# Recursive directory upload / download
dotrack mirror push -R -z --exclude .git ./dist /workspace/dist
dotrack mirror pull -R -z /workspace/logs ./local-logs
```

### Overwrite, Resume, Compression & Tuning

- **Overwrite protection**: `cp`, `push`, and `pull` (including `-R`) refuse to overwrite existing destination files unless `--overwrite` is passed.
- **Automatic resume**: Interrupted single-file transfers leave a `.part` temp file alongside the destination; re-run the same command after reconnecting to resume from the checkpoint, or pass `--no-resume` to restart from byte 0.

```bash
# Allow overwrite or restart from byte 0
dotrack mirror push ./release.bin /workspace/release.bin --overwrite
dotrack mirror push ./release.bin /workspace/release.bin --no-resume

# Tune chunk (64k–512k) and window (512k–4m) on fast links
dotrack mirror push ./big.tar /workspace/big.tar --chunk-size 256k --window-size 2m

# Automation: single JSON object on stdout, NDJSON progress on stderr (or --no-progress)
dotrack mirror pull /workspace/release.bin ./release.bin --output json --progress-json
```

> **Watch out for these details**
> - Directory recursion requires **uppercase `-R`** (lowercase `-r` is `--relay`).
> - On single files with `-z`, already-compressed formats (`.zip`, `.gz`, `.nupkg`, `.mp4`, etc.) automatically skip compression to preserve resume; pass `--compress-force` to override.
> - Compressed transfers always stream from byte 0 and verify SHA-256 against the uncompressed original file.

## Reusable Command Aliases (`alias` / `run`)

Save frequent remote commands locally so you do not have to repeat host and directory flags:

```bash
# Define an alias (base command after --)
dotrack mirror alias set rgit -t build --cwd /workspace -- git

# Run the alias with extra arguments
dotrack mirror run rgit -- status --short
dotrack mirror run rgit -- log -n 5 --oneline

# Manage aliases
dotrack mirror alias list
dotrack mirror alias show rgit
dotrack mirror alias remove rgit
```

Export all aliases as local executable shims and add the directory to `PATH` to invoke them directly (e.g. `rgit status --short`):

```bash
dotrack mirror alias export-shims --dir ~/.local/bin/mirror-shims --force
```

---

Previous: [Connect & Multi-Host](connect-and-hosts.md) | Next: [Background & Security](background-and-security.md) | [Mirror Home](README.md)
