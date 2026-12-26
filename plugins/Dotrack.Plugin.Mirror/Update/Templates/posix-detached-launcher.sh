script="$1"
if command -v setsid >/dev/null 2>&1; then
  setsid /bin/sh "$script" </dev/null >/dev/null 2>&1 &
elif command -v python3 >/dev/null 2>&1; then
  python3 -c 'import subprocess,sys; subprocess.Popen(["/bin/sh", sys.argv[1]], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True, close_fds=True)' "$script"
elif command -v perl >/dev/null 2>&1; then
  perl -MPOSIX -e 'my $s=shift; my $pid=fork(); exit 0 if $pid; POSIX::setsid(); open(STDIN,"</dev/null"); open(STDOUT,">/dev/null"); open(STDERR,">/dev/null"); exec("/bin/sh", $s);' "$script"
else
  nohup /bin/sh "$script" </dev/null >/dev/null 2>&1 &
fi
