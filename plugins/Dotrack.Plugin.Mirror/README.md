# dotrack-plugin-mirror

Cross-network CLI command mirroring plugin for [Dotrack](https://github.com/leoninew/dotrack) (`HostApiVersion 0.2`, dual-target `net8.0` / `net10.0`).

Execute CLI tools and stream files/directories across NAT and firewalls via a lightweight Go relay (`dotrack-plugin-mirror-relay`) with unified Ed25519 device identity, self-contained one-time `dmj1_...` join tokens, instant revocation, command allowlist policies, end-to-end encryption (`--e2ee`, enabled by default after `join`), 1-to-N multi-host inventory (`hosts`/`use`), user-level background services (`service`), cross-platform `dm` shortcuts (`shortcut`), and detached background jobs.

## Installation

```bash
dotrack plugin install dotrack-plugin-mirror
dotrack plugin info dotrack-plugin-mirror
```

## Quick Start

1. **Bring a remote host online (Environment A)**:

```bash
# Default: runs in the foreground (interactive hotkeys: i / s / q) and prints a 15-minute dmj1_... join token
dotrack m up --relay https://relay.example.com

# Background mode: installs & starts user-level background service (or detached fallback on Linux without systemd/D-Bus)
dotrack m up --background --relay https://relay.example.com

# Reconnect without issuing a new join token, or manage active codes
dotrack m up --no-join-code
dotrack m up --list-codes
dotrack m up --clear-codes
```

2. **Join from a controller machine (Environment B)**:

```bash
dotrack m join <dmj1_...> --as prod
```

3. **Execute commands, transfer files/directories, or manage multiple hosts**:

```bash
dotrack m hosts --probe
dotrack m use prod
dotrack m x -- uname -a
dotrack m cp ./dist prod:./dist -R -z
dotrack m status
dotrack m shortcut install   # installs dm / dm.cmd -> dm uname -a | dm @prod hostname
```

## Command Groups (`dotrack mirror` / `dotrack m`)

- **Core**: `up` (`-b|--background`, `--no-join-code`, `--list-codes`, `--clear-codes`, `--events-json`) / `join` / `hosts` (`ls`, `rename`, `remove`/`rm`) / `use` / `exec` (`x`) / `cp` / `push` / `pull` / `ping`
- **Control Plane & Operations**: `status` / `disconnect` / `service <install|uninstall|start|stop|status|logs>` / `shortcut <install|uninstall|status>`
- **Security & Administration**: `trust <list|revoke>` / `device <init|show|rotate>` / `auth <set|show|clear>` (`relay-api-token`) / `alias <set|list|show|remove|export-shims>` / `run` / `jobs <list|status|logs|cancel>` / `targets` / `capabilities` (`caps`) / `relay <download|path|start|status>`

## Source & Documentation

- Repository: <https://github.com/leoninew/dotrack-plugins>
