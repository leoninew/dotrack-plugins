#!/bin/sh
set -eu
STAGE_DIR={{STAGE_DIR}}
case "$STAGE_DIR" in /*) ;; *) STAGE_DIR=$(cd "$(dirname "$0")" && pwd) ;; esac
SERVICE_NAME={{SERVICE_NAME}}
PLIST_PATH={{PLIST_PATH}}
PROFILE={{PROFILE}}
HOST_BIN_HINT={{HOST_BIN_HINT}}
RESTART_SERVICE={{RESTART_SERVICE}}
RESTART_DETACHED={{RESTART_DETACHED}}
IS_MAC={{IS_MAC}}
LOG="$STAGE_DIR/restart.log"
log() { printf '[%s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$1" >>"$LOG"; }
log {{START_LOG_MESSAGE}}
sleep 1
HOST_BIN="$HOST_BIN_HINT"
if [ -z "$HOST_BIN" ] || [ ! -e "$HOST_BIN" ]; then HOST_BIN=$(command -v dotrack || true); fi
if [ "$IS_MAC" = "1" ]; then
  if [ "$RESTART_SERVICE" = "1" ] && [ -n "$PLIST_PATH" ] && [ -f "$PLIST_PATH" ]; then
    UID_NUM=$(id -u)
    launchctl bootout "gui/$UID_NUM" "$PLIST_PATH" >>"$LOG" 2>&1 || true
    sleep 1
    if ! launchctl bootstrap "gui/$UID_NUM" "$PLIST_PATH" >>"$LOG" 2>&1; then
      launchctl unload -w "$PLIST_PATH" >>"$LOG" 2>&1 || true
      launchctl load -w "$PLIST_PATH" >>"$LOG" 2>&1 || true
    fi
    launchctl kickstart -k "gui/$UID_NUM/$SERVICE_NAME" >>"$LOG" 2>&1 || true
  elif [ "$RESTART_DETACHED" = "1" ] && [ -n "$HOST_BIN" ]; then
    "$HOST_BIN" mirror disconnect --agent >>"$LOG" 2>&1 || true
    sleep 1
    "$HOST_BIN" --profile "$PROFILE" mirror up -b --no-join-code --skip-probe >>"$LOG" 2>&1
  fi
else
  if [ "$RESTART_SERVICE" = "1" ]; then
    systemctl --user restart "$SERVICE_NAME" >>"$LOG" 2>&1
  elif [ "$RESTART_DETACHED" = "1" ] && [ -n "$HOST_BIN" ]; then
    "$HOST_BIN" mirror disconnect --agent >>"$LOG" 2>&1 || true
    sleep 1
    "$HOST_BIN" --profile "$PROFILE" mirror up -b --no-join-code --skip-probe >>"$LOG" 2>&1
  fi
fi
log 'Detached POSIX agent restart completed.'
rm -rf "$STAGE_DIR" || rm -f "$0" || true
