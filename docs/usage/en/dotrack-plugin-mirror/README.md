English | [简体中文](../../zh-CN/dotrack-plugin-mirror/README.md)

# Dotrack Mirror User Manual

Dotrack Mirror is the remote execution and file transfer plugin for Dotrack (`dotrack mirror`, short alias `dotrack m`).

Paired with your own lightweight Go relay, any two machines that can reach the relay can connect across NAT and firewalls—**no public IP, router port forwarding, or inbound firewall rules required**. Run remote commands, launch detached background jobs, and stream large files or directories across Windows, macOS, and Linux with end-to-end encryption enabled by default.

> A single machine can act as both an agent and a controller at the same time, and multiple controllers can connect to the same agent concurrently.

## Quick Start in Four Steps

Below, **Host A** is the remote agent and **Host B** is your controller. First prepare your self-hosted relay URL (for example `https://relay.example.com`; see the [Self-Hosted Go Relay Guide](../../../../relays/dotrack-plugin-mirror-relay/README.md)).

### 1. Install on Both Hosts

Choose either route on Host A and Host B (full details in [Install & Upgrade](install-and-upgrade.md)):

- **No `dotrack` installed yet**: Download the self-contained Mirror archive for your platform from [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) and extract it (`dotrack` is bundled; no `.NET SDK` required).
- **Existing `dotrack` host**: Run `dotrack plugin install dotrack-plugin-mirror` (or install an offline `.nupkg` from GitHub Releases / NuGet.org).

> **Command prefix tip**: Regardless of route, the entry point is always `dotrack`. If you use the extracted archive without adding it to `PATH`, run `./dotrack.exe` on Windows or `./dotrack` on macOS/Linux from the extracted directory; examples below write `dotrack` for brevity.

### 2. Configure Your Relay and Bring Host A Online

`dotrack-plugin-mirror` ships with no hardcoded public relay. Configure your relay URL once on the agent (`--base` applies to all profiles) and bring it online:

```bash
# Configure once globally (or pass -r https://relay.example.com on first `mirror up`)
dotrack config set mirror:relayUrl https://relay.example.com --base

# Come online and print a 15-minute single-use dmj1_... join token
dotrack mirror up
```

The terminal connects to your relay and prints a `dmj1_...` token along with a ready-to-paste `dotrack mirror join ...` command.

> To run Host A persistently as a user-level background service and return to the shell immediately, use `dotrack mirror up --background` (`-b`).

### 3. Pair from Host B with a Local Alias

Paste the join token on Host B and assign a short alias with `--as` (such as `win`). The relay URL is embedded inside the token, so no separate relay configuration is needed on the controller:

```bash
dotrack mirror join dmj1_eyJ2Ijox... --as win
```

### 4. Execute Remote Commands and Transfer Files

The newly paired host automatically becomes your default target:

```bash
# Run commands on Host A (place remote commands after --)
dotrack mirror exec -- hostname
dotrack mirror exec -- whoami

# Upload and download files (relative remote paths resolve against Host A's workdir)
dotrack mirror cp ./notes.txt win:notes.txt
dotrack mirror cp win:notes.txt ./notes-back.txt
```

Want shorter commands? Add `dotrack` to your `PATH` and run `dotrack mirror shortcut install` once—then use `dm hostname`, `dm @win whoami`, and `dm cp ./notes.txt win:notes.txt`.

## Manual Index

| Guide | When to Read |
| --- | --- |
| [Install & Upgrade](install-and-upgrade.md) | Choose your installation route (all-in-one archive vs. host + plugin), configure relay URL, verify, upgrade, and uninstall |
| [Connect & Multi-Host](connect-and-hosts.md) | First-time pairing, inviting additional controllers, managing multiple hosts across relays, installing `dm` shortcuts |
| [Exec & File Transfer](exec-and-transfer.md) | Remote execution, detached background jobs, resumable compressed file/directory transfers, command aliases |
| [Background & Security](background-and-security.md) | User-level background services, status & revocation, allowlist policies, key rotation, local data paths |
| [Command Reference](command-reference.md) | Complete subcommand catalog, full `mirror up` & common options, defaults, and exit codes |
| [Troubleshooting](troubleshooting.md) | Fast fixes for missing relay config, connectivity, expired tokens, transfer errors, and Windows upgrade locks |
