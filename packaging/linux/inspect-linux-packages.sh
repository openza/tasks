#!/usr/bin/env bash
set -Eeuo pipefail
trap 'printf "Linux package inspection failed at line %s: %s\n" "$LINENO" "$BASH_COMMAND" >&2' ERR

deb_path=""
rpm_path=""
expected_channel="Production"
require_keyring="0"
require_rpm_signature="0"

usage() {
  cat <<'EOF' >&2
Usage: inspect-linux-packages.sh --deb <file.deb> --rpm <file.rpm> [--channel Production] [--require-keyring] [--require-rpm-signature]
EOF
  exit 2
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --deb)
      deb_path="$2"
      shift 2
      ;;
    --rpm)
      rpm_path="$2"
      shift 2
      ;;
    --channel)
      expected_channel="$2"
      shift 2
      ;;
    --require-keyring)
      require_keyring="1"
      shift
      ;;
    --require-rpm-signature)
      require_rpm_signature="1"
      shift
      ;;
    -h|--help)
      usage
      ;;
    *)
      echo "Unknown argument: $1" >&2
      usage
      ;;
  esac
done

if [[ -z "$deb_path" || -z "$rpm_path" ]]; then
  usage
fi
if [[ ! -f "$deb_path" ]]; then
  echo "DEB package not found: $deb_path" >&2
  exit 1
fi
if [[ ! -f "$rpm_path" ]]; then
  echo "RPM package not found: $rpm_path" >&2
  exit 1
fi

command -v dpkg-deb >/dev/null 2>&1 || {
  echo "dpkg-deb is required to inspect .deb packages." >&2
  exit 2
}

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/openza-linux-inspect.XXXXXX")"
trap 'rm -rf -- "$work_dir"' EXIT

verify_common_tree() {
  local root="$1"
  local label="$2"

  test -x "$root/opt/openza-tasks/desktop/Openza.Tasks.Desktop"
  test -x "$root/opt/openza-tasks/cli/openza"
  test -x "$root/usr/bin/openza-tasks"
  test -x "$root/usr/bin/openza"
  test -f "$root/usr/share/applications/openza-tasks.desktop"
  test -f "$root/usr/share/icons/hicolor/512x512/apps/openza-tasks.png"
  test -f "$root/usr/share/metainfo/com.openza.Tasks.metainfo.xml"
  test ! -e "$root/opt/openza-tasks/desktop/PersonalCloudArtifact"

  test "$(tr -d '\r\n' < "$root/opt/openza-tasks/desktop/.openza-channel")" = "$expected_channel"
  test "$(tr -d '\r\n' < "$root/opt/openza-tasks/cli/.openza-channel")" = "$expected_channel"

  if find "$root" -type f \( \
    -iname '*.db' -o \
    -iname '*.sqlite' -o \
    -iname '*.sqlite3' -o \
    -iname '*.pfx' -o \
    -iname '*.cer' -o \
    -iname '.env' -o \
    -iname '.env.*' -o \
    -iname '*.log' \
  \) -print -quit | grep -q .; then
    echo "The $label package contains a prohibited private or generated file." >&2
    exit 1
  fi
}

# Inspect DEB
deb_root="$work_dir/deb"
mkdir -p "$deb_root"
dpkg-deb -x "$deb_path" "$deb_root"

deb_control="$(dpkg-deb -f "$deb_path")"
grep -Fqx 'Package: openza-tasks' <<<"$deb_control"
grep -Fqx 'Architecture: amd64' <<<"$deb_control"
deb_depends="$(awk '/^Depends:/ { print }' <<<"$deb_control")"
deb_recommends="$(awk '/^Recommends:/ { print }' <<<"$deb_control")"
grep -Fq 'libsecret-tools' <<<"$deb_depends"
if grep -Fq 'libicu' <<<"$deb_depends"; then
  echo "DEB Depends must not hard-require versioned libicu packages: $deb_depends" >&2
  exit 1
fi
grep -Fq 'libicu78' <<<"$deb_recommends"
grep -Fq 'libicu74' <<<"$deb_recommends"
verify_common_tree "$deb_root" "DEB"

if [[ "$require_keyring" == "1" ]]; then
  test -s "$deb_root/usr/share/keyrings/openza-tasks-archive-keyring.gpg"
fi

# Inspect RPM
rpm_root="$work_dir/rpm"
mkdir -p "$rpm_root"
if command -v bsdtar >/dev/null 2>&1; then
  bsdtar -xf "$rpm_path" -C "$rpm_root"
elif command -v rpm2cpio >/dev/null 2>&1 && command -v cpio >/dev/null 2>&1; then
  (cd "$rpm_root" && rpm2cpio "$rpm_path" | cpio -idmu --quiet)
else
  echo "Either bsdtar or rpm2cpio+cpio is required to inspect .rpm packages." >&2
  exit 2
fi

verify_common_tree "$rpm_root" "RPM"

if [[ "$require_keyring" == "1" ]]; then
  test -s "$rpm_root/etc/pki/rpm-gpg/RPM-GPG-KEY-openza-tasks"
  if command -v gpg >/dev/null 2>&1; then
    deb_key_fpr="$(gpg --batch --show-keys --with-colons "$deb_root/usr/share/keyrings/openza-tasks-archive-keyring.gpg" | awk -F: '$1 == "fpr" { print $10; exit }')"
    rpm_key_fpr="$(gpg --batch --show-keys --with-colons "$rpm_root/etc/pki/rpm-gpg/RPM-GPG-KEY-openza-tasks" | awk -F: '$1 == "fpr" { print $10; exit }')"
    test -n "$deb_key_fpr"
    test "$deb_key_fpr" = "$rpm_key_fpr"
  fi
fi

if command -v rpm >/dev/null 2>&1; then
  rpm_name="$(rpm --nosignature -qp --qf '%{NAME}' "$rpm_path" 2>/dev/null)"
  rpm_arch="$(rpm --nosignature -qp --qf '%{ARCH}' "$rpm_path" 2>/dev/null)"
  rpm_deps="$(rpm --nosignature -qpR "$rpm_path" 2>/dev/null)"
  test "$rpm_name" = "openza-tasks"
  test "$rpm_arch" = "x86_64"
  grep -Fq 'libsecret' <<<"$rpm_deps"
  grep -Fq 'libicu' <<<"$rpm_deps"

  if [[ "$require_keyring" == "1" || "$require_rpm_signature" == "1" ]]; then
    rpm_db="$work_dir/rpmdb"
    mkdir -p "$rpm_db"
    rpm_sig="$(rpm --dbpath "$rpm_db" -qp --qf '%|RSAHEADER?{%{RSAHEADER:pgpsig}}:{}|%|DSAHEADER?{%{DSAHEADER:pgpsig}}:{}|%|SIGPGP?{%{SIGPGP:pgpsig}}:{}|%|SIGGPG?{%{SIGGPG:pgpsig}}:{}|' "$rpm_path" 2>/dev/null)"
    if [[ "$require_rpm_signature" == "1" ]]; then
      test -n "$rpm_sig"
    fi
    if [[ -n "$rpm_sig" ]]; then
      test -s "$rpm_root/etc/pki/rpm-gpg/RPM-GPG-KEY-openza-tasks"
      rpm --dbpath "$rpm_db" --import "$rpm_root/etc/pki/rpm-gpg/RPM-GPG-KEY-openza-tasks"
      rpm_check_out="$(rpm --dbpath "$rpm_db" -K "$rpm_path")"
      rpm_check_status="${rpm_check_out##*: }"
      test "$rpm_check_status" = "digests signatures OK"
    fi
  fi
fi

echo "Inspected DEB and RPM packages successfully ($expected_channel channel, desktop + CLI + metadata verified)."
