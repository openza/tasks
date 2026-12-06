#!/bin/sh
set -eu

if [ "${1:-0}" -eq 0 ]; then
  rm -f /etc/yum.repos.d/openza-tasks.repo
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi

if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
