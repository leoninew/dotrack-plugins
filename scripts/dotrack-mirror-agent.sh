#!/usr/bin/env bash
# DotRack Mirror Agent one-click Linux & macOS bootstrapper (x64 & arm64, Bash 3.2+ compatible)
# Downloads DotRack + dotrack-mirror-plugin, configures this machine as an agent using its
# hostname (auto-issuing a 5-minute single-use join code), and starts listening.
#
# Usage:
#   bash scripts/dotrack-mirror-agent.sh [agentId] [relayUrl]
# Environment overrides:
#   DOTRACK_AGENT_ID     Override agent ID (default: hostname)
#   DOTRACK_RELAY_URL    Relay base URL (default: https://relay-legacy.example.com)
#   DOTRACK_INSTALL_DIR  Install directory (default: ~/.local/bin)
#   DOTRACK_INSTALL_URL  Custom installer .sh URL (default: official DotRack install.sh)
#   DOTRACK_WORKDIR      Optional default agent working directory
#   DOTRACK_NO_START=1   Configure and probe relay without starting the foreground agent
#   DOTRACK_NO_PROMPT=1  Disable interactive prompts
set -euo pipefail

DEFAULT_INSTALL_URL='https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.sh'
DEFAULT_RELAY_URL='https://relay-legacy.example.com'
INSTALL_URL="${DOTRACK_INSTALL_URL:-$DEFAULT_INSTALL_URL}"

HOST_LABEL="$(hostname -s 2>/dev/null || hostname 2>/dev/null || printf 'unix-agent')"
AGENT_ID="${1:-${DOTRACK_AGENT_ID:-$HOST_LABEL}}"
RELAY_URL="${2:-${DOTRACK_RELAY_URL:-$DEFAULT_RELAY_URL}}"
INSTALL_DIR="${DOTRACK_INSTALL_DIR:-${HOME}/.local/bin}"
OS_NAME="$(uname -s)"

printf '============================================================\n'
printf ' DotRack Mirror Agent Bootstrap (%s)\n' "$OS_NAME"
printf ' Host / Agent ID : %s\n' "$AGENT_ID"
printf ' Relay URL       : %s\n' "$RELAY_URL"
printf ' Install Dir     : %s\n' "$INSTALL_DIR"
printf '============================================================\n'

run_installer() {
  local with_args=()
  if [[ "$INSTALL_URL" == "$DEFAULT_INSTALL_URL" ]]; then
    with_args=(--with dotrack-mirror-plugin)
  fi

  if command -v curl >/dev/null 2>&1; then
    if [[ "${#with_args[@]}" -gt 0 ]]; then
      curl -fsSL "$INSTALL_URL" | DOTRACK_INSTALL_DIR="$INSTALL_DIR" sh -s -- "${with_args[@]}"
    else
      curl -fsSL "$INSTALL_URL" | DOTRACK_INSTALL_DIR="$INSTALL_DIR" bash
    fi
  elif command -v wget >/dev/null 2>&1; then
    if [[ "${#with_args[@]}" -gt 0 ]]; then
      wget -qO- "$INSTALL_URL" | DOTRACK_INSTALL_DIR="$INSTALL_DIR" sh -s -- "${with_args[@]}"
    else
      wget -qO- "$INSTALL_URL" | DOTRACK_INSTALL_DIR="$INSTALL_DIR" bash
    fi
  else
    printf 'Error: neither curl nor wget is installed.\n' >&2
    exit 1
  fi
}

run_installer

DOTRACK_BIN="$INSTALL_DIR/dotrack"
if [[ ! -x "$DOTRACK_BIN" ]]; then
  printf 'Error: expected binary not found at %s\n' "$DOTRACK_BIN" >&2
  exit 1
fi

ARGS=(mirror setup agent -r "$RELAY_URL" -a "$AGENT_ID" --label "$HOST_LABEL")
if [[ -n "${DOTRACK_WORKDIR:-}" ]]; then
  ARGS+=(--workdir "$DOTRACK_WORKDIR")
fi
if [[ "$OS_NAME" == "Linux" ]]; then
  # Headless Linux servers usually have no desktop keyring; permit 0600 file secret fallback.
  ARGS+=(--allow-cleartext-fallback)
fi
if [[ "${DOTRACK_NO_START:-0}" != "1" ]]; then
  ARGS+=(--start)
fi

exec "$DOTRACK_BIN" "${ARGS[@]}"
