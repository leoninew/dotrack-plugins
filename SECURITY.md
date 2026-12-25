English | [简体中文](SECURITY.zh-CN.md)

# Security Policy

## Supported Versions

Security fixes are provided for the latest releases on the `develop` branch:

| Component | Version | Supported |
| --- | --- | --- |
| `dotrack-plugin-mirror` | `0.2.7+` (latest) | Yes |
| `dotrack-plugin-mirror-relay` | `0.1.0+` (latest) | Yes |
| Earlier versions | — | No |

## Reporting a Vulnerability

Because `dotrack-plugin-mirror` performs cross-network remote command execution and file transfers, we treat security reports with the highest priority.

Please **do not** disclose vulnerabilities in public GitHub Issues, Pull Requests, or Discussions.

Report vulnerabilities privately via **GitHub Private Vulnerability Reporting** (`Security` → `Advisories` → `Report a vulnerability` on `leoninew/dotrack-plugins`), or email `leoninewang@outlook.com`.

Please include:
- Affected component (`dotrack-plugin-mirror` or `dotrack-plugin-mirror-relay`), version, and OS.
- Minimal reproduction steps or proof-of-concept.
- Security impact and affected trust boundary.

We aim to acknowledge reports within **72 hours** and share a remediation timeline within **7 days**.

## Threat Model & Security Boundaries

In-scope areas:
- **Cryptographic protocol (`mirror-v1`)**: Ed25519 device identity & challenge-response authentication, `dmj1_...` join token fingerprint pinning, X25519 + HKDF-SHA256 + AES-256-GCM end-to-end encryption (`--e2ee`), and Ed25519 handshake transcript signatures against relay MITM.
- **Authorization & revocation**: Pairing code brute-force lockout, trust store enforcement, immediate online/offline revocation (`mirror trust revoke` / signed self-revoke).
- **Agent execution & transfer policy**: Command allowlist/denylist, working directory / transfer root containment (symlink & path traversal checks), shell restriction (`--no-shell`), and dangerous environment variable filtering.
- **Relay security**: Mandatory TLS or `--trusted-proxy` mode for public deployments (no silent HTTP downgrade), sliding-window backpressure / OOM protection, and rate limits.
- **Secret handling**: Ensuring private keys (`device-private-key`), grant tokens, and relay API tokens are stored via `ISecretStore` or environment variables rather than plaintext config files.

Important operational boundaries:
- **Unrestricted mode is opt-out**: By default, an agent started without `--allow` / `--policy-file` allows authorized paired clients to execute arbitrary commands as the OS user running the agent. Operators exposing shared or sensitive hosts should apply allowlist policies (`--policy-file`, `--allow`, `--allow-cwd`, `--no-shell`, `--require-e2ee`).
- **E2EE vs. detached jobs**: `--detach` background jobs buffer logs on the relay and are mutually exclusive with `--e2ee`; use foreground `--e2ee` (default) when payload confidentiality against the relay is required.
- **Self-hosted relay**: This repository ships no hardcoded public relay. Operators deploying `dotrack-plugin-mirror-relay` are responsible for TLS termination, network access controls, and monitoring.
