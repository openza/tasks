#!/bin/sh
set -eu

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi

if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi

keyring="/usr/share/keyrings/openza-tasks-archive-keyring.gpg"
sources_file="/etc/apt/sources.list.d/openza-tasks.sources"

has_existing_apt_source() {
  for f in /etc/apt/sources.list /etc/apt/sources.list.d/*.list /etc/apt/sources.list.d/*.sources; do
    [ -f "$f" ] || continue
    if grep -Eq '^[[:space:]]*[^#]*packages\.openza\.org/apt' "$f" 2>/dev/null; then
      return 0
    fi
  done
  return 1
}

if [ -f "$keyring" ] \
  && [ "${OPENZA_SKIP_REPO_SETUP:-0}" != "1" ] \
  && [ ! -f /etc/default/openza-tasks-no-repo ] \
  && [ -d /etc/apt/sources.list.d ] \
  && [ ! -f "$sources_file" ] \
  && ! has_existing_apt_source; then
  cat >"$sources_file" <<'EOF'
# Managed by openza-tasks package
Types: deb
URIs: https://packages.openza.org/apt
Suites: stable
Components: main
Architectures: amd64
Signed-By: /usr/share/keyrings/openza-tasks-archive-keyring.gpg
EOF
  chmod 0644 "$sources_file"
fi
