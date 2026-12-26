#!/bin/sh
set -u
LOG={{LOG_PATH}}
BIN={{HOST_BIN}}
PROFILE={{PROFILE}}
SELF={{SCRIPT_PATH}}
STATE={{STATE_FILE_PATH}}
{{DOTRACK_HOME_BLOCK}}sleep 2
{{KILL_OLD_PID_BLOCK}}"$BIN" --profile "$PROFILE" mirror up -b --no-join-code --skip-probe >>"$LOG" 2>&1
if [ -f "$STATE" ] && command -v python3 >/dev/null 2>&1; then
  python3 -c 'import datetime,json,os,sys; p=sys.argv[1]; tmp=p+".tmp"; f=open(p,encoding="utf-8"); d=json.load(f); f.close(); now=datetime.datetime.now(datetime.timezone.utc).isoformat().replace("+00:00","Z"); d["stage"]="completed"; d["updatedAtUtc"]=now; d["completedAtUtc"]=now; o=open(tmp,"w",encoding="utf-8"); json.dump(d,o,indent=2); o.close(); os.replace(tmp,p)' "$STATE" >>"$LOG" 2>&1 || true
fi
rm -f "$SELF"
