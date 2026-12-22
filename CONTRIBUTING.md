English | [简体中文](CONTRIBUTING.zh-CN.md)

# Contributing to Dotrack Plugins

Thank you for your interest in contributing to **Dotrack Plugins**!

## Development Prerequisites

- [.NET 8 & .NET 10 LTS SDKs](https://dotnet.microsoft.com/download) (plugins dual-target `net8.0;net10.0`).
- [Go 1.25+](https://go.dev/dl/) for `relays/dotrack-plugin-mirror-relay`.
- Python 3.10+ for `scripts/slim-bundled-plugin.py` and `scripts/agent.py`.
- Git and Bash (Git Bash on Windows).

## Repository Conventions

Before making changes, please review:
- [AGENTS.md](AGENTS.md) — multi-plugin layout, independent `.csproj` versioning, and architectural constraints.
- [protocol/mirror-v1/SPEC.md](protocol/mirror-v1/SPEC.md) — cross-language wire protocol contract shared by Go and .NET.

Key rules to keep in mind:
- Never introduce a global `<VersionPrefix>` in root `Directory.Build.props`; each plugin owns its own `<VersionPrefix>` in its `.csproj`.
- Plugins must depend only on `Dotrack.Sdk` / `Dotrack.Abstractions` and never reference host internal packages (`Dotrack.Core`/`Plugins`/`Host`).
- Access `stdin`/`stdout`/`stderr` through `ICommandContext.Streams` and secrets through `ICommandContext.Secrets` (never hardcode static `Console` or write plaintext secrets to config JSON).
- Keep `relays/dotrack-plugin-mirror-relay` lightweight (minimal external dependencies) and keep shared fixtures under `protocol/mirror-v1/fixtures/` passing in both Go and .NET tests.
- Never hardcode private infrastructure URLs, IPs, hostnames, or credentials in code, tests, scripts, or docs.

## Workflow

1. Fork the repository and branch from **`develop`** (our default integration branch).
2. Implement changes with matching unit tests and cross-process E2E tests.
3. Verify locally before opening a Pull Request:
   ```bash
   # Go relay
   (cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)

   # .NET solution (dual-target net8.0 + net10.0)
   dotnet build Dotrack.Plugins.sln -c Release
   dotnet test Dotrack.Plugins.sln -c Release --no-build

   # Agent manifest check (if agent.json or agent-plugins/ changed)
   python scripts/agent.py check
   ```
4. Update both English and Simplified Chinese documentation when changing user-facing features or flags.
5. Open a Pull Request targeting `develop` and fill out the PR template.

## Commit Messages

Use Conventional Commits (for example: `feat(mirror): ...`, `fix(relay): ...`, `docs(usage): ...`).

## Code of Conduct

Please note that this project follows the [Contributor Covenant Code of Conduct](CODE_OF_CONDUCT.md).
