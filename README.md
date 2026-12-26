English | [简体中文](README.zh-CN.md)

# Dotrack Plugins

[![CI](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml)
[![Release Mirror Plugin](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml/badge.svg)](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml)

Official multi-plugin repository for [Dotrack](https://github.com/leoninew/dotrack) (`v0.0.4` / `HostApiVersion 0.2`, dual-target `net8.0` and `net10.0`), structured for side-by-side expansion and independent per-plugin versioning and releases.

## Plugins

| Package | Version | Commands | Description |
| --- | --- | --- | --- |
| [`dotrack-plugin-mirror`](plugins/Dotrack.Plugin.Mirror/README.md) | `0.2.8` | `dotrack mirror` / `dotrack m` | Cross-network CLI command mirroring and streaming file/directory transfer (no public IP or inbound ports required; E2EE enabled by default) |

The companion lightweight Go relay lives in [`relays/dotrack-plugin-mirror-relay/`](relays/dotrack-plugin-mirror-relay/README.md) (only external dependency: `github.com/coder/websocket`), and the cross-language binary frame wire protocol is specified in [`protocol/mirror-v1/SPEC.md`](protocol/mirror-v1/SPEC.md).

## Installation

Regardless of installation route, the CLI entry point is always **`dotrack`** (see the full [Installation & Upgrade Guide](docs/usage/en/dotrack-plugin-mirror/install-and-upgrade.md)).

### Route 1: Download the Self-Contained Mirror Archive (All-in-One)

Includes both `dotrack` and `dotrack-plugin-mirror` (`~9.5–10.0 MiB`, no `.NET SDK` or `libicu` required). Both controller and agent hosts use the same platform archive:

- GitHub Releases: [dotrack-plugin-mirror Releases](https://github.com/leoninew/dotrack-plugins/releases) (6 platform `.zip`/`.tar.gz` archives, `dotrack-plugin-mirror.<ver>.nupkg`, and unified `checksums.txt`)

### Route 2: Install the Plugin into an Existing `dotrack` Host

Install online from NuGet.org, or install offline from a downloaded `.nupkg` (available on GitHub Releases and NuGet.org):

```bash
dotrack plugin install dotrack-plugin-mirror
# or offline from a local .nupkg
dotrack plugin install ./dotrack-plugin-mirror.<ver>.nupkg
```

## Quick Start (`dotrack-plugin-mirror`)

`dotrack-plugin-mirror` does **not** hardcode a public relay server. First deploy your own lightweight Go relay (see [`relays/dotrack-plugin-mirror-relay/README.md`](relays/dotrack-plugin-mirror-relay/README.md)) or obtain your organization's relay URL.

Each host automatically generates a readable, unique device ID (`<hostname-slug>-<6hex>`) shared across both agent and controller roles.

```bash
# 1. Agent host: configure your relay URL once (or pass -r on first `mirror up`)
dotrack config set mirror:relayUrl https://relay.example.com --base

# 2. Agent host: come online and print a 15-minute single-use dmj1_... join token
#    (runs in foreground by default; add -b for user-level background service)
dotrack mirror up

# 3. Controller host: paste the join token to pair with Ed25519 fingerprint pinning
#    (the relay URL is embedded in the dmj1_... token — no extra relay config needed here)
dotrack mirror join <dmj1_...> --as prod

# 4. Controller host: run remote commands and transfer files/directories (E2EE on by default)
dotrack mirror exec -- hostname
dotrack mirror cp ./file.txt prod:file.txt
dotrack mirror cp -R -z ./dist prod:./dist
```

Optionally install the cross-platform `dm` / `dm.cmd` shortcut shim:

```bash
dotrack mirror shortcut install
dm hostname
dm @prod whoami
```

## Common Commands

| Group | Commands |
| --- | --- |
| Online & Pairing | `mirror up [-r <url>] [-b] [--no-join-code] [--list-codes\|--clear-codes]`, `mirror join <dmj1_...>` |
| Multi-Host | `mirror hosts [--probe]` (alias `ls`), `mirror hosts rename/remove`, `mirror use <host>` |
| Execution & Jobs | `mirror exec` (alias `x`, supports `--shell` / `--detach` / `--raw`), `mirror jobs <list\|status\|logs\|cancel>` |
| File Transfer | `mirror push` / `pull` / `cp [-R] [-z] [--overwrite] [--exclude]` |
| Service & Security | `mirror service <install\|start\|stop\|status\|logs\|uninstall>`, `mirror status`, `mirror disconnect`, `mirror trust <list\|revoke>`, `mirror device <init\|show\|rotate>` |
| Self-Update & Fleet | `mirror update [--check] [--local\|-t <host>\|--all] [--version <ver>] [--source <url>] [--archive <path>]` |

## Boundaries & Constraints

- **Not supported**: Interactive PTY / TUI sessions (such as `vim`, `top`, interactive password prompts); desktop GUI / tray apps (control-plane interfaces are reserved).
- **Mutually exclusive flags**: `--e2ee` and `--detach` on `exec`; `-b`, `--list-codes`, and `--clear-codes` on `up` (`--events-json` is foreground-only).

## Build & Test from Source

```bash
# Go relay checks and race tests
(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)

# .NET dual-target build and full tests (if Dotrack.Sdk is not yet on NuGet.org, pass a local feed from ../dotrack)
dotnet build Dotrack.Plugins.sln -c Release
dotnet test Dotrack.Plugins.sln -c Release --no-build

# Pack plugin .nupkg and self-contained platform archives (pass --default-relay <url> only for custom internal builds)
bash scripts/pack-plugins.sh --output ./artifacts/packages
bash scripts/build-bundle.sh --rid win-x64,linux-x64 --output ./artifacts/bundle-dist
```

## Documentation & Community

- [User Manuals (`docs/usage/`)](docs/usage/README.md) — task-oriented guides for [Dotrack Mirror](docs/usage/en/dotrack-plugin-mirror/README.md)
- [Release Notes (`dotrack-plugin-mirror v0.2.8`)](docs/releases/dotrack-plugin-mirror-v0.2.8.md)
- [Self-Update Guide](docs/guides/mirror-update-guide.md)
- [Self-Hosting the Go Relay](relays/dotrack-plugin-mirror-relay/README.md)
- [Full Usage, Policy & Relay Operations Guide](docs/guides/mirror-usage.md)
- [Mirror Plugin Package README](plugins/Dotrack.Plugin.Mirror/README.md)
- [Cross-Language Binary Frame Protocol (`mirror-v1`)](protocol/mirror-v1/SPEC.md)
- [Repository Architecture & Agent Instructions](AGENTS.md)
- [Contributing](CONTRIBUTING.md) · [Security Policy](SECURITY.md) · [Code of Conduct](CODE_OF_CONDUCT.md) · [MIT License](LICENSE)
