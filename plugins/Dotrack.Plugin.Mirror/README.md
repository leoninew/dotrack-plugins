# dotrack-plugin-mirror

Cross-network CLI command mirroring plugin for [Dotrack](https://github.com/leoninew/dotrack) (`HostApiVersion 0.2`, dual-target `net8.0` / `net10.0`).

Execute CLI tools across NAT and firewalls via a lightweight Go relay (`dotrack-plugin-mirror-relay`) with unified Ed25519 device identity, interactive/join-code pairing, instant revocation, command allowlist policies, optional end-to-end encryption (`--e2ee`), local command aliases/shims, streaming file/directory transfers (`push`/`pull`/`cp`), and detached background jobs.

## Installation

```bash
dotrack plugin install dotrack-plugin-mirror
dotrack plugin info dotrack-plugin-mirror
```

## Quick Start

1. **Start or point to a `dotrack-plugin-mirror-relay` instance** (default release repository `leoninew/dotrack-plugins`, tag prefix `dotrack-plugin-mirror-relay-v`):

```bash
dotrack mirror relay download
dotrack mirror relay start --listen 127.0.0.1:8080 --allow-insecure-http
```

2. **Connect a remote agent (Environment A)**:

```bash
dotrack mirror agent --relay http://127.0.0.1:8080
```

3. **Pair a caller device (Environment B) and approve on Environment A**:

```bash
# Environment B
dotrack mirror pair --target <agent-id> --relay http://127.0.0.1:8080

# Environment A
dotrack mirror trust approve <6-digit-code>
```

4. **Execute commands, inspect capabilities, or manage detached jobs**:

```bash
dotrack mirror targets --relay http://127.0.0.1:8080
dotrack mirror exec --target <agent-id> --relay http://127.0.0.1:8080 -- uname -a
dotrack mirror exec --target <agent-id> --relay http://127.0.0.1:8080 --e2ee -- git status
dotrack mirror capabilities --target <agent-id> --relay http://127.0.0.1:8080
dotrack mirror jobs list --target <agent-id> --relay http://127.0.0.1:8080
```

## Command Groups

- `dotrack mirror relay <download|path|start|status>`
- `dotrack mirror device <init|show|rotate>`
- `dotrack mirror agent` / `dotrack mirror pair` / `dotrack mirror trust <list|pending|approve|reject|revoke>`
- `dotrack mirror exec` / `dotrack mirror run` / `dotrack mirror alias <set|list|show|remove|export-shims>`
- `dotrack mirror targets` / `dotrack mirror capabilities` / `dotrack mirror jobs <list|status|logs|cancel>` / `dotrack mirror ping` / `dotrack mirror auth <set|show|clear>`

## Source & Documentation

- Repository: <https://github.com/leoninew/dotrack-plugins>
