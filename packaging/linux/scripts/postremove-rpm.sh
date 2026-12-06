#!/bin/sh
set -eu

repo_file="/etc/yum.repos.d/openza-tasks.repo"
if [ "${1:-0}" -eq 0 ]; then
  if [ -f "$repo_file" ] && grep -Fq '# Managed by openza-tasks package' "$repo_file" 2>/dev/null; then
    rm -f "$repo_file"
  fi
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi

if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
