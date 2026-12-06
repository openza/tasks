#!/bin/sh
set -eu

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi

if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi

keyfile="/etc/pki/rpm-gpg/RPM-GPG-KEY-openza-tasks"
repo_file="/etc/yum.repos.d/openza-tasks.repo"

has_existing_rpm_repo() {
  for f in /etc/yum.repos.d/*.repo; do
    [ -f "$f" ] || continue
    if grep -Eq '^[[:space:]]*[^#]*packages\.openza\.org/rpm' "$f" 2>/dev/null; then
      return 0
    fi
  done
  return 1
}

if [ -f "$keyfile" ] \
  && [ "${OPENZA_SKIP_REPO_SETUP:-0}" != "1" ] \
  && [ ! -f /etc/default/openza-tasks-no-repo ] \
  && [ -d /etc/yum.repos.d ] \
  && [ ! -f "$repo_file" ] \
  && ! has_existing_rpm_repo; then
  cat >"$repo_file" <<'EOF'
# Managed by openza-tasks package
[openza-tasks]
name=Openza Tasks
baseurl=https://packages.openza.org/rpm/x86_64
enabled=1
gpgcheck=1
repo_gpgcheck=1
gpgkey=file:///etc/pki/rpm-gpg/RPM-GPG-KEY-openza-tasks
EOF
  chmod 0644 "$repo_file"
fi
