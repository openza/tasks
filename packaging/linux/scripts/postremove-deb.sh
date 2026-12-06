#!/bin/sh
set -eu

sources_file="/etc/apt/sources.list.d/openza-tasks.sources"
if [ "${1:-}" = "remove" ] || [ "${1:-}" = "purge" ]; then
  if [ -f "$sources_file" ] && grep -Fq '# Managed by openza-tasks package' "$sources_file" 2>/dev/null; then
    rm -f "$sources_file"
  fi
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi

if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
