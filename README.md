English | [简体中文](README.zh-CN.md)

# Dotrack Plugins

[![CI](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml)
[![Release Mirror Plugin](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml/badge.svg)](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

Official multi-plugin repository for [Dotrack](https://github.com/leoninew/dotrack) (`v0.0.4` / `HostApiVersion 0.2`, dual-target `net8.0` and `net10.0`). Each plugin lives side by side, versions independently, and can be installed on demand.

## Plugins

| Package | Version | Command | Purpose |
| --- | --- | --- | --- |
| [`dotrack-plugin-mirror`](docs/usage/en/dotrack-plugin-mirror/quickstart.md) | `0.2.9` | `dotrack mirror` / `dotrack m` | Cross-network CLI command execution and streaming file/directory transfer via your own lightweight Go relay |

Companion components in this repository:
- **Go Relay** (`relays/dotrack-plugin-mirror-relay/`): single-binary WebSocket relay (only dependency: `github.com/coder/websocket`) — see [Self-Hosted Go Relay Guide](docs/usage/en/dotrack-plugin-mirror/relay.md).
- **Wire Protocol**: [`protocol/mirror-v1/`](protocol/mirror-v1/SPEC.md) — cross-language binary frame specification and shared test fixtures.

## Highlights (`dotrack-plugin-mirror`)

- **No public IP or inbound ports**: Agents dial out over HTTPS/WSS to your self-hosted Go relay (no hardcoded public relay).
- **Zero-trust & E2EE by default**: Unified Ed25519 device identity, single-use `dmj1_...` pairing tokens with fingerprint pinning, and X25519 + AES-256-GCM payload encryption.
- **Built for daily workflows**: Multi-host management across relays, resumable/compressed file and directory transfers, detached background jobs, and optional `dm` shortcuts.
- **Production-ready controls**: User-level background services (no admin/`sudo`), workspace sandboxing, command/path allowlists, instant revocation, and detached local/remote updates.
- **Zero-dependency distribution**: Available as `~9.5–10 MiB` self-contained archives (`dotrack` + plugin, no `.NET SDK` required) or as a NuGet plugin on Windows, macOS, and Linux.

## Installation

Choose either route—both expose the same `dotrack` CLI entry point:

- **All-in-One Archive (`.zip` / `.tar.gz`, no `.NET SDK` required)**: Download the platform archive (`win`/`osx`/`linux`, `x64`/`arm64`) from [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases), extract it, and run `./dotrack.exe` (Windows) or `./dotrack` (macOS/Linux) directly—or add the extracted folder to `PATH`.
- **Existing `dotrack` Host**: Run `dotrack plugin install dotrack-plugin-mirror` (or offline with a downloaded `.nupkg`).

Next step: follow the **[End-to-End Quick Start](docs/usage/en/dotrack-plugin-mirror/quickstart.md)** to deploy a relay, install via archive or plugin, pair two hosts, and run your first remote command and file transfer.

## Documentation

| Document | What It Covers |
| --- | --- |
| **[Quick Start (End-to-End)](docs/usage/en/dotrack-plugin-mirror/quickstart.md)** | 5-step walkthrough from zero to working: relay setup, install, pairing, first exec & file copy |
| **[Daily Usage](docs/usage/en/dotrack-plugin-mirror/daily-usage.md)** | Multi-host management across relays, `dm` shortcuts & aliases, remote `exec`/`--detach` jobs, file & directory transfers |
| **[Advanced, Security & Operations](docs/usage/en/dotrack-plugin-mirror/advanced.md)** | Background services, workspace sandboxing, Ed25519/E2EE & allowlist policies, revocation, local & remote fleet updates (`mirror update`), config & uninstall |
| **[Self-Hosted Go Relay](docs/usage/en/dotrack-plugin-mirror/relay.md)** | Building, Docker/TLS/Nginx & Caddy deployment, `agents.json` Schema v2 registry, and relay flags/endpoints |
| **[Command Reference & Troubleshooting](docs/usage/en/dotrack-plugin-mirror/reference-and-troubleshooting.md)** | Full subcommand & option defaults, exit & `[mirror:...]` error codes, and symptom-based fixes |
| **[Wire Protocol (`mirror-v1`)](protocol/mirror-v1/SPEC.md)** | Binary framing, auth handshakes, E2EE, and cross-language test fixtures |
| **[Latest Release Notes (`v0.2.9`)](docs/releases/dotrack-plugin-mirror-v0.2.9.md)** | Recent changes and upgrade notes |

## Development

```bash
# Go relay vet & race tests
(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)

# .NET dual-target build & tests
dotnet build Dotrack.Plugins.sln -c Release
dotnet test Dotrack.Plugins.sln -c Release --no-build
```

See [CONTRIBUTING.md](CONTRIBUTING.md) and [AGENTS.md](AGENTS.md) for packaging scripts, local SDK feed setup, and architecture constraints.

## Community & License

[Contributing](CONTRIBUTING.md) · [Security Policy](SECURITY.md) · [Code of Conduct](CODE_OF_CONDUCT.md) · [MIT License](LICENSE)
