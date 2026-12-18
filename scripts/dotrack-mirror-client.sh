#!/usr/bin/env bash
# DotRack Mirror Client one-click Linux & macOS bootstrapper (x64 & arm64, Bash 3.2+ compatible)
# Downloads DotRack + dotrack-mirror-plugin, configures this machine as a client,
# and pairs with the target agent (zero-approval via --join-code or 6-digit manual approval).
#
# Usage:
#   bash scripts/dotrack-mirror-client.sh [targetAgentId] [joinCode] [relayUrl]
# Environment overrides:
#   DOTRACK_TARGET       Target agent ID
#   DOTRACK_JOIN_CODE    One-time join code XXXX-XXXX (leave empty for 6-digit manual approval)
#   DOTRACK_RELAY_URL    Relay base URL (required if argument 3 is omitted)
#   DOTRACK_INSTALL_DIR  Install directory (default: ~/.local/bin)
#   DOTRACK_INSTALL_URL  Custom installer .sh URL (default: official DotRack install.sh)
#   DOTRACK_NO_PAIR=1    Save profile without pairing
#   DOTRACK_NO_PROMPT=1  Disable interactive prompts
set -euo pipefail

DEFAULT_INSTALL_URL='https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.sh'
INSTALL_URL="${DOTRACK_INSTALL_URL:-$DEFAULT_INSTALL_URL}"

HOST_LABEL="$(hostname -s 2>/dev/null || hostname 2>/dev/null || printf 'unix-client')"
TARGET_AGENT="${1:-${DOTRACK_TARGET:-}}"
JOIN_CODE="${2:-${DOTRACK_JOIN_CODE:-}}"
RELAY_URL="${3:-${DOTRACK_RELAY_URL:-}}"
INSTALL_DIR="${DOTRACK_INSTALL_DIR:-${HOME}/.local/bin}"
OS_NAME="$(uname -s)"

if [[ -z "$RELAY_URL" && "${DOTRACK_NO_PROMPT:-0}" != "1" && -t 0 ]]; then
  printf 'Enter mirror-relay URL (e.g. https://relay.example.com): '
  IFS= read -r RELAY_URL || true
fi

if [[ -z "$RELAY_URL" ]]; then
  printf 'Error: relay URL is required. Pass argument 3 or set DOTRACK_RELAY_URL.\n' >&2
  printf 'Usage: %s [targetAgentId] [joinCode] <relayUrl>\n' "$0" >&2
  exit 2
fi

if [[ -z "$TARGET_AGENT" && "${DOTRACK_NO_PROMPT:-0}" != "1" && -t 0 ]]; then
  printf 'Enter target Agent ID (press Enter to configure relay only): '
  IFS= read -r TARGET_AGENT || true
fi

if [[ -n "$TARGET_AGENT" && -z "$JOIN_CODE" && "${DOTRACK_NO_PAIR:-0}" != "1" && "${DOTRACK_NO_PROMPT:-0}" != "1" && -t 0 ]]; then
  printf 'Enter one-time Join Code XXXX-XXXX (press Enter for 6-digit manual approval): '
  IFS= read -r JOIN_CODE || true
fi

printf '============================================================\n'
printf ' DotRack Mirror Client Bootstrap (%s)\n' "$OS_NAME"
printf ' Client Host     : %s\n' "$HOST_LABEL"
printf ' Target Agent ID : %s\n' "${TARGET_AGENT:-<none>}"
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

ARGS=(mirror setup client -r "$RELAY_URL" --label "$HOST_LABEL")
if [[ "$OS_NAME" == "Linux" ]]; then
  ARGS+=(--allow-cleartext-fallback)
fi
if [[ -n "$TARGET_AGENT" ]]; then
  ARGS+=(-t "$TARGET_AGENT")
  if [[ "${DOTRACK_NO_PAIR:-0}" == "1" ]]; then
    ARGS+=(--no-pair)
  elif [[ -n "$JOIN_CODE" ]]; then
    ARGS+=(--join-code "$JOIN_CODE")
  fi
else
  ARGS+=(--no-pair)
fi

"$DOTRACK_BIN" "${ARGS[@]}"
