English | [简体中文](https://github.com/leoninew/dotrack-plugins/blob/dotrack-plugin-mirror-v0.2.8/docs/releases/dotrack-plugin-mirror-v0.2.8.zh-CN.md)

# `dotrack-plugin-mirror` v0.2.8

Released on `2026-12-26` · Companion Dotrack Host `v0.0.4` (`HostApiVersion 0.2`, dual-target `net8.0` & `net10.0`).

## Highlights

### 1. Local Self-Update (`dotrack mirror update`)
- **Automatic install-layout detection**: Distinguishes Route 1 self-contained portable bundles (`bundled_fixed` and Unix `bundled_versioned_symlink`) from Route 2 standalone plugin installs (`installed_plugin`), blocks `[linked]` local development installs, warns on `[enabled]`/`[disabled]` shadowing, and migrates bundle-only `defaults/config.json` `mirror:relayUrl` values to user base configuration before replacing files.
- **End-to-end verification & safe extraction**: Enforces constant-time SHA-256 verification against `checksums.txt` (or explicit `--sha256` for offline `--archive` `.zip`/`.tar.gz`/`.nupkg`), rejects Zip/Tar Slip and symlink/hardlink entries, and runs an isolated `DOTRACK_HOME` precheck (`--version` + `plugin list`) before stopping any running service.
- **Cross-platform detached swap & rollback**:
  - **Windows**: Headless scheduled task (`conhost.exe --headless`) supporting both Windows PowerShell 5.1 (`powershell.exe`) and PowerShell 7.x (`pwsh.exe`), exclusive file-lock polling, full backup/rollback, and verified service restart (`$LASTEXITCODE` checked).
  - **macOS**: Side-by-side versioned directories (`--prune` optional cleanup), `xattr -dr com.apple.quarantine`, atomic symlink switch, `plutil -lint` LaunchAgent validation with rollback, and detached `launchctl` restart.
  - **Linux**: Atomic replacement, `systemd --user` unit sync + `daemon-reload` + detached restart (with fallback for `detached` background agents), and automatic rollback on failure.
- **Flexible update sources**: Filters multi-plugin GitHub Releases by `dotrack-plugin-mirror-v*` (with 403/429 redirect fallback) and supports custom HTTPS update mirrors via `--source`, `mirror:updateBaseUrl`, or `DOTRACK_MIRROR__UPDATEBASEURL` across tag-prefixed (`dotrack-plugin-mirror-v<ver>/`), bare-version (`<ver>/`), and flat layouts.

### 2. Remote Single-Host & Fleet Batch Updates (`-t` / `--all`)
- **Single-host and fleet orchestration**: Upgrade one host (`-t <host>`) or an entire paired fleet (`--all [--tag <tag>]`, configurable `--concurrency 1–8`, `--dry-run`, `--verify-timeout`) over the existing Mirror relay tunnel, reusing Ed25519 pinning and default E2EE (with automatic `e2ee_required` retry).
- **Direct pull with automatic controller-push fallback**: Targets pull directly when reachable, and seamlessly fall back to controller-side staging (`SkipPrecheck` for cross-RID) + `mirror push` (`.dotrack-mirror-update-<id>/`) for isolated networks, offline `--archive` bundles, or legacy `< 0.2.8` agents.
- **Backward compatibility for `< 0.2.8` remote agents**: Supports both portable bundles (with POSIX symlink `realpath` resolution and Windows non-PATH fallback) and Route 2 `installed_plugin` nodes (plugin-only `plugin upgrade`/`install` + detached restart, never overwriting standalone host tools).
- **Closed-loop health verification**: Polls tunnel `generation` increment, inspects remote `update-state.json` for rollback detection, verifies `--version` / `plugin list` / `doctor --skip-network` / `service status`, and cleans up temporary staging directories.

### 3. CLI Usability, Embedded Templates & Stability Fixes
- **`mirror up` improvements**: Displays the active plugin version in foreground, background, reuse, and JSON (`version`) outputs, and removes the duplicate `Join Token :` text line (keeping the ready-to-run `dotrack mirror join ...` command).
- **Accurate `AgentVersion` & `dm` shortcut**: Reports the actual plugin assembly version to the relay and adds `update` to `dm` / `dm.cmd` shortcuts.
- **Embedded script & config templates**: Moved all 18 update scripts, Task Scheduler XMLs, systemd/launchd definitions, and shortcut/alias shims into `<EmbeddedResource>` templates inside `Dotrack.Plugin.Mirror.dll`, rendered via a zero-dependency single-pass `EmbeddedTemplateRenderer` with strict CRLF/LF normalization.
- **Cross-platform & concurrency fixes**:
  - Fixed Windows backslash path parsing when rendering Windows service launchers on Unix hosts.
  - Serialized control-frame-only draining on `mirror exec` cancellation grace expiry so `EXEC_SIGNAL(SIGINT)` is never dropped or overtaken by `STREAM_RESET` under high load.

## Quick Upgrade

```bash
# Check for updates without modifying disk or restarting services
dotrack mirror update --check

# Upgrade the local host (Route 1 portable bundle or Route 2 standalone plugin)
dotrack mirror update --local

# Upgrade a paired remote host or all online hosts
dotrack mirror update -t prod
dotrack mirror update --all --concurrency 2
```

For full documentation, see the [Self-Update & Fleet Upgrade Guide](https://github.com/leoninew/dotrack-plugins/blob/dotrack-plugin-mirror-v0.2.8/docs/guides/mirror-update-guide.md) and [Installation & Upgrade Manual](https://github.com/leoninew/dotrack-plugins/blob/dotrack-plugin-mirror-v0.2.8/docs/usage/en/dotrack-plugin-mirror/install-and-upgrade.md).

## Release Assets

| Asset | Target / Purpose |
| --- | --- |
| `dotrack-plugin-mirror-0.2.8-win-x64.zip` | Windows x64 self-contained bundle (`dotrack` + `dotrack-plugin-mirror`) |
| `dotrack-plugin-mirror-0.2.8-win-arm64.zip` | Windows ARM64 self-contained bundle |
| `dotrack-plugin-mirror-0.2.8-linux-x64.tar.gz` | Linux x64 self-contained bundle |
| `dotrack-plugin-mirror-0.2.8-linux-arm64.tar.gz` | Linux ARM64 self-contained bundle |
| `dotrack-plugin-mirror-0.2.8-osx-arm64.tar.gz` | macOS Apple Silicon self-contained bundle |
| `dotrack-plugin-mirror-0.2.8-osx-x64.tar.gz` | macOS Intel self-contained bundle |
| `dotrack-plugin-mirror.0.2.8.nupkg` | NuGet plugin package (also published to NuGet.org) |
| `checksums.txt` | Unified SHA-256 checksums for all 7 release assets |

**Full Changelog**: https://github.com/leoninew/dotrack-plugins/compare/dotrack-plugin-mirror-v0.2.7...dotrack-plugin-mirror-v0.2.8
