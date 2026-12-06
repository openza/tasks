#!/bin/sh
set -eu

if [ "${1:-}" = "remove" ] || [ "${1:-}" = "purge" ]; then
  rm -f /etc/apt/sources.list.d/openza-tasks.sources
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi

if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
