#!/usr/bin/env bash
set -Eeuo pipefail
trap 'printf "Package repository build failed at line %s: %s\n" "$LINENO" "$BASH_COMMAND" >&2' ERR

packages_dir=""
output_dir=""
gpg_private_key_file=""
gpg_key_id=""
keep_versions="5"

usage() {
  cat <<'EOF' >&2
Usage: build-package-repo.sh --packages-dir <dir> --output-dir <dir> --gpg-private-key <path> [--keep-versions 5]

Builds signed APT and RPM repositories ready to sync to https://packages.openza.org/.
Optional env var: OPENZA_GPG_PASSPHRASE (if the GPG private key has a passphrase).
EOF
  exit 2
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --packages-dir)
      packages_dir="$2"
      shift 2
      ;;
    --output-dir)
      output_dir="$2"
      shift 2
      ;;
    --gpg-private-key)
      gpg_private_key_file="$2"
      shift 2
      ;;
    --keep-versions)
      keep_versions="$2"
      shift 2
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

if [[ -z "$packages_dir" || -z "$output_dir" || -z "$gpg_private_key_file" ]]; then
  usage
fi
if [[ ! -d "$packages_dir" ]]; then
  echo "Packages directory not found: $packages_dir" >&2
  exit 1
fi
if [[ ! -f "$gpg_private_key_file" ]]; then
  echo "GPG private key file not found: $gpg_private_key_file" >&2
  exit 1
fi

for cmd in dpkg-scanpackages apt-ftparchive createrepo_c gpg gzip; do
  command -v "$cmd" >/dev/null 2>&1 || {
    echo "Missing required tool: $cmd" >&2
    exit 2
  }
done

shopt -s nullglob
deb_files=("$packages_dir"/*.deb)
rpm_files=("$packages_dir"/*.rpm)
shopt -u nullglob

if [[ ${#deb_files[@]} -eq 0 ]]; then
  echo "No .deb files found in $packages_dir" >&2
  exit 1
fi
if [[ ${#rpm_files[@]} -eq 0 ]]; then
  echo "No .rpm files found in $packages_dir" >&2
  exit 1
fi

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/openza-repo-build.XXXXXX")"
trap 'rm -rf -- "$work_dir"' EXIT

gnupg_home="$work_dir/gnupg"
mkdir -p "$gnupg_home"
chmod 700 "$gnupg_home"
export GNUPGHOME="$gnupg_home"

gpg_pass_args=()
if [[ -n "${OPENZA_GPG_PASSPHRASE:-}" ]]; then
  pass_file="$work_dir/passphrase"
  printf '%s' "$OPENZA_GPG_PASSPHRASE" > "$pass_file"
  chmod 600 "$pass_file"
  gpg_pass_args=(--pinentry-mode loopback --passphrase-file "$pass_file")
fi

gpg --batch "${gpg_pass_args[@]}" --import "$gpg_private_key_file" >/dev/null 2>&1
gpg_key_id="$(gpg --list-secret-keys --with-colons | awk -F: '$1 == "fpr" { print $10; exit }')"
if [[ -z "$gpg_key_id" ]]; then
  echo "Failed to determine imported GPG key fingerprint." >&2
  exit 1
fi

apt_root="$output_dir/apt"
apt_pool="$apt_root/pool/main/o/openza-tasks"
apt_binary_dir="$apt_root/dists/stable/main/binary-amd64"
rpm_root="$output_dir/rpm/x86_64"
rpm_packages_dir="$rpm_root/packages"

mkdir -p "$apt_pool" "$apt_binary_dir" "$rpm_packages_dir"

# Copy new packages into pool/packages (preserving any existing versions already synced into output_dir)
cp -f "${deb_files[@]}" "$apt_pool/"
cp -f "${rpm_files[@]}" "$rpm_packages_dir/"

# Retain only the newest N versions per format so R2 storage stays compact
prune_old_files() {
  local dir="$1"
  local pattern="$2"
  local keep="$3"
  local files=()
  mapfile -t files < <(find "$dir" -maxdepth 1 -type f -name "$pattern" | sort -V)
  local count="${#files[@]}"
  if (( count > keep )); then
    local remove_count=$(( count - keep ))
    for (( i = 0; i < remove_count; i++ )); do
      rm -f "${files[$i]}"
    done
  fi
}

prune_old_files "$apt_pool" 'openza-tasks_*.deb' "$keep_versions"
prune_old_files "$rpm_packages_dir" 'openza-tasks-*.rpm' "$keep_versions"

# Export public key
gpg --batch --yes --armor --export "$gpg_key_id" > "$output_dir/openza-tasks.gpg"

# Generate APT repository metadata
(
  cd "$apt_root"
  dpkg-scanpackages --multiversion --arch amd64 pool/main > dists/stable/main/binary-amd64/Packages
  gzip -9c dists/stable/main/binary-amd64/Packages > dists/stable/main/binary-amd64/Packages.gz

  apt-ftparchive \
    -o APT::FTPArchive::Release::Origin="Openza" \
    -o APT::FTPArchive::Release::Label="Openza Tasks" \
    -o APT::FTPArchive::Release::Suite="stable" \
    -o APT::FTPArchive::Release::Codename="stable" \
    -o APT::FTPArchive::Release::Architectures="amd64" \
    -o APT::FTPArchive::Release::Components="main" \
    -o APT::FTPArchive::Release::Description="Openza Tasks Linux APT repository" \
    release dists/stable > dists/stable/Release

  gpg --batch --yes "${gpg_pass_args[@]}" --default-key "$gpg_key_id" \
    --digest-algo SHA256 --armor --detach-sign \
    -o dists/stable/Release.gpg dists/stable/Release

  gpg --batch --yes "${gpg_pass_args[@]}" --default-key "$gpg_key_id" \
    --digest-algo SHA256 --clearsign \
    -o dists/stable/InRelease dists/stable/Release
)

# Generate RPM repository metadata
createrepo_c --update --workers 2 "$rpm_root" >/dev/null
gpg --batch --yes "${gpg_pass_args[@]}" --default-key "$gpg_key_id" \
  --digest-algo SHA256 --armor --detach-sign \
  -o "$rpm_root/repodata/repomd.xml.asc" "$rpm_root/repodata/repomd.xml"

# Verify generated signatures against exported public key
verify_gnupg="$work_dir/verify-gnupg"
mkdir -p "$verify_gnupg"
chmod 700 "$verify_gnupg"
GNUPGHOME="$verify_gnupg" gpg --batch --import "$output_dir/openza-tasks.gpg" >/dev/null 2>&1
GNUPGHOME="$verify_gnupg" gpg --batch --verify "$apt_root/dists/stable/Release.gpg" "$apt_root/dists/stable/Release" >/dev/null 2>&1
GNUPGHOME="$verify_gnupg" gpg --batch --verify "$apt_root/dists/stable/InRelease" >/dev/null 2>&1
GNUPGHOME="$verify_gnupg" gpg --batch --verify "$rpm_root/repodata/repomd.xml.asc" "$rpm_root/repodata/repomd.xml" >/dev/null 2>&1

echo "Built and verified signed APT and RPM repositories in $output_dir"
