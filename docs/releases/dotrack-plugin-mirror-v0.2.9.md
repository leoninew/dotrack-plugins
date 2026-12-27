English | [简体中文](https://github.com/leoninew/dotrack-plugins/blob/dotrack-plugin-mirror-v0.2.9/docs/releases/dotrack-plugin-mirror-v0.2.9.zh-CN.md)

# `dotrack-plugin-mirror` v0.2.9

Released on `2026-12-27` · Companion Dotrack Host `v0.0.4` (`HostApiVersion 0.2`, dual-target `net8.0` & `net10.0`).

## Highlights

### 1. Default Isolated Workspace & Optional Sandbox (`~/.dotrack/workspace`)
- **Dedicated default workspace**: `dotrack mirror up` and `dotrack mirror service install` now default to `~/.dotrack/workspace` (auto-created when using the default source, without locking the default path into `profile.json`), strictly following `cli` > `env` (`DOTRACK_MIRROR__WORKDIR`) > `profile` > `config` (`mirror:workDir`) > `default` precedence. Explicit non-default missing directories fail fast with exit code `2`.
- **Host directory overlap guardrails**: Automatically detects when the workspace equals, contains, or is contained within the Dotrack host `ConfigDirectory` or `DataDirectory` (including symlink aliases) and emits `[mirror:workspace_overlap]` warnings on `stderr` without polluting `stdout` JSON.
- **Optional strict workspace sandbox (`--workspace-only` / `mirror:restrictToWorkspace`)**: Disabled by default for backward compatibility. When enabled, constrains `AllowedCwds` and `AllowedTransferRoots` (and normalizes empty `DevicePolicies` lists to prevent silent bypass) inside the workspace before mutating profiles or installing services, rejecting out-of-workspace roots and symlink escapes with exit code `2`.
- **Remote `~` expansion & symlink escape defense**: Expands leading `~`, `~/`, and `~\` (without expanding `~otheruser`) on remote `EXEC_OPEN.Cwd` and `FILE_OPEN.RemotePath` before policy checks, with `ResolvePathWithSymlinks` enforcement on both execution CWDs and transfer roots.
- **Workspace inspection & cleanup CLI (`dotrack mirror workspace`)**: Added read-only `mirror workspace` / `mirror workspace show`, safe top-level staging cleanup `mirror workspace clean [--dry-run]`, `workspace` block in `mirror status` (preferring live `RuntimeState.WorkDir`), and `workspace` routing in `dm` / `dm.cmd` shortcuts.

### 2. Self-Update & Cross-Platform Service Hardening
- **Windows `MAX_PATH` & rollback verification**: Shortened bundle update staging directories (`s-<12hex>/x`), switched `windows-self-update.ps1` directory copies to `robocopy` with BOM-free UTF-8 `update-state.json`, and updated `RemoteUpdateOrchestrator` to inspect remote `update-state.json` after reconnect so rolled-back `--force` updates are never misreported as succeeded.
- **Detached Route B (`installed_plugin`) service restarts**: Replaced inline service restarts during Route B updates with detached platform restarts (`windows-service-restart.ps1` with graceful `mirror disconnect --agent` + PID wait + `schtasks /Run`, plus existing `macos-launchd-restart.sh` and `linux-systemd-restart.sh`), fixing remote `update_verify_timeout` on Windows standalone plugin hosts.
- **macOS `service install --no-start` fix**: Scoped `launchctl unload -w` to `StartImmediately` mode so `--no-start` updates the LaunchAgent `.plist` without unloading a running agent.

### 3. Legacy Compatibility Cleanup
- **Dropped `< 0.2.8` remote update scripts**: Removed `LegacyRemoteUpdateScriptBuilder` and 4 embedded `legacy-*` templates; remote updates now require targets running `dotrack-plugin-mirror 0.2.8+`, warning in `--check` mode and failing fast with `update_failed` otherwise.
- **Dropped `0.2.5` `defaults/config.json` `relayUrl` auto-migration**: Removed legacy `relayUrl` migration checks and `relayUrlMigrated` fields from inspector, self-updater, and update CLI outputs.
- **Streamlined command DI & CI stability**: Tightened workspace commands to require `MirrorWorkspaceResolver` via primary constructor, canonicalized macOS `/var` symlink assertions in workspace tests, and matched async audit records by `requestId` to remove CI ordering flakiness.

## Quick Upgrade

```bash
# Check for updates without modifying disk or restarting services
dotrack mirror update --check

# Upgrade the local host (Route 1 portable bundle or Route 2 standalone plugin)
dotrack mirror update --local

# Upgrade a paired remote host or all online hosts (requires remote host 0.2.8+)
dotrack mirror update -t prod
dotrack mirror update --all --concurrency 2
```

For full documentation, see the [Self-Update & Fleet Upgrade Guide](https://github.com/leoninew/dotrack-plugins/blob/dotrack-plugin-mirror-v0.2.9/docs/guides/mirror-update-guide.md) and [Installation & Upgrade Manual](https://github.com/leoninew/dotrack-plugins/blob/dotrack-plugin-mirror-v0.2.9/docs/usage/en/dotrack-plugin-mirror/install-and-upgrade.md).

## Release Assets

| Asset | Target / Purpose |
| --- | --- |
| `dotrack-plugin-mirror-0.2.9-win-x64.zip` | Windows x64 self-contained bundle (`dotrack` + `dotrack-plugin-mirror`) |
| `dotrack-plugin-mirror-0.2.9-win-arm64.zip` | Windows ARM64 self-contained bundle |
| `dotrack-plugin-mirror-0.2.9-linux-x64.tar.gz` | Linux x64 self-contained bundle |
| `dotrack-plugin-mirror-0.2.9-linux-arm64.tar.gz` | Linux ARM64 self-contained bundle |
| `dotrack-plugin-mirror-0.2.9-osx-arm64.tar.gz` | macOS Apple Silicon self-contained bundle |
| `dotrack-plugin-mirror-0.2.9-osx-x64.tar.gz` | macOS Intel self-contained bundle |
| `dotrack-plugin-mirror.0.2.9.nupkg` | NuGet plugin package (also published to NuGet.org) |
| `checksums.txt` | Unified SHA-256 checksums for all 7 release assets |

**Full Changelog**: https://github.com/leoninew/dotrack-plugins/compare/dotrack-plugin-mirror-v0.2.8...dotrack-plugin-mirror-v0.2.9
