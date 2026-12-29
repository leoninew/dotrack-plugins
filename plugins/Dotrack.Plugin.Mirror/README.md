# dotrack-plugin-mirror

[![CI](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml)
[![Release Mirror Plugin](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml/badge.svg)](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml)

Cross-network CLI command mirroring and streaming file transfer plugin for [Dotrack](https://github.com/leoninew/dotrack) (`HostApiVersion 0.2`, dual-target `net8.0` / `net10.0`, command `dotrack mirror` / `dotrack m`).

- **No public IP or inbound ports**: Agents connect outbound to your self-hosted Go relay (`dotrack-plugin-mirror-relay`). No public relay is hardcoded.
- **Zero-trust & E2EE by default**: Unified Ed25519 device identity, one-time `dmj1_...` pairing tokens with fingerprint pinning, and X25519 + AES-256-GCM payload encryption.
- **Daily & ops ready**: Multi-host management across relays, resumable/compressed file & directory transfer, detached background jobs, user-level background services, allowlist policies, and detached self/fleet updates.

## Installation

Both routes share the same `dotrack` entry point:

### Option 1: All-in-One Archive (`.zip` / `.tar.gz`, no `.NET SDK` required)

Download the platform archive (`win-x64`, `win-arm64`, `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`) from [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases), extract it, and run directly (`dotrack` + `dotrack-plugin-mirror` are bundled):

```bash
# Windows (dotrack-plugin-mirror-<ver>-win-x64.zip)
tar.exe -xf dotrack-plugin-mirror-<ver>-win-x64.zip && cd dotrack-plugin-mirror-<ver>-win-x64
./dotrack.exe plugin list

# macOS / Linux (dotrack-plugin-mirror-<ver>-<rid>.tar.gz)
tar -xzf dotrack-plugin-mirror-<ver>-linux-x64.tar.gz && cd dotrack-plugin-mirror-<ver>-linux-x64
./dotrack plugin list
```

Add the extracted directory to `PATH` to invoke `dotrack` from anywhere (before adding to `PATH`, prefix commands below with `./dotrack.exe` on Windows or `./dotrack` on macOS/Linux).

### Option 2: Existing `dotrack` Host (NuGet / Offline `.nupkg`)

```bash
dotrack plugin install dotrack-plugin-mirror
# Or offline from a downloaded .nupkg
dotrack plugin install ./dotrack-plugin-mirror.<ver>.nupkg
```

## Minimal Workflow

After deploying or obtaining your relay URL:

```bash
# Agent host: come online and print a 15-minute dmj1_... join token
dotrack mirror up -r https://relay.example.com

# Controller host: pair with fingerprint pinning, then run commands or copy files
dotrack mirror join <dmj1_...> --as prod
dotrack mirror exec -- hostname
dotrack mirror cp ./dist prod:./dist -R -z
```

## Documentation

- [End-to-End Quick Start](https://github.com/leoninew/dotrack-plugins/blob/develop/docs/usage/en/dotrack-plugin-mirror/quickstart.md)
- [Daily Usage](https://github.com/leoninew/dotrack-plugins/blob/develop/docs/usage/en/dotrack-plugin-mirror/daily-usage.md)
- [Advanced, Security & Operations](https://github.com/leoninew/dotrack-plugins/blob/develop/docs/usage/en/dotrack-plugin-mirror/advanced.md)
- [Self-Hosted Go Relay Guide](https://github.com/leoninew/dotrack-plugins/blob/develop/docs/usage/en/dotrack-plugin-mirror/relay.md)
- [Command Reference & Troubleshooting](https://github.com/leoninew/dotrack-plugins/blob/develop/docs/usage/en/dotrack-plugin-mirror/reference-and-troubleshooting.md)
- [Source Repository](https://github.com/leoninew/dotrack-plugins)
