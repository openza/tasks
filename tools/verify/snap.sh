#!/usr/bin/env bash
set -u
new="$(readlink -f "$1")"; cd "$(dirname "$0")/../.."
CLI=openza-tasks.openza; source tools/verify/cli.sh
sudo apt-get update >/dev/null; sudo apt-get install --yes xvfb jq >/dev/null
Xvfb :99 -ac -screen 0 1440x900x24 >/tmp/xvfb.log 2>&1 & sleep 2
open_app() { DISPLAY=:99 openza-tasks >/tmp/app.log 2>&1 & app=$!; sleep 20; pgrep -f Openza.Tasks.Desktop >/dev/null && echo "RESULT PASS snap: app opens ($1)" || { echo "RESULT FAIL snap: app did not stay open ($1)"; tail -20 /tmp/app.log; fails=1; }; }
close_app() { pkill -f Openza.Tasks.Desktop; wait $app 2>/dev/null; sleep 3; }

for channel in stable edge; do
  sudo snap install openza-tasks --channel=$channel
  from="$(snap list openza-tasks | awk 'NR==2{print $2}')"
  $CLI task add "made with $from" >/dev/null
  mkfifo /tmp/in-$channel; bash </tmp/in-$channel >/tmp/shell.out 2>&1 & shell=$!; exec 3>/tmp/in-$channel
  echo "$CLI --version" >&3; sleep 8
  sudo snap install --dangerous "$new"
  echo "$CLI --version && $CLI task list | grep -q 'made with $from' && echo shell-ok; exit" >&3; exec 3>&-; wait $shell
  grep -q shell-ok /tmp/shell.out && echo "RESULT PASS snap: a shell open during the update from $from still runs the command" || { echo "RESULT FAIL snap: open shell ($from)"; cat /tmp/shell.out; fails=1; }
  has_task "made with $from" "snap: task made with $from is listed after the update"
  cli_check "snap updated from $from, app closed"
  open_app "updated from $from"; cli_check "snap updated from $from, app open"; close_app
  sudo snap remove --purge openza-tasks
  rm -rf "$HOME/snap/openza-tasks"
done
sudo snap install --dangerous "$new"
cli_check "snap fresh install, app closed"
open_app fresh; cli_check "snap fresh install, app open"; close_app
ls -l "$new" | awk '{print "RESULT INFO snap bytes " $5}'
exit $fails
