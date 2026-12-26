#!/usr/bin/env bash
# deb (on the runner) or rpm (in a Fedora container): upgrade from 2.0.0, then a fresh install.
set -u
kind="$1"; cd "$(dirname "$0")/../.."
if [ "$kind" = deb ]; then
  S=sudo; install() { sudo apt-get install --yes "$@" >/dev/null; }; remove() { sudo apt-get purge --yes openza-tasks >/dev/null; rm -rf "$HOME/.local/share/Openza"; }
  old="$PWD/$(ls pk/old/*.deb)"; new="$PWD/$(ls pk/new/*.deb)"
else
  S=; dnf install -y jq xorg-x11-server-Xvfb libicu >/dev/null; install() { dnf install -y --nogpgcheck "$@" >/dev/null; }; remove() { dnf remove -y openza-tasks >/dev/null; rm -rf "$HOME/.local/share/Openza"; }
  old="$PWD/$(ls pk/old/*.rpm)"; new="$PWD/$(ls pk/new/*.rpm)"
fi
CLI=openza; source tools/verify/cli.sh
# A desktop login always has this folder; a bare CI container does not.
mkdir -p "$HOME/.local/share"
Xvfb :99 -ac -screen 0 1440x900x24 >/tmp/xvfb.log 2>&1 & sleep 2
open_app() { DISPLAY=:99 openza-tasks >/tmp/app.log 2>&1 & app=$!; sleep 12; kill -0 $app 2>/dev/null && echo "RESULT PASS $kind: app opens ($1)" || { echo "RESULT FAIL $kind: app did not stay open ($1)"; tail -20 /tmp/app.log; fails=1; }; }
close_app() { kill $app 2>/dev/null; wait $app 2>/dev/null; sleep 2; }

install "$old"
openza task add "made with 2.0.0" >/dev/null
# A shell that is already open and has already run openza, kept across the upgrade.
mkfifo /tmp/in; bash </tmp/in >/tmp/shell.out 2>&1 & shell=$!; exec 3>/tmp/in
echo 'openza --version; echo before-done' >&3; sleep 5
install "$new"
echo 'openza --version && openza task list | grep -q "made with 2.0.0" && echo shell-ok; exit' >&3; exec 3>&-; wait $shell
grep -q shell-ok /tmp/shell.out && echo "RESULT PASS $kind: a shell open during the upgrade still runs openza" || { echo "RESULT FAIL $kind: open shell"; cat /tmp/shell.out; fails=1; }
[ ! -e /opt/openza-tasks/cli ] && [ ! -e /opt/openza-tasks/desktop ] && echo "RESULT PASS $kind: old folders removed by the upgrade" || { echo "RESULT FAIL $kind: old folders left"; fails=1; }
has_task "made with 2.0.0" "$kind: task made with 2.0.0 is listed after the upgrade"
cli_check "$kind upgraded, app closed"
open_app upgraded; cli_check "$kind upgraded, app open"; close_app
remove
install "$new"
cli_check "$kind fresh install, app closed"
open_app fresh; cli_check "$kind fresh install, app open"; close_app
du -sb /opt/openza-tasks | sed "s/^/RESULT INFO $kind installed bytes /"
ls -l "$new" | awk -v k="$kind" '{print "RESULT INFO " k " package bytes " $5}'
exit $fails
