#!/bin/sh
set -eu
UPDATE_ID={{UPDATE_ID}}
ARCHIVE={{ARCHIVE}}
EXPECTED_SHA={{EXPECTED_SHA}}
STAGE_DIR={{STAGE_DIR}}
TARGET_VER={{TARGET_VER}}
RID={{RID}}
HOST_BIN_HINT={{HOST_BIN_HINT}}
APP_DIR_HINT={{APP_DIR_HINT}}
SYMLINK_PATH={{SYMLINK_PATH}}
VERSION_ROOT={{VERSION_ROOT}}
MIGRATE_RELAY={{MIGRATE_RELAY}}
SERVICE_NAME={{SERVICE_NAME}}
PLIST_PATH={{PLIST_PATH}}
PROFILE={{PROFILE}}
RESTART_SERVICE={{RESTART_SERVICE}}
RESTART_DETACHED={{RESTART_DETACHED}}
IS_VERSIONED={{IS_VERSIONED}}
PRUNE={{PRUNE}}
IS_MAC={{IS_MAC}}
LOG="$STAGE_DIR/update.log"
EXTRACT="$STAGE_DIR/extracted"
PRECHECK_HOME="$STAGE_DIR/precheck-home"
BACKUP="$STAGE_DIR/backup"
log() { printf '[%s] %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$1" >>"$LOG"; }
log "Starting legacy POSIX update $UPDATE_ID"
if command -v sha256sum >/dev/null 2>&1; then
  ACTUAL_SHA=$(sha256sum "$ARCHIVE" | awk '{print tolower($1)}')
elif command -v shasum >/dev/null 2>&1; then
  ACTUAL_SHA=$(shasum -a 256 "$ARCHIVE" | awk '{print tolower($1)}')
else
  log 'Missing sha256sum/shasum tool'
  exit 1
fi
[ "$ACTUAL_SHA" = "$EXPECTED_SHA" ] || { log "SHA-256 mismatch: $ACTUAL_SHA"; exit 1; }
rm -rf "$EXTRACT" "$PRECHECK_HOME" "$BACKUP"
mkdir -p "$EXTRACT" "$PRECHECK_HOME"
tar -xzf "$ARCHIVE" -C "$EXTRACT"
STAGED_BIN=$(find "$EXTRACT" -maxdepth 3 -type f -name dotrack | head -n 1)
[ -n "$STAGED_BIN" ] || { log 'Staged archive missing dotrack binary'; exit 1; }
STAGED_ROOT=$(dirname "$STAGED_BIN")
chmod 0755 "$STAGED_BIN"
if [ "$IS_MAC" = "1" ]; then
  xattr -dr com.apple.quarantine "$STAGED_ROOT" >>"$LOG" 2>&1 || true
fi
# Isolated DOTRACK_HOME precheck BEFORE stopping service
DOTRACK_HOME="$PRECHECK_HOME" "$STAGED_BIN" --version >>"$LOG" 2>&1
LIST_OUT=$(DOTRACK_HOME="$PRECHECK_HOME" "$STAGED_BIN" plugin list --output json 2>&1)
printf '%s' "$LIST_OUT" | grep -q 'dotrack-plugin-mirror' || { log 'Precheck missing dotrack-plugin-mirror'; exit 1; }
printf '%s' "$LIST_OUT" | grep -qi '"degraded"' && { log 'Precheck reported degraded plugin'; exit 1; }
rm -rf "$PRECHECK_HOME"
if [ -n "$HOST_BIN_HINT" ] && [ -e "$HOST_BIN_HINT" ]; then
  OLD_BIN="$HOST_BIN_HINT"
else
  OLD_BIN=$(command -v dotrack || true)
fi
[ -n "$OLD_BIN" ] || { log 'Could not locate existing dotrack binary'; exit 1; }
REAL_OLD_BIN="$OLD_BIN"
if command -v python3 >/dev/null 2>&1; then
  REAL_OLD_BIN=$(python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$OLD_BIN" 2>/dev/null || printf '%s' "$OLD_BIN")
elif readlink -f "$OLD_BIN" >/dev/null 2>&1; then
  REAL_OLD_BIN=$(readlink -f "$OLD_BIN")
elif command -v perl >/dev/null 2>&1; then
  REAL_OLD_BIN=$(perl -MCwd=abs_path -e 'my $p = abs_path(shift); print $p if defined $p;' "$OLD_BIN" 2>/dev/null || printf '%s' "$OLD_BIN")
fi
if [ -n "$REAL_OLD_BIN" ] && [ -e "$REAL_OLD_BIN" ]; then
  if [ -z "$SYMLINK_PATH" ] && [ -L "$OLD_BIN" ]; then
    SYMLINK_PATH="$OLD_BIN"
  fi
  OLD_BIN="$REAL_OLD_BIN"
fi
OLD_APP_DIR=${APP_DIR_HINT:-$(dirname "$OLD_BIN")}
if [ -z "$MIGRATE_RELAY" ] && [ -f "$OLD_APP_DIR/defaults/config.json" ]; then
  DEF_RELAY=""
  if command -v python3 >/dev/null 2>&1; then
    DEF_RELAY=$(python3 -c 'import json,sys; d=json.load(open(sys.argv[1], encoding="utf-8")); v=d.get("mirror:relayUrl") or (d.get("mirror") or {}).get("relayUrl") or ""; print(v.strip() if isinstance(v,str) else "")' "$OLD_APP_DIR/defaults/config.json" 2>/dev/null || true)
  else
    DEF_RELAY=$(sed -n 's/.*"mirror:relayUrl"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p; s/.*"relayUrl"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$OLD_APP_DIR/defaults/config.json" | head -n 1 || true)
  fi
  if [ -n "$DEF_RELAY" ]; then
    CUR_RELAY=$("$OLD_BIN" config get mirror:relayUrl 2>/dev/null | head -n 1 | tr -d '\r' || true)
    if [ -z "$CUR_RELAY" ] || [ "$CUR_RELAY" = "$DEF_RELAY" ]; then
      MIGRATE_RELAY="$DEF_RELAY"
    fi
  fi
fi
if [ -n "$MIGRATE_RELAY" ]; then
  "$OLD_BIN" config set mirror:relayUrl "$MIGRATE_RELAY" --base >>"$LOG" 2>&1
fi
sleep 1
mkdir -p "$BACKUP"
TARGET_BIN="$OLD_BIN"
NEW_DIR=""
if [ "$IS_VERSIONED" = "1" ] && [ -n "$VERSION_ROOT" ]; then
  NEW_DIR="$VERSION_ROOT/dotrack-plugin-mirror-$TARGET_VER-$RID"
fi
if [ "$IS_VERSIONED" = "1" ] && [ -n "$NEW_DIR" ] && [ "$NEW_DIR" != "$OLD_APP_DIR" ]; then
  rm -rf "$NEW_DIR"
  cp -R "$STAGED_ROOT" "$NEW_DIR"
  chmod 0755 "$NEW_DIR/dotrack"
  TARGET_BIN="$NEW_DIR/dotrack"
  if [ "$IS_MAC" = "1" ]; then
    xattr -dr com.apple.quarantine "$NEW_DIR" >>"$LOG" 2>&1 || true
  fi
  if [ -n "$SYMLINK_PATH" ]; then
    ln -sfn "$TARGET_BIN" "$SYMLINK_PATH"
  fi
  if [ "$IS_MAC" = "1" ]; then
    if [ -n "$PLIST_PATH" ] && [ -f "$PLIST_PATH" ]; then
      cp "$PLIST_PATH" "$BACKUP/agent.plist"
      sed "s|$OLD_APP_DIR|$NEW_DIR|g" "$BACKUP/agent.plist" >"$PLIST_PATH.tmp"
      if plutil -lint "$PLIST_PATH.tmp" >>"$LOG" 2>&1; then
        mv -f "$PLIST_PATH.tmp" "$PLIST_PATH"
      else
        rm -f "$PLIST_PATH.tmp"
        cp "$BACKUP/agent.plist" "$PLIST_PATH"
        [ -n "$SYMLINK_PATH" ] && ln -sfn "$OLD_BIN" "$SYMLINK_PATH" || true
        log 'plutil -lint failed; rolled back plist and symlink'
        exit 1
      fi
    fi
  else
    UNIT_PATH="$HOME/.config/systemd/user/$SERVICE_NAME"
    if [ -n "$SERVICE_NAME" ] && [ -f "$UNIT_PATH" ] && [ "$OLD_APP_DIR" != "$NEW_DIR" ]; then
      cp "$UNIT_PATH" "$BACKUP/agent.service"
      sed "s|$OLD_APP_DIR|$NEW_DIR|g" "$BACKUP/agent.service" >"$UNIT_PATH.tmp"
      mv -f "$UNIT_PATH.tmp" "$UNIT_PATH"
      if ! systemctl --user daemon-reload >>"$LOG" 2>&1; then
        cp "$BACKUP/agent.service" "$UNIT_PATH" || true
        [ -n "$SYMLINK_PATH" ] && ln -sfn "$OLD_BIN" "$SYMLINK_PATH" || true
        systemctl --user daemon-reload >>"$LOG" 2>&1 || true
        log 'systemctl --user daemon-reload failed; rolled back unit and symlink'
        exit 1
      fi
    fi
  fi
  if [ "$PRUNE" = "1" ] && [ -n "$VERSION_ROOT" ]; then
    KEEP_COUNT=0
    for d in $(ls -1dt "$VERSION_ROOT"/dotrack-plugin-mirror-*-"$RID" 2>/dev/null || true); do
      [ -d "$d" ] || continue
      KEEP_COUNT=$((KEEP_COUNT + 1))
      if [ "$KEEP_COUNT" -gt 2 ] && [ "$d" != "$NEW_DIR" ]; then
        rm -rf "$d" || true
      fi
    done
  fi
else
  cp -f "$OLD_BIN" "$BACKUP/dotrack"
  [ -d "$OLD_APP_DIR/bundled-plugins" ] && cp -R "$OLD_APP_DIR/bundled-plugins" "$BACKUP/bundled-plugins" || true
  [ -d "$OLD_APP_DIR/defaults" ] && cp -R "$OLD_APP_DIR/defaults" "$BACKUP/defaults" || true
  rollback() {
    log 'Swapping failed; restoring backup'
    [ -f "$BACKUP/dotrack" ] && cp -f "$BACKUP/dotrack" "$OLD_BIN.rb" && chmod 0755 "$OLD_BIN.rb" && mv -f "$OLD_BIN.rb" "$OLD_BIN" || true
    [ -d "$BACKUP/bundled-plugins" ] && rm -rf "$OLD_APP_DIR/bundled-plugins" && cp -R "$BACKUP/bundled-plugins" "$OLD_APP_DIR/bundled-plugins" || true
    [ -d "$BACKUP/defaults" ] && rm -rf "$OLD_APP_DIR/defaults" && cp -R "$BACKUP/defaults" "$OLD_APP_DIR/defaults" || true
  }
  do_swap() {
    cp -f "$STAGED_BIN" "$OLD_BIN.new" || return 1
    chmod 0755 "$OLD_BIN.new" || return 1
    mv -f "$OLD_BIN.new" "$OLD_BIN" || return 1
    for sub in bundled-plugins defaults; do
      if [ -d "$STAGED_ROOT/$sub" ]; then
        rm -rf "$OLD_APP_DIR/.$sub.new" || return 1
        cp -R "$STAGED_ROOT/$sub" "$OLD_APP_DIR/.$sub.new" || return 1
        rm -rf "$OLD_APP_DIR/$sub" || return 1
        mv "$OLD_APP_DIR/.$sub.new" "$OLD_APP_DIR/$sub" || return 1
      fi
    done
  }
  if ! do_swap; then
    rollback
    exit 1
  fi
fi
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
  elif [ "$RESTART_DETACHED" = "1" ]; then
    "$TARGET_BIN" mirror disconnect --agent >>"$LOG" 2>&1 || true
    sleep 1
    "$TARGET_BIN" --profile "$PROFILE" mirror up -b --no-join-code --skip-probe >>"$LOG" 2>&1
  fi
else
  if [ "$RESTART_SERVICE" = "1" ]; then
    systemctl --user restart "$SERVICE_NAME" >>"$LOG" 2>&1
  elif [ "$RESTART_DETACHED" = "1" ]; then
    "$TARGET_BIN" mirror disconnect --agent >>"$LOG" 2>&1 || true
    sleep 1
    "$TARGET_BIN" --profile "$PROFILE" mirror up -b --no-join-code --skip-probe >>"$LOG" 2>&1
  fi
fi
log 'Legacy POSIX update completed.'
rm -rf "$STAGE_DIR" || rm -f "$0" || true
