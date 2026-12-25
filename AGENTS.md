English | [简体中文](AGENTS.zh-CN.md)

# Dotrack Plugins Repository Agent Instructions

## Repository Scope & Extensible Layout

`dotrack-plugins` is the official multi-plugin repository built on the `Dotrack` platform (`v0.0.4` / `HostApiVersion 0.2`, dual-LTS `net8.0` and `net10.0`). It initially hosts the CLI mirroring plugin (`mirror`, NuGet package `dotrack-plugin-mirror`, current version `0.2.7`) and its companion lightweight multi-platform Go relay (`dotrack-plugin-mirror-relay`), while maintaining a flat, extensible, **per-`.csproj` independently versioned** layout so additional official Dotrack plugins can be added and released independently.

Directory layout (do not relocate existing directories):
- `.github/workflows/`: CI and release workflows (publishes plugin `.nupkg` to `nuget.org` and attaches it to GitHub Releases `dotrack-plugin-mirror-v*` alongside 6-platform self-contained `dotrack` archives; does not produce Go relay binaries or container image release pipelines).
- `agent.json`, `agent-plugins/`, `.agents/`, `.claude-plugin/`: agent-neutral local skill manifest (`agent.json` is the single source of truth), skill source (`agent-plugins/dotrack-mirror`), and derived client marketplace indexes; validate changes with `python scripts/agent.py check`.
- `docs/`: phased SpecFlow records (`intent/`, `plan/`, `task/`, `verification/`), technical operations guides (`guides/`), and bilingual user manuals (`usage/`).
- `protocol/mirror-v1/`: cross-language binary frame protocol specification and shared JSON/binary contract fixtures (verified by both Go relay and .NET plugin test suites).
- `relays/dotrack-plugin-mirror-relay/`: standalone Go module (`github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay`, single binary + multi-arch Dockerfile).
- `plugins/`: Dotrack plugin projects (starting with `plugins/Dotrack.Plugin.Mirror/`, NuGet `PackageId=dotrack-plugin-mirror`; each plugin declares its own `<VersionPrefix>` in its `.csproj`; root `Directory.Build.props` must never define `<VersionPrefix>`).
- `tests/`: .NET unit tests and real cross-process Go relay + .NET plugin E2E integration tests.
- `scripts/`: agent asset derivation/validation (`agent.py`), multi-platform relay build & SHA-256 script (`build-relay.sh`), multi-plugin packer (`pack-plugins.sh`, supports `--plugin`), bundled plugin slimmer & co-trim target generator (`slim-bundled-plugin.py`: single-TFM `net10.0` + `.pdb` stripping + targeted ILLink trimming of `BouncyCastle.Cryptography.dll` + `filesHash` recomputation + `cotrim.targets`), and 6-platform self-contained archive builder (`build-bundle.sh`: co-trimmed by default producing `dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`, with `--default-relay` empty by default while writing `allowCleartextSecretFallback: true` into `defaults/config.json`, plus `--keep-all-tfms` / `--keep-pdb` / `--no-trim-deps`).
- `Dotrack.Plugins.sln`: root multi-plugin solution.

## Hard Architectural Constraints

- **Dotrack Platform Contract**:
  - All plugin projects dual-target `net8.0;net10.0`, package via `Dotrack.Sdk` (`0.0.4+`), declare `<VersionPrefix>` independently in their own `.csproj` (never re-introduce a global `<VersionPrefix>` in root `Directory.Build.props`), and never reference host internals (`Dotrack.Core`/`Plugins`/`Host`).
  - Never call `BuildServiceProvider()` during `IDotrackPlugin.Configure`.
  - Access `stdin` and raw binary `stdout`/`stderr` exclusively through `ICommandContext.Streams` (`ICommandStreams`); never hardcode static `Console`.
  - Never write secrets (`device-private-key`, `device-grant-token:*`, `relay-api-token`) in plaintext to `config.json` or plugin JSON files; manage them through `ICommandContext.Secrets` (`ISecretStore`) or environment variables.
  - Strictly separate `stdout` business output from `stderr` logs/diagnostics, supporting `--output text|json` and accurate exit code propagation.
- **No Hardcoded Private Infrastructure**:
  - Never hardcode a personal/private default relay URL, server IP, hostname, or third-party private download URL in code, tests, scripts, or docs. Users explicitly configure their relay URL via `dotrack config set mirror:relayUrl <url> --base`, `dotrack mirror up -r <url>`, or `DOTRACK_MIRROR__RELAYURL`.
- **Cross-Language Protocol Parity**: Go relay and .NET plugin must share `protocol/mirror-v1/fixtures/` and both pass bidirectional codec contract tests in `go test` and `dotnet test`.
- **Lightweight & Secure Go Relay**:
  - Minimal third-party dependencies (`github.com/coder/websocket` only).
  - Control frames (`streamId == 0`: heartbeat, auth, cancel, pairing, revoke, job control) strictly preempt data frames; enforce per-stream sliding-window backpressure against OOM and monotonic `generation` replacement for reconnecting agents.
  - Relay `agents.json` Schema v2 stores Ed25519 public keys and fingerprints only (no v1/symmetric `agentSecret` compatibility); public deployments enforce TLS or `--trusted-proxy`, allowing HTTP only with explicit `--allow-insecure-http`.
- **Release Contract**:
  - Pushing tag `dotrack-plugin-mirror-v*` triggers `release-mirror-plugin.yml`.
  - `dotrack-plugin-mirror.<ver>.nupkg` is published to `nuget.org` when credentials are configured and attached to GitHub Release `dotrack-plugin-mirror-v*` alongside the 6 platform archives (`dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`) and unified `checksums.txt`.
  - GitHub Actions workflows do not publish Go relay binaries or container images.

## Local Integration (Before a New `Dotrack.Sdk` Is on NuGet.org)

```bash
bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed
dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"
```

## Documentation Conventions

- Use Bash syntax (`bash` code blocks) and forward slashes for Windows paths in documentation examples.
- Maintain bilingual (English + Simplified Chinese) user-facing docs; keep code, tests, protocol fixtures, and documentation strictly synchronized.
