#!/bin/sh
set -u
LOG={{LOG_PATH}}
PLIST={{PLIST_PATH}}
LABEL={{SERVICE_LABEL}}
SELF={{SCRIPT_PATH}}
STATE={{STATE_FILE_PATH}}
sleep 2
UID_NUM=$(id -u)
launchctl bootout "gui/$UID_NUM" "$PLIST" >>"$LOG" 2>&1 || true
sleep 1
if launchctl bootstrap "gui/$UID_NUM" "$PLIST" >>"$LOG" 2>&1; then
  launchctl kickstart -k "gui/$UID_NUM/$LABEL" >>"$LOG" 2>&1 || true
else
  launchctl unload -w "$PLIST" >>"$LOG" 2>&1 || true
  launchctl load -w "$PLIST" >>"$LOG" 2>&1 || true
fi
if [ -f "$STATE" ] && command -v python3 >/dev/null 2>&1; then
  python3 -c 'import datetime,json,os,sys; p=sys.argv[1]; tmp=p+".tmp"; f=open(p,encoding="utf-8"); d=json.load(f); f.close(); now=datetime.datetime.now(datetime.timezone.utc).isoformat().replace("+00:00","Z"); d["stage"]="completed"; d["updatedAtUtc"]=now; d["completedAtUtc"]=now; o=open(tmp,"w",encoding="utf-8"); json.dump(d,o,indent=2); o.close(); os.replace(tmp,p)' "$STATE" >>"$LOG" 2>&1 || true
fi
rm -f "$SELF"
