English | [简体中文](../../zh-CN/dotrack-plugin-mirror/连接与多机管理.md)

# Connect & Multi-Host Management

This guide covers pairing an agent and controller, inviting additional controllers to the same agent, managing multiple remote hosts from one controller, and installing short `dm` commands.

On first run, every host automatically generates a readable, unique device ID (such as `win-office-a3f9c2`), eliminating collisions across identically named containers or VMs.

## Pairing Two Machines for the First Time

### Step 1: Configure Your Relay and Bring the Agent Online

Configure your relay once (`dotrack config set mirror:relayUrl https://relay.example.com --base`) or pass `-r` directly on `mirror up` (which persists it to the active profile so subsequent `dotrack mirror up` runs reuse it):

```bash
# Runs in foreground by default and prints a 15-minute single-use dmj1_... join token
dotrack mirror up -r https://relay.example.com
```

While running in the foreground, type a single letter and press Enter for interactive controls:

- `i` + Enter: issue a fresh join token
- `s` + Enter: show live tunnel status and active streams
- `q` + Enter: shut down gracefully

To run in the background without holding a terminal window, pass `-b` (`--background`):

```bash
dotrack mirror up --background -r https://relay.example.com
```

Sample output (send the final line to your controller):

```text
  Agent ID    : win-office-a3f9c2
  Relay       : https://relay.example.com
  Fingerprint : 0123456789abcdef
  Join Token  : dmj1_eyJ2Ijox...
  Expires At  : 2026-12-21T06:58:07Z (900s, uses=1)
Run on client host:
  dotrack mirror join dmj1_eyJ2Ijox...
```

### Step 2: Join from the Controller

Paste the join token on the controller and optionally assign a short local alias with `--as` (for example `win`, `mac`, or `prod`). The relay URL is embedded in the token, so no separate relay config is needed here:

```bash
dotrack mirror join dmj1_eyJ2Ijox... --as win
```

To keep tokens out of shell history or process arguments, pass via stdin (`-`) or environment variable:

```bash
# Linux / macOS
printf '%s\n' '<dmj1_...>' | dotrack mirror join - --as win
DOTRACK_MIRROR_JOIN_TOKEN='<dmj1_...>' dotrack mirror join --as win

# Windows (PowerShell)
'<dmj1_...>' | dotrack mirror join - --as win
```

Upon pairing, the controller verifies the pinned agent fingerprint, enables E2EE by default, runs an end-to-end ping probe, and sets this host as the active default target.

### Step 3: Verify Connectivity

```bash
dotrack mirror exec -- hostname
```

## Inviting a Second Controller

When the agent is already online, you do not need to restart it or drop existing sessions:

- If running in the foreground, type `i` and press Enter in that terminal to issue a new token.
- If running in the background or from another terminal, **simply run `dotrack mirror up` again**—it detects and reuses the active tunnel and prints a fresh join token:

```bash
dotrack mirror up
```

To bring an already-paired agent back online without issuing a new token, pass `--no-join-code`:

```bash
dotrack mirror up --no-join-code
```

### Common Join Token Options

Tokens default to **15 minutes (`900s`), 1 use**, and automatically burn after 5 failed attempts:

```bash
# Multi-use token valid for 1 hour and up to 5 controllers (TTL 30–3600s, uses 1–20)
dotrack mirror up --join-code-ttl 3600 --join-code-uses 5

# Inspect active code metadata (never prints plaintext codes)
dotrack mirror up --list-codes

# Immediately revoke all unused pending codes
dotrack mirror up --clear-codes
```

> `--list-codes` and `--clear-codes` cannot be combined with `--background`.

### Custom Agent ID, Working Directory, or Relay

```bash
dotrack mirror up -a office-win --workdir D:/work
dotrack mirror up -r https://your-relay.example.com --workdir /workspace
```

## Managing Multiple Remote Hosts from One Controller

Each paired host stores its own alias, tags, pinned public key, and relay URL. Switching or targeting hosts automatically routes through each host's associated relay.

### Join a Host Without Changing the Default Target

```bash
dotrack mirror join <dmj1_...> --as staging --tag linux --no-default
```

### List Hosts and Probe Live Status

```bash
# List all paired hosts (* marks the default target; alias: ls)
dotrack mirror hosts

# Concurrently probe live reachability and RTT
dotrack mirror hosts --probe

# Filter by tag or emit JSON for scripting
dotrack mirror hosts --tag linux --probe
dotrack mirror hosts --output json
```

### Switch Default Target, Rename, and One-Off Targeting

```bash
# Switch default target for subsequent exec / push / pull commands
dotrack mirror use staging

# Rename a local alias
dotrack mirror hosts rename win win-office

# Target a specific host once without changing the default (alias or device ID)
dotrack mirror exec -t win-office -- whoami

# Probe a single host
dotrack mirror ping -t win-office
```

### Unbind a Paired Host

```bash
dotrack mirror hosts remove staging
```

> If the agent is online, `hosts remove` sends a signed self-revocation to immediately revoke trust remotely before cleaning local state. If offline, local records are removed immediately and a follow-up `dotrack mirror trust revoke` command is printed for the agent (see [Background & Security](background-and-security.md)).

## Shorter Everyday Commands (`m` and `dm`)

### Built-in Short Aliases

- `dotrack mirror` → `dotrack m`
- `dotrack mirror exec` → `dotrack m x`

```bash
dotrack m hosts
dotrack m x -- hostname
```

### Install the `dm` Shortcut Shim

Install `dm` (`dm.cmd` on Windows) next to `dotrack` (or into a directory already on your `PATH` via `--dir`):

```bash
dotrack mirror shortcut install
# or into an explicit PATH directory:
dotrack mirror shortcut install --dir ~/.local/bin
```

Examples after installation:

```bash
dm hostname                          # Run hostname on the default host
dm @win whoami                       # Run whoami on host 'win'
dm @staging uname -a                 # One-off command on 'staging'
dm hosts --probe                     # Probe all paired hosts
dm use win                           # Switch default target
dm cp ./release.bin win:release.bin  # Pass-through file transfer
```

Check status or remove the shim:

```bash
dotrack mirror shortcut status
dotrack mirror shortcut uninstall
```

---

Previous: [Install & Upgrade](install-and-upgrade.md) | Next: [Exec & File Transfer](exec-and-transfer.md) | [Mirror Home](README.md)
