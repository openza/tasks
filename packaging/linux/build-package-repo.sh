#!/usr/bin/env bash
set -Eeuo pipefail
trap 'printf "Package repository build failed at line %s: %s\n" "$LINENO" "$BASH_COMMAND" >&2' ERR

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

packages_dir=""
output_dir=""
existing_repo_dir=""
gpg_private_key_file=""
gpg_public_key_file=""
gpg_key_id=""
keep_versions="5"
allow_overwrite="0"

usage() {
  cat <<'EOF' >&2
Usage: build-package-repo.sh --packages-dir <dir> --output-dir <dir> --gpg-private-key <path> [options]

Options:
  --gpg-public-key <path>    ASCII-armored GPG public key to publish as openza-tasks.asc and
                             verify signatures against (default: packaging/linux/openza-tasks-archive-keyring.asc)
  --existing-repo-dir <dir>  Previously published repo synced from R2; retained packages are
                             cryptographically verified against the public key before indexing
  --keep-versions <n>        Number of newest versions to retain per format (default: 5)
  --allow-overwrite          Allow replacing an already-published package version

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
    --existing-repo-dir)
      existing_repo_dir="$2"
      shift 2
      ;;
    --gpg-private-key)
      gpg_private_key_file="$2"
      shift 2
      ;;
    --gpg-public-key)
      gpg_public_key_file="$2"
      shift 2
      ;;
    --keep-versions)
      keep_versions="$2"
      shift 2
      ;;
    --allow-overwrite)
      allow_overwrite="1"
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
if [[ -z "$gpg_public_key_file" && -f "$script_dir/openza-tasks-archive-keyring.asc" ]]; then
  gpg_public_key_file="$script_dir/openza-tasks-archive-keyring.asc"
fi
if [[ -z "$gpg_public_key_file" || ! -f "$gpg_public_key_file" ]]; then
  echo "GPG public key file not found: ${gpg_public_key_file:-<none>}" >&2
  exit 1
fi

for cmd in dpkg-scanpackages apt-ftparchive createrepo_c gpg gzip python3 rpm zstd; do
  command -v "$cmd" >/dev/null 2>&1 || {
    echo "Missing required tool: $cmd" >&2
    exit 2
  }
done

if [[ -n "$existing_repo_dir" && -d "$existing_repo_dir" ]]; then
  existing_repo_dir="$(cd -- "$existing_repo_dir" && pwd)"
fi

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

# The apps that share this repository. A run publishes one or more of them and keeps the rest.
apps=(openza-tasks openza-reader)
for f in "${deb_files[@]}" "${rpm_files[@]}"; do
  base="$(basename "$f")"
  known=0
  for app in "${apps[@]}"; do
    if [[ "$base" == "${app}_"*.deb || "$base" == "${app}-"*.rpm ]]; then
      known=1
    fi
  done
  if (( known == 0 )); then
    echo "Package does not belong to a known Openza app: $base" >&2
    exit 1
  fi
done

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/openza-repo-build.XXXXXX")"
cleanup() {
  if [[ -d "$work_dir/gnupg" ]]; then
    GNUPGHOME="$work_dir/gnupg" gpgconf --kill gpg-agent >/dev/null 2>&1 || true
  fi
  if [[ -d "$work_dir/verify-gnupg" ]]; then
    GNUPGHOME="$work_dir/verify-gnupg" gpgconf --kill gpg-agent >/dev/null 2>&1 || true
  fi
  rm -rf -- "$work_dir"
}
trap cleanup EXIT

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
apt_pool_root="$apt_root/pool/main/o"
apt_binary_dir="$apt_root/dists/stable/main/binary-amd64"
rpm_root="$output_dir/rpm/x86_64"
rpm_packages_dir="$rpm_root/packages"

mkdir -p "$apt_pool_root" "$apt_binary_dir" "$rpm_packages_dir"

# Publish the committed/supplied armored public key as openza-tasks.asc and verify against it
cp "$gpg_public_key_file" "$output_dir/openza-tasks.asc"

verify_gnupg="$work_dir/verify-gnupg"
mkdir -p "$verify_gnupg"
chmod 700 "$verify_gnupg"
GNUPGHOME="$verify_gnupg" gpg --batch --import "$output_dir/openza-tasks.asc" >/dev/null 2>&1
public_key_fpr="$(GNUPGHOME="$verify_gnupg" gpg --batch --list-keys --with-colons | awk -F: '$1 == "fpr" { print $10; exit }')"
if [[ -z "$public_key_fpr" || "$public_key_fpr" != "$gpg_key_id" ]]; then
  echo "GPG public key fingerprint ($public_key_fpr) does not match private key fingerprint ($gpg_key_id)." >&2
  exit 1
fi

if [[ -n "$existing_repo_dir" && -d "$existing_repo_dir" ]]; then
  shopt -s nullglob
  raw_existing_debs=("$existing_repo_dir"/apt/pool/main/o/*/*.deb)
  raw_existing_rpms=("$existing_repo_dir"/rpm/x86_64/packages/*.rpm)
  shopt -u nullglob

  # When allow_overwrite is enabled, skip retained files that the current run is replacing
  # so a retry after an interrupted upload can recover cleanly.
  existing_debs=()
  for f in "${raw_existing_debs[@]}"; do
    base="$(basename "$f")"
    if [[ "$allow_overwrite" == "1" && -f "$packages_dir/$base" ]]; then
      continue
    fi
    existing_debs+=("$f")
  done

  existing_rpms=()
  for f in "${raw_existing_rpms[@]}"; do
    base="$(basename "$f")"
    if [[ "$allow_overwrite" == "1" && -f "$packages_dir/$base" ]]; then
      continue
    fi
    existing_rpms+=("$f")
  done

  existing_inrelease="$existing_repo_dir/apt/dists/stable/InRelease"
  existing_packages="$existing_repo_dir/apt/dists/stable/main/binary-amd64/Packages"
  if [[ ${#existing_debs[@]} -gt 0 || -f "$existing_inrelease" ]]; then
    if [[ ! -f "$existing_inrelease" ]]; then
      echo "Refusing to index unauthenticated retained .deb files: missing signed InRelease index." >&2
      exit 1
    fi

    # Require a valid cryptographic signature from our signing key (primary or signing subkey) before trusting InRelease
    verify_status="$(GNUPGHOME="$verify_gnupg" gpg --batch --status-fd 1 --verify "$existing_inrelease" 2>/dev/null)"
    awk -v fpr="$gpg_key_id" '$1 == "[GNUPG:]" && $2 == "VALIDSIG" && ($3 == fpr || $12 == fpr) { ok = 1 } END { exit !ok }' <<<"$verify_status" || {
      echo "Retained InRelease is not validly signed by the release signing key." >&2
      exit 1
    }

    verified_release="$work_dir/verified-release"
    GNUPGHOME="$verify_gnupg" gpg --batch --output "$verified_release" --decrypt "$existing_inrelease" >/dev/null 2>&1
  fi

  if [[ ${#existing_debs[@]} -gt 0 || -f "$existing_inrelease" ]]; then
    if [[ ! -f "$existing_packages" ]]; then
      echo "Refusing to index unauthenticated retained .deb files: missing Packages index." >&2
      exit 1
    fi

    verified_debs_list="$work_dir/verified-debs.txt"
    python3 - "$verified_release" "$existing_packages" "$existing_repo_dir/apt" "$packages_dir" "$allow_overwrite" "${existing_debs[@]}" > "$verified_debs_list" <<'PY'
import hashlib
import os
import sys

release_path, packages_path, apt_dir, incoming_dir, allow_overwrite = sys.argv[1:6]
deb_paths = sys.argv[6:]

def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()

expected_packages_sha = None
in_sha256 = False
with open(release_path, "r", encoding="utf-8") as f:
    for line in f:
        if line.startswith("SHA256:"):
            in_sha256 = True
            continue
        if in_sha256:
            if not line.startswith(" "):
                break
            parts = line.strip().split()
            if len(parts) == 3 and parts[2] == "main/binary-amd64/Packages":
                expected_packages_sha = parts[0]
                break

if not expected_packages_sha:
    raise SystemExit("Signed InRelease does not contain a SHA256 entry for main/binary-amd64/Packages.")

actual_packages_sha = sha256_file(packages_path)
if actual_packages_sha != expected_packages_sha:
    raise SystemExit(
        f"Retained Packages index failed SHA256 verification against signed InRelease "
        f"(expected {expected_packages_sha}, got {actual_packages_sha})."
    )

signed_debs = {}
current_filename = None
current_sha = None
with open(packages_path, "r", encoding="utf-8") as f:
    for raw in f:
        line = raw.strip()
        if not line:
            if current_filename and current_sha:
                signed_debs[current_filename] = current_sha
            current_filename = None
            current_sha = None
        elif line.startswith("Filename:"):
            current_filename = line.split(":", 1)[1].strip()
        elif line.startswith("SHA256:"):
            current_sha = line.split(":", 1)[1].strip()
if current_filename and current_sha:
    signed_debs[current_filename] = current_sha

# A package the live index lists but the download lacks would silently vanish for its users.
for rel in signed_debs:
    replaced = allow_overwrite == "1" and os.path.isfile(os.path.join(incoming_dir, os.path.basename(rel)))
    if not replaced and not os.path.isfile(os.path.join(apt_dir, rel)):
        raise SystemExit(f"The published repository lists a .deb that was not downloaded: {rel}")

for deb_path in deb_paths:
    rel = os.path.relpath(deb_path, apt_dir).replace(os.sep, "/")
    expected = signed_debs.get(rel)
    if not expected:
        print(f"Skipping unindexed .deb from existing repo: {rel}", file=sys.stderr)
        continue
    actual = sha256_file(deb_path)
    if actual != expected:
        raise SystemExit(f"Retained .deb failed SHA256 check ({rel}): expected {expected}, got {actual}")
    print(deb_path)
PY

    verified_existing_debs=()
    mapfile -t verified_existing_debs < "$verified_debs_list"
    for existing_deb in "${verified_existing_debs[@]}"; do
      pool_name="$(basename "$(dirname "$existing_deb")")"
      mkdir -p "$apt_pool_root/$pool_name"
      cp -p "$existing_deb" "$apt_pool_root/$pool_name/"
    done
  fi

  prev_rpm_repodata_list="$work_dir/prev-rpm-repodata.txt"
  : > "$prev_rpm_repodata_list"

  existing_repomd="$existing_repo_dir/rpm/x86_64/repodata/repomd.xml"
  existing_repomd_asc="$existing_repo_dir/rpm/x86_64/repodata/repomd.xml.asc"
  if [[ ${#existing_rpms[@]} -gt 0 || ( -f "$existing_repomd" && -f "$existing_repomd_asc" ) ]]; then
    if [[ ! -f "$existing_repomd" || ! -f "$existing_repomd_asc" ]]; then
      echo "Existing RPM pool has .rpm files but is missing signed repodata/repomd.xml(.asc); refusing to index unverified packages." >&2
      exit 1
    fi

    rpm_verify_status="$(GNUPGHOME="$verify_gnupg" gpg --batch --status-fd 1 --verify "$existing_repomd_asc" "$existing_repomd" 2>/dev/null || true)"
    rpm_sig_fpr="$(printf '%s\n' "$rpm_verify_status" | awk '$1 == "[GNUPG:]" && $2 == "VALIDSIG" { print $3; exit }')"
    rpm_sig_primary_fpr="$(printf '%s\n' "$rpm_verify_status" | awk '$1 == "[GNUPG:]" && $2 == "VALIDSIG" { print $12; exit }')"
    if [[ -z "$rpm_sig_fpr" || ( "$rpm_sig_fpr" != "$gpg_key_id" && "$rpm_sig_primary_fpr" != "$gpg_key_id" ) ]]; then
      echo "Retained repomd.xml is not validly signed by the release signing key." >&2
      exit 1
    fi

    verified_rpms_list="$work_dir/verified-rpms.txt"
    python3 - "$existing_repomd" "$existing_repo_dir/rpm/x86_64" "$prev_rpm_repodata_list" "$packages_dir" "$allow_overwrite" "${existing_rpms[@]}" > "$verified_rpms_list" <<'PY'
import gzip
import hashlib
import lzma
import os
import subprocess
import sys
import xml.etree.ElementTree as ET

repomd_path, rpm_dir, prev_repodata_out, incoming_dir, allow_overwrite = sys.argv[1:6]
rpm_paths = sys.argv[6:]

def digest_file(path: str, alg: str) -> str:
    alg_map = {"sha256": "sha256", "sha512": "sha512", "sha1": "sha1", "sha": "sha1", "md5": "md5"}
    h = hashlib.new(alg_map[alg.lower()])
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()

tree = ET.parse(repomd_path)
root = tree.getroot()

primary_href = None
primary_alg = None
primary_checksum = None
prev_repodata_files = []

for data in root.iter():
    if not data.tag.endswith("}data") and data.tag != "data":
        continue
    loc = None
    cs = None
    for child in data:
        if child.tag.endswith("}location") or child.tag == "location":
            loc = child.attrib.get("href")
        elif child.tag.endswith("}checksum") or child.tag == "checksum":
            cs = (child.attrib.get("type", "sha256"), (child.text or "").strip())
    if loc and loc.startswith("repodata/"):
        full_loc = os.path.join(rpm_dir, loc)
        if os.path.isfile(full_loc) and cs:
            if digest_file(full_loc, cs[0]) == cs[1]:
                prev_repodata_files.append(full_loc)
    if data.attrib.get("type") == "primary" and loc and cs:
        primary_href = loc
        primary_alg, primary_checksum = cs

if not primary_href or not primary_checksum:
    raise SystemExit("Signed repomd.xml does not contain a primary metadata entry.")

primary_path = os.path.join(rpm_dir, primary_href)
if not os.path.isfile(primary_path):
    raise SystemExit(f"Primary RPM metadata file missing: {primary_path}")

actual_primary = digest_file(primary_path, primary_alg)
if actual_primary != primary_checksum:
    raise SystemExit(
        f"Retained RPM primary metadata failed checksum verification "
        f"(expected {primary_checksum}, got {actual_primary})."
    )

with open(prev_repodata_out, "w", encoding="utf-8") as f:
    for p in prev_repodata_files:
        f.write(p + "\n")

if primary_path.endswith(".gz"):
    with gzip.open(primary_path, "rb") as f:
        primary_bytes = f.read()
elif primary_path.endswith(".xz"):
    with lzma.open(primary_path, "rb") as f:
        primary_bytes = f.read()
elif primary_path.endswith(".zst"):
    primary_bytes = subprocess.check_output(["zstd", "-dc", primary_path])
else:
    with open(primary_path, "rb") as f:
        primary_bytes = f.read()

primary_root = ET.fromstring(primary_bytes)
signed_rpms = {}
for pkg in primary_root.iter():
    if not pkg.tag.endswith("}package") and pkg.tag != "package":
        continue
    href = None
    pkg_cs = None
    for child in pkg:
        if child.tag.endswith("}location") or child.tag == "location":
            href = child.attrib.get("href")
        elif child.tag.endswith("}checksum") or child.tag == "checksum":
            pkg_cs = (child.attrib.get("type", "sha256"), (child.text or "").strip())
    if href and pkg_cs:
        signed_rpms[href] = pkg_cs

# A package the live index lists but the download lacks would silently vanish for its users.
for rel in signed_rpms:
    replaced = allow_overwrite == "1" and os.path.isfile(os.path.join(incoming_dir, os.path.basename(rel)))
    if not replaced and not os.path.isfile(os.path.join(rpm_dir, rel)):
        raise SystemExit(f"The published repository lists an .rpm that was not downloaded: {rel}")

for rpm_path in rpm_paths:
    rel = os.path.relpath(rpm_path, rpm_dir).replace(os.sep, "/")
    expected = signed_rpms.get(rel)
    if not expected:
        print(f"Skipping unindexed .rpm from existing repo: {rel}", file=sys.stderr)
        continue
    alg, exp_hash = expected
    actual = digest_file(rpm_path, alg)
    if actual != exp_hash:
        raise SystemExit(f"Retained .rpm failed checksum check ({rel}): expected {exp_hash}, got {actual}")
    print(rpm_path)
PY

    verified_existing_rpms=()
    mapfile -t verified_existing_rpms < "$verified_rpms_list"

    if [[ ${#verified_existing_rpms[@]} -gt 0 ]]; then
      rpm_verify_db="$work_dir/rpm-verify-db"
      mkdir -p "$rpm_verify_db"
      rpm --dbpath "$rpm_verify_db" --import "$output_dir/openza-tasks.asc"
      for existing_rpm in "${verified_existing_rpms[@]}"; do
        rpm_check_out="$(rpm --dbpath "$rpm_verify_db" -K "$existing_rpm")"
        rpm_check_status="${rpm_check_out##*: }"
        rpm_sig="$(rpm --dbpath "$rpm_verify_db" -qp --qf '%|RSAHEADER?{%{RSAHEADER:pgpsig}}:{}|%|DSAHEADER?{%{DSAHEADER:pgpsig}}:{}|%|SIGPGP?{%{SIGPGP:pgpsig}}:{}|%|SIGGPG?{%{SIGGPG:pgpsig}}:{}|' "$existing_rpm" 2>/dev/null)"
        if [[ "$rpm_check_status" != "digests signatures OK" || -z "$rpm_sig" ]]; then
          echo "Retained .rpm failed GPG signature verification: $existing_rpm" >&2
          exit 1
        fi
        cp -p "$existing_rpm" "$rpm_packages_dir/"
      done
    fi
  fi
fi

# Prevent accidental overwrite of already-published versions unless explicitly allowed
if [[ "$allow_overwrite" != "1" ]]; then
  for f in "${deb_files[@]}"; do
    base="$(basename "$f")"
    if [[ -f "$apt_pool_root/${base%%_*}/$base" ]]; then
      echo "Version already published in APT pool ($base). Re-run with --allow-overwrite to replace it." >&2
      exit 1
    fi
  done
  for f in "${rpm_files[@]}"; do
    base="$(basename "$f")"
    if [[ -f "$rpm_packages_dir/$base" ]]; then
      echo "Version already published in RPM pool ($base). Re-run with --allow-overwrite to replace it." >&2
      exit 1
    fi
  done
fi

for f in "${deb_files[@]}"; do
  base="$(basename "$f")"
  mkdir -p "$apt_pool_root/${base%%_*}"
  cp -f "$f" "$apt_pool_root/${base%%_*}/"
done
cp -f "${rpm_files[@]}" "$rpm_packages_dir/"

# Retain only the newest N versions per format so R2 storage stays compact,
# while never pruning packages being published in the current run.
prune_old_files() {
  local dir="$1"
  local pattern="$2"
  local keep="$3"
  shift 3
  local protected_paths=("$@")
  local files=()
  mapfile -t files < <(find "$dir" -maxdepth 1 -type f -name "$pattern" | sort -V)
  local count="${#files[@]}"
  if (( count > keep )); then
    local remove_target=$(( count - keep ))
    local removed=0
    local candidate base prot prot_base skip
    for candidate in "${files[@]}"; do
      if (( removed >= remove_target )); then
        break
      fi
      base="$(basename "$candidate")"
      skip=0
      for prot in "${protected_paths[@]}"; do
        prot_base="$(basename "$prot")"
        if [[ "$base" == "$prot_base" ]]; then
          skip=1
          break
        fi
      done
      if (( skip == 0 )); then
        rm -f "$candidate"
        removed=$(( removed + 1 ))
      fi
    done
  fi
}

# Each app keeps its own newest versions, so releasing one never pushes out another.
for app in "${apps[@]}"; do
  if [[ -d "$apt_pool_root/$app" ]]; then
    prune_old_files "$apt_pool_root/$app" "${app}_*.deb" "$keep_versions" "${deb_files[@]}"
  fi
  prune_old_files "$rpm_packages_dir" "${app}-*.rpm" "$keep_versions" "${rpm_files[@]}"
done

# Generate APT repository metadata (with Acquire-By-Hash for all listed Release hashes)
(
  cd "$apt_root"
  dpkg-scanpackages --multiversion --arch amd64 pool/main > dists/stable/main/binary-amd64/Packages
  gzip -9c dists/stable/main/binary-amd64/Packages > dists/stable/main/binary-amd64/Packages.gz

  # Do not change Origin or Label: apt stops updating until each user confirms the change.
  apt-ftparchive \
    -o APT::FTPArchive::Release::Origin="Openza" \
    -o APT::FTPArchive::Release::Label="Openza Tasks" \
    -o APT::FTPArchive::Release::Suite="stable" \
    -o APT::FTPArchive::Release::Codename="stable" \
    -o APT::FTPArchive::Release::Architectures="amd64" \
    -o APT::FTPArchive::Release::Components="main" \
    -o APT::FTPArchive::Release::Description="Openza Linux APT repository" \
    -o APT::FTPArchive::Release::Acquire-By-Hash="yes" \
    release dists/stable > dists/stable/Release

  by_hash_base="dists/stable/main/binary-amd64/by-hash"
  mkdir -p "$by_hash_base/MD5Sum" "$by_hash_base/SHA1" "$by_hash_base/SHA256" "$by_hash_base/SHA512"
  for idx in dists/stable/main/binary-amd64/Packages dists/stable/main/binary-amd64/Packages.gz; do
    cp -f "$idx" "$by_hash_base/MD5Sum/$(md5sum "$idx" | awk '{ print $1 }')"
    cp -f "$idx" "$by_hash_base/SHA1/$(sha1sum "$idx" | awk '{ print $1 }')"
    cp -f "$idx" "$by_hash_base/SHA256/$(sha256sum "$idx" | awk '{ print $1 }')"
    cp -f "$idx" "$by_hash_base/SHA512/$(sha512sum "$idx" | awk '{ print $1 }')"
  done

  # Retain the previous generation's signed by-hash files for one publish cycle so in-flight clients never 404.
  if [[ -n "${verified_release:-}" && -f "${verified_release:-}" && -d "$existing_repo_dir/apt/$by_hash_base" ]]; then
    python3 - "$verified_release" "$existing_repo_dir/apt/$by_hash_base" "$by_hash_base" <<'PY'
import os
import shutil
import sys

rel_path, src_base, dst_base = sys.argv[1:4]
valid_sections = {"MD5Sum", "SHA1", "SHA256", "SHA512"}
section = None
with open(rel_path, "r", encoding="utf-8") as f:
    for line in f:
        stripped = line.strip()
        if not line.startswith(" ") and stripped.endswith(":"):
            cand = stripped[:-1]
            section = cand if cand in valid_sections else None
            continue
        if section and line.startswith(" "):
            parts = stripped.split()
            if len(parts) == 3 and parts[2] in ("main/binary-amd64/Packages", "main/binary-amd64/Packages.gz"):
                src = os.path.join(src_base, section, parts[0])
                dst = os.path.join(dst_base, section, parts[0])
                if os.path.isfile(src) and not os.path.exists(dst):
                    os.makedirs(os.path.dirname(dst), exist_ok=True)
                    shutil.copy2(src, dst)
PY
  fi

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

# Retain the previous generation's verified hashed RPM repodata files for one publish cycle.
if [[ -n "${prev_rpm_repodata_list:-}" && -s "${prev_rpm_repodata_list:-}" ]]; then
  while IFS= read -r prev_file; do
    [[ -n "$prev_file" && -f "$prev_file" ]] || continue
    prev_base="$(basename "$prev_file")"
    if [[ "$prev_base" != "repomd.xml" && "$prev_base" != "repomd.xml.asc" && ! -e "$rpm_root/repodata/$prev_base" ]]; then
      cp -p "$prev_file" "$rpm_root/repodata/$prev_base"
    fi
  done < "$prev_rpm_repodata_list"
fi

# Verify generated signatures against exported public key
GNUPGHOME="$verify_gnupg" gpg --batch --verify "$apt_root/dists/stable/Release.gpg" "$apt_root/dists/stable/Release" >/dev/null 2>&1
GNUPGHOME="$verify_gnupg" gpg --batch --verify "$apt_root/dists/stable/InRelease" >/dev/null 2>&1
GNUPGHOME="$verify_gnupg" gpg --batch --verify "$rpm_root/repodata/repomd.xml.asc" "$rpm_root/repodata/repomd.xml" >/dev/null 2>&1

echo "Built and verified signed APT and RPM repositories in $output_dir"
