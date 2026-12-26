#!/bin/sh
# {{MANAGED_MARKER}}
set -eu
DOTRACK_BIN={{DOTRACK_EXE}}
if [ "$#" -eq 0 ] || [ "$1" = "-h" ] || [ "$1" = "--help" ]; then
  exec "$DOTRACK_BIN" mirror --help
fi
first="$1"
case "$first" in
  {{SUBCOMMANDS_PATTERN}})
    exec "$DOTRACK_BIN" mirror "$@"
    ;;
  @?*)
    target="${first#@}"
    shift
    if [ "$#" -eq 0 ]; then
      exec "$DOTRACK_BIN" mirror exec -t "$target"
    else
      exec "$DOTRACK_BIN" mirror exec -t "$target" -- "$@"
    fi
    ;;
  *)
    exec "$DOTRACK_BIN" mirror exec -- "$@"
    ;;
esac
