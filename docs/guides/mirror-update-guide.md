English | [简体中文](mirror-update-guide.zh-CN.md)

# Dotrack Mirror Self-Update Principles & `mirror update` Design Guide

> **Document Status & Scope Notice**:
> - **Sections 1–2** document the empirically verified cross-network zero-lockout upgrade principles and three-stage decoupled swap mechanism.
> - **Section 3** preserves the emergency/manual fallback checklist.
> - **Sections 4–6** describe **`dotrack mirror update`**: **both Phase 1 (local `--check` and local decoupled self-update) and Phase 2 (remote `-t` / `--all` orchestration, direct-pull + `mirror push` fallback, legacy agent compatibility, `generation` polling, and `doctor` verification) are implemented**. See the SpecFlow [Intent](../intent/20261225-mirror-update.md) and [Plan](../plan/20261225-mirror-update.md).

---

## 1. Why In-Place Remote Overwrite Fails

When an agent host runs **Route 1 (the self-contained `[bundled]` archive)** managed by a user-level background service, overwriting files directly inside a `dotrack mirror exec` session hits three deterministic failure modes:

| Failure Mode | Root Cause | Impact |
| --- | --- | --- |
| **1. Windows File Locks** | Running `dotrack.exe` and plugin assemblies loaded in an `AssemblyLoadContext` hold OS file locks | Overwrite fails; partial replacement can leave the installation unbootable |
| **2. Process-Tree Self-Termination** | `RemoteProcessExecutor` calls `Process.Kill(entireProcessTree: true)` when a stream ends or the agent shuts down | Any upgrade script running inside the agent's child process tree is killed the instant it stops the old agent, stranding the host offline |
| **3. Cross-Version Config & Path Drift** | Legacy bundles baked `mirror:relayUrl` into `defaults/config.json` while `0.2.6+` omits it; versioned macOS bundle directories (`dotrack-plugin-mirror-<ver>-osx-arm64/`) are referenced by symlinks and LaunchAgent `.plist` files | Interactive commands lose their default relay URL or the service restarts the old binary |

> **Route 2 (Standalone Host + `[enabled]` Plugin)**: Upgrading only the plugin layer requires `dotrack plugin upgrade dotrack-plugin-mirror` (or offline `dotrack plugin install ./dotrack-plugin-mirror.<ver>.nupkg`) followed by a service restart. The decoupled self-update sequence below is required when upgrading the `dotrack` host binary or an all-in-one `[bundled]` installation.

---

## 2. Three-Stage Decoupled Self-Update Principle (Verified)

To upgrade remote hosts without interactive SSH/RDP access or losing paired identities, execution is split into three strict phases:

```mermaid
flowchart LR
    S1["Stage 1: Non-Invasive Stage & Precheck<br/>Old agent stays online"] --> S2["Stage 2: Process-Tree Escape & Swap<br/>External scheduler stops, swaps, restarts"]
    S2 --> S3["Stage 3: End-to-End Verification & Cleanup<br/>generation increments + doctor healthy"]
    S2 -. Any failure .-> RB["Restore backup directory<br/>Restart original service"]
```

### Stage 1: Non-Invasive Staging, Precheck, and Config Preservation

Before stopping the running agent:

1. **Transfer & Integrity Check**: Download or push (`dotrack mirror push`) the target platform archive (`dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`) to a temporary staging directory and strictly verify its SHA-256 against `checksums.txt`.
2. **Extract & Pre-Flight Binary Check**: Extract into a separate directory (or sibling version directory on macOS, clearing `com.apple.quarantine` if present) and execute the staged binary directly:
   ```bash
   ./<staged-dir>/dotrack --version
   ./<staged-dir>/dotrack plugin list
   ```
   Abort immediately on any non-zero exit while the old agent remains untouched.
3. **Relay URL Preservation**: If the active `mirror:relayUrl` is currently sourced only from `defaults/config.json`, persist it into the user base configuration before replacing `defaults/`:
   ```bash
   dotrack config set mirror:relayUrl https://relay.example.com --base
   ```

### Stage 2: Process-Tree Escape, Swap, and Automatic Rollback

The helper performing `stop -> swap -> start` must execute **outside the agent's process tree** and wait 2–3 seconds so the triggering `mirror exec` completes cleanly first:

| Platform | Process-Tree Escape | Replacement Strategy | Service Restart & Rollback |
| --- | --- | --- | --- |
| **Windows** (`schtasks`) | Create and `/Run` a one-shot external Scheduled Task owned by `Task Scheduler` (outside `dotrack.exe`'s Job Object), self-deleting upon completion | Stop `DotrackMirrorAgent-<profile>` -> poll until exclusive write lock on `dotrack.exe` succeeds -> back up existing directory -> replace `dotrack.exe`, `bundled-plugins/`, and `defaults/` | On any error, restore backup and run `schtasks /Run` to revive the prior agent; on success, run `schtasks /Run` to start the upgraded agent |
| **macOS** (`launchd`) | Spawn a detached session (`setsid` / Python `start_new_session=True`) outside the child process group | Side-by-side version directory (no lock contention) -> `ln -sfn` atomic symlink switch -> update LaunchAgent `.plist` and verify with `plutil -lint` | Run `launchctl bootout` -> `bootstrap` -> `kickstart -k`; retain previous version directory until post-upgrade verification passes |
| **Linux** (`systemd --user` / `detached`) | Detached session helper or `systemd-run --user` | Atomic POSIX `rename()` of the ELF binary (no running-file lock) + replace `bundled-plugins/` and `defaults/` | Run `systemctl --user restart dotrack-mirror-agent-<profile>.service` (or stop old detached PID and invoke new binary `mirror up -b` when systemd is absent) |

> **Seamless Tunnel Takeover**: The upgraded agent reuses the persistent Ed25519 identity in `<DataDir>/mirror/device.json` and `ISecretStore`. The relay replaces the session with a strictly increasing `generation`, preserving all controller pairings and pinned fingerprints.

### Stage 3: End-to-End Verification and Cleanup

After 5–15 seconds, verify from the controller:

1. `dotrack mirror ping -t <host>`: `online=true` with `generation` strictly greater than before the upgrade.
2. `dotrack mirror exec -t <host> -- dotrack --version` and `dotrack plugin list`: both host and plugin report target versions.
3. `dotrack mirror exec -t <host> -- dotrack doctor --skip-network --output json`: `"healthy": true` with passing plugin SHA-256 checks.
4. `dotrack mirror exec -t <host> -- dotrack mirror service status`: `serviceState=running`, `agentAlive=true`.
5. Remove temporary staging files, helper scripts, and backup directories.

---

## 3. Emergency / Manual Fallback Guardrails

Prefer `dotrack mirror update` for normal operations. When manually upgrading hosts remotely in an emergency, follow these guardrails:

1. **Windows `schtasks /TR` 261-Character Limit**: Passing long command lines to `/TR` fails; invoke a short wrapper `.cmd` or use `schtasks /Create /XML`.
2. **Avoid Nested Shell Quoting**: Upload standalone scripts via `dotrack mirror push` (LF line endings for Unix) instead of deeply nested inline shell strings.
3. **Throttle Parallel Large Pushes**: Prefer direct remote downloads from a release/storage URL with SHA-256 verification; when pushing ~10 MiB archives through a relay, cap concurrency to 1–2 hosts to avoid the 60s send-window idle timeout (`transfer_timeout`).
4. **Never Delete Backups Before Verification**: Remove backups only after `mirror ping` and `doctor` succeed on the upgraded process.

---

## 4. `dotrack mirror update` Contract & Module Boundaries

### 4.1 CLI Surface

**Phase 1 implemented (local check & self-update)**:

```bash
# Check only (read-only, no disk writes or restarts)
dotrack mirror update --check [--version <semver|latest>] [--source <baseUrl|github>] [--allow-insecure-http] [--output json]

# Local self-update (auto-detects [bundled] archive vs [enabled] plugin)
dotrack mirror update \
  [--local] \
  [--version <semver|latest>] \
  [--source <baseUrl|github>] \
  [--archive <local-archive-or-nupkg>] \
  [--sha256 <expected-hex>] \
  [--no-restart] \
  [--allow-foreground-stop] \
  [--allow-insecure-http] \
  [--prune] \
  [--force] \
  [--output json]
```

**Mutual-exclusion rules** (exit code `2`):
- `--check` cannot be combined with `--archive`, `--sha256`, `--no-restart`, `--allow-foreground-stop`, or `--prune`;
- `--sha256` requires `--archive`;
- `--archive` and `--source` are mutually exclusive.

**Phase 2 implemented (remote single-host & fleet orchestration)**:

```bash
# Remote single-host update, check, or dry-run
dotrack mirror update -t <alias|agentId> [--version <semver|latest>] [--source <baseUrl|github>] [-r <relayUrl>] [--verify-timeout 45] [--check|--dry-run] [--output json]
dotrack mirror update -t <alias|agentId> --archive <path> [--sha256 <hex>] [--output json]

# Remote fleet update (tag filter, dry-run, bounded concurrency: default 2, range 1-8)
dotrack mirror update --all [--tag <tag>] [--version <semver|latest>] [--source <baseUrl|github>] [-r <relayUrl>] [--concurrency 2] [--verify-timeout 45] [--check|--dry-run] [--output json]
```

**Additional remote mutual-exclusion rules** (exit code `2`):
- `--local` conflicts with `-t|--target` and `--all`; `-t|--target` conflicts with `--all`;
- `--tag` requires `--all`;
- `--dry-run` is remote-only (conflicts with `--local` and `--check`; requires `-t` or `--all`);
- `-r|--relay` is remote-only (conflicts with `--local`; requires `-t` or `--all`);
- `--concurrency` range `1–8` (default `2`); `--verify-timeout` range `1–600` seconds (default `45`);
- `--check` may be paired with `--local`, `-t`, or `--all [--tag]`, but conflicts with mutating flags and `--dry-run`.

### 4.2 Update Source Precedence & Custom `--source` Layout (Zero Hardcoded Private Infrastructure)

Non-secret key `mirror:updateBaseUrl` (env `DOTRACK_MIRROR__UPDATEBASEURL`), resolved highest to lowest:

1. CLI `--archive <path>` (offline local `.zip`, `.tar.gz`, `.tgz`, or `.nupkg`)
2. CLI `--source <baseUrl|github>`
3. Environment variable `DOTRACK_MIRROR__UPDATEBASEURL`
4. Plugin profile (`<DataDir>/mirror/profiles/<profile>.json`)
5. Host `IConfiguration` (`dotrack config set mirror:updateBaseUrl https://releases.example.com/dotrack/bundles --base`)
6. Code default: GitHub Releases (`leoninew/dotrack-plugins`, selecting the highest non-draft, non-prerelease SemVer matching prefix `dotrack-plugin-mirror-v*`; falling back to `/releases/latest` redirect prefix verification only on API `403`/`429` rate limits)

Custom `--source <baseUrl>` layout contract:
- Explicit `--version <ver>`: probes `<baseUrl>/dotrack-plugin-mirror-v<ver>/checksums.txt` -> `<baseUrl>/<ver>/checksums.txt` -> flat `<baseUrl>/checksums.txt` on `404` (must list the target RID archive).
- `--version latest`: probes `<baseUrl>/latest.json` (`{"version":"..."}`), falling back to the highest stable SemVer for `<rid>` in flat `<baseUrl>/checksums.txt` on `404`; otherwise fails with `[mirror:update_source_invalid]` advising explicit `--version`.
- Enforces `https://` (`http://` allowed only with explicit `--allow-insecure-http`) and mandatory `checksums.txt` SHA-256 verification on online downloads.

### 4.3 Module Boundaries

| Component | Status | Responsibility |
| --- | --- | --- |
| `Update/MirrorUpdateModels.cs` | Implemented | Shared constants, enums, strict SemVer 2.0.0 comparator `MirrorSemVer`, `MirrorUpdateException`, and request/result/state contracts |
| `Update/MirrorBundleUpdateManager.cs` | Implemented | Release resolution (GitHub prefix filter / custom `--source`), mandatory constant-time `checksums.txt` SHA-256 verification, safe extraction (Zip/Tar Slip & link rejection), isolated temporary `DOTRACK_HOME` precheck (`--version` + `plugin list`) |
| `Update/MirrorInstallInspector.cs` | Implemented | Detects `bundled_fixed` / `bundled_versioned_symlink` / `installed_plugin`, `[linked]` and `[enabled]`/`[disabled]` shadowing, and `defaults/config.json` `relayUrl` migration needs |
| `Update/UpdateStateStore.cs` | Implemented | Atomic `<DataDir>/mirror/update-state.json` persistence via `AtomicJsonFileStore` |
| `Update/MirrorSelfUpdater.cs` | Implemented | `relayUrl` migration guard, foreground agent protection, cross-platform detached swap/rollback (including pure-client hosts without services), macOS 2-version retention + `--prune`, Route B plugin delegation & host upgrade hint |
| `Commands/MirrorUpdateCommand.cs` | Implemented (local + remote) | CLI validation, mutual-exclusion rules, local & remote `text`/`json` rendering, exit codes `0`/`2`/`130`/`255` |
| `Update/RemoteUpdateTransport.cs` | Implemented | Silent `BufferedCommandContext` wrapper over `MirrorPingService`/`MirrorExecRunner`/`MirrorFileTransferRunner` with single `e2ee_required` auto-retry |
| `Update/LegacyRemoteUpdateScriptBuilder.cs` | Implemented | Generates decoupled update scripts for legacy agents lacking `mirror update` (isolated `DOTRACK_HOME` precheck, `relayUrl` migration, rollback) |
| `Update/RemoteUpdateOrchestrator.cs` | Implemented | Remote `-t` / `--all` orchestration, bounded concurrency, non-shell probe, direct-pull + cross-RID `SkipPrecheck=true` / relative-path `mirror push` fallback, legacy compatibility, `generation` polling, and `doctor` verification |

---

## 5. State Machine, JSON Output & Safety Contracts

- **State File (`<DataDir>/mirror/update-state.json`)**: Atomically persists non-secret metadata (`schemaVersion`, `updateId`, `fromHostVersion`, `fromVersion`, `toHostVersion`, `toVersion`, `installKind`, `stage`: `staged` -> `prechecked` -> `stopping` -> `swapping` -> `restarting` -> `completed` | `rolled_back` | `failed`, `rolledBack`, `errorCode`, `errorMessage`, `logFilePath`, `backupDirectory`, `startedAtUtc`, `updatedAtUtc`, `completedAtUtc`).
- **JSON Output (`--output json`)**: Emits a single JSON document on `stdout` (`schemaVersion: 1`, `ok`, `mode`: `"check"` | `"local"` | `"remote"` | `"dry_run"`, `targetVersion`, `summary` for remote batches, and `results[]`), routing warnings/diagnostics strictly to `stderr`. Remote `summary` reports `total`, `updated`, `skippedOffline`, `skippedUpToDate`, `updateAvailable`, `dryRun`, and `failed`. Failures return exit code `255` with `ok: false` (`errorCode`/`message` on fatal errors or per-host entries inside `results[]`).
- **Foreground Protection**: Refuses to terminate an unmanaged `hostingMode=foreground` process without `--allow-foreground-stop` (`[mirror:foreground_agent_running]`, exit `255`).
- **Linked Development Plugin Protection**: Refuses to overwrite a locally `[linked]` plugin (`[mirror:linked_plugin_blocked]`).
- **Archive Safety**: Rejects path traversal (`..`), rooted entries, drive-letter prefixes, path escapes, and symlink/hardlink entries during extraction.
- **Explicit Trigger Only**: No background auto-update daemon; all updates are operator-initiated.

---

## 6. Related SpecFlow Records

- Intent (`Accepted`): [20261225-mirror-update.md](../intent/20261225-mirror-update.md)
- Plan (`Accepted`): [20261225-mirror-update.md](../plan/20261225-mirror-update.md)
- Sub-Tasks:
  - [T01: MirrorBundleUpdateManager](../task/20261225-mirror-update/T01-bundle-update-manager.md) (Phase 1)
  - [T02: MirrorSelfUpdater Core & Platform Helpers](../task/20261225-mirror-update/T02-self-updater-core.md) (Phase 1)
  - [T03: Remote Update Orchestrator & Legacy Fallback](../task/20261225-mirror-update/T03-remote-update-orchestrator.md) (Phase 2)
  - [T04: CLI Wiring, Bilingual Docs & Skill Sync](../task/20261225-mirror-update/T04-cli-wiring-and-docs.md) (Phase 1)
