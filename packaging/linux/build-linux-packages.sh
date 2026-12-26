#!/usr/bin/env bash
set -Eeuo pipefail
trap 'printf "Linux package build failed at line %s: %s\n" "$LINENO" "$BASH_COMMAND" >&2' ERR

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$script_dir/../.." && pwd)"

output_dir="$repo_root/artifacts/linux"
version=""
gpg_public_key=""
gpg_private_key=""
skip_publish="0"
prebuilt_stage_dir=""
stage_only_dir=""

usage() {
  cat <<'EOF' >&2
Usage: build-linux-packages.sh [options]

Options:
  --output-dir <dir>         Output directory (default: artifacts/linux)
  --version <ver>            Package version (default: from Directory.Build.props)
  --gpg-public-key <path>    ASCII-armored GPG public key to embed for auto-updates
                             (default: packaging/linux/openza-tasks-archive-keyring.asc if present)
  --gpg-private-key <path>   GPG private key file for signing the RPM package
  --prebuilt-stage-dir <dir> Reuse an already-published stage directory instead of running dotnet publish
  --stage-only <dir>         Publish and stage binaries into <dir> and exit without packaging or signing
EOF
  exit 2
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --output-dir)
      output_dir="$2"
      shift 2
      ;;
    --version)
      version="$2"
      shift 2
      ;;
    --gpg-public-key)
      gpg_public_key="$2"
      shift 2
      ;;
    --gpg-private-key)
      gpg_private_key="$2"
      shift 2
      ;;
    --prebuilt-stage-dir)
      prebuilt_stage_dir="$2"
      skip_publish="1"
      shift 2
      ;;
    --stage-only)
      stage_only_dir="$2"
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

if [[ -z "$version" ]]; then
  version="$(sed -n "s|.*<Version[^>]*>\([^<]*\)</Version>.*|\1|p" "$repo_root/Directory.Build.props" | head -n 1)"
fi

if [[ -z "$version" ]]; then
  echo "Could not determine Openza Tasks version from Directory.Build.props." >&2
  exit 1
fi

if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][0-9A-Za-z.-]+)?$ ]]; then
  echo "Invalid Openza Tasks package version: $version" >&2
  exit 1
fi

if [[ -z "$gpg_public_key" && -f "$script_dir/openza-tasks-archive-keyring.asc" ]]; then
  gpg_public_key="$script_dir/openza-tasks-archive-keyring.asc"
fi

if [[ -z "$stage_only_dir" ]]; then
  command -v nfpm >/dev/null 2>&1 || {
    echo "nfpm is required to build .deb and .rpm packages." >&2
    exit 2
  }
fi

if [[ "$skip_publish" != "1" ]]; then
  command -v dotnet >/dev/null 2>&1 || {
    echo "dotnet SDK is required to publish Openza Tasks." >&2
    exit 2
  }
fi

if command -v desktop-file-validate >/dev/null 2>&1; then
  desktop-file-validate "$script_dir/openza-tasks.desktop"
fi

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/openza-linux-pkg.XXXXXX")"
cleanup() {
  if [[ -d "$work_dir/rpmsign-gnupg" ]]; then
    GNUPGHOME="$work_dir/rpmsign-gnupg" gpgconf --kill gpg-agent >/dev/null 2>&1 || true
  fi
  rm -rf -- "$work_dir"
}
trap cleanup EXIT

stage_dir="$work_dir/stage"
if [[ "$skip_publish" == "1" ]]; then
  stage_dir="$prebuilt_stage_dir"
else
  desktop_out="$work_dir/publish-desktop"
  cli_out="$work_dir/publish-cli"

  dotnet publish "$repo_root/src/Openza.Tasks.Desktop/Openza.Tasks.Desktop.Package.csproj" \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -o "$desktop_out" \
    -p:OpenzaPackagingProfile=Production \
    -p:Version="$version" \
    -p:InformationalVersion="$version" \
    -p:DebugType=None \
    -p:DebugSymbols=false

  dotnet publish "$repo_root/src/Openza.Tasks.Cli/Openza.Tasks.Cli.Package.csproj" \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -o "$cli_out" \
    -p:OpenzaPackagingProfile=Production \
    -p:Version="$version" \
    -p:InformationalVersion="$version" \
    -p:DebugType=None \
    -p:DebugSymbols=false

  if [[ -n "$stage_only_dir" ]]; then
    stage_dir="$stage_only_dir"
  fi
  # One folder for the app and the command line, so the runtime is installed once.
  app_dir="$stage_dir/opt/openza-tasks/app"
  mkdir -p "$app_dir"
  cp -R "$desktop_out/." "$app_dir/"
  while IFS= read -r -d '' file; do
    target="$app_dir/${file#"$cli_out/"}"
    if [[ ! -e "$target" ]]; then
      install -D -m 0644 "$file" "$target"
    elif ! cmp -s "$file" "$target"; then
      echo "The app and the command line publish different copies of ${file#"$cli_out/"}." >&2
      exit 1
    fi
  done < <(find "$cli_out" -type f -print0)
  find "$app_dir" -type d -exec chmod 0755 {} +
  find "$app_dir" -type f -exec chmod 0644 {} +
  for executable in Openza.Tasks.Desktop openza createdump; do
    chmod 0755 "$app_dir/$executable"
  done
  if [[ -n "$stage_only_dir" ]]; then
    echo "Staged Linux binaries in $stage_dir (version $version)."
    exit 0
  fi
fi

deb_config="$work_dir/nfpm-deb.yaml"
rpm_config="$work_dir/nfpm-rpm.yaml"
python3 - "$script_dir/nfpm.yaml" "$deb_config" "$rpm_config" "$version" "$stage_dir" "$repo_root" <<'PY'
import sys

src_path, deb_path, rpm_path, version, stage_dir, repo_root = sys.argv[1:7]
with open(src_path, "r", encoding="utf-8") as f:
    text = f.read()

text = text.replace("${OPENZA_VERSION}", version)
text = text.replace("${OPENZA_STAGE_DIR}", stage_dir)
text = text.replace("${OPENZA_REPO_ROOT}", repo_root)

for out_path in (deb_path, rpm_path):
    with open(out_path, "w", encoding="utf-8") as f:
        f.write(text)
PY

if [[ -n "$gpg_public_key" ]]; then
  if [[ ! -f "$gpg_public_key" ]]; then
    echo "GPG public key not found: $gpg_public_key" >&2
    exit 1
  fi
  command -v gpg >/dev/null 2>&1 || {
    echo "gpg is required to dearmor the public keyring." >&2
    exit 2
  }
  mkdir -p "$work_dir/keyring"
  gpg --batch --yes --dearmor -o "$work_dir/keyring/openza-tasks-archive-keyring.gpg" "$gpg_public_key"
  cp "$gpg_public_key" "$work_dir/keyring/RPM-GPG-KEY-openza-tasks"

  python3 - "$deb_config" "$rpm_config" "$work_dir/keyring/openza-tasks-archive-keyring.gpg" "$work_dir/keyring/RPM-GPG-KEY-openza-tasks" <<'PY'
import sys

deb_cfg, rpm_cfg, deb_key, rpm_key = sys.argv[1:5]
marker = "\noverrides:\n"

def append_content(cfg_path: str, src: str, dst: str) -> None:
    with open(cfg_path, "r", encoding="utf-8") as f:
        text = f.read()
    if marker not in text:
        raise SystemExit(f"Unexpected nfpm.yaml structure in {cfg_path}: missing overrides section.")
    entry = (
        f"  - src: \"{src}\"\n"
        f"    dst: {dst}\n"
        f"    file_info:\n"
        f"      mode: 0644\n"
    )
    text = text.replace(marker, "\n" + entry + marker, 1)
    with open(cfg_path, "w", encoding="utf-8") as f:
        f.write(text)

append_content(deb_cfg, deb_key, "/usr/share/keyrings/openza-tasks-archive-keyring.gpg")
append_content(rpm_cfg, rpm_key, "/etc/pki/rpm-gpg/RPM-GPG-KEY-openza-tasks")
PY
fi

mkdir -p "$output_dir"
deb_name="openza-tasks_${version}_amd64.deb"
rpm_name="openza-tasks-${version}-1.x86_64.rpm"
deb_path="$output_dir/$deb_name"
rpm_path="$output_dir/$rpm_name"

nfpm package --config "$deb_config" --packager deb --target "$deb_path"
nfpm package --config "$rpm_config" --packager rpm --target "$rpm_path"

if [[ -n "$gpg_private_key" ]]; then
  if [[ ! -f "$gpg_private_key" ]]; then
    echo "GPG private key not found: $gpg_private_key" >&2
    exit 1
  fi
  command -v rpmsign >/dev/null 2>&1 || {
    echo "rpmsign is required to sign the RPM package." >&2
    exit 2
  }
  command -v gpg >/dev/null 2>&1 || {
    echo "gpg is required to sign the RPM package." >&2
    exit 2
  }

  sign_gnupg="$work_dir/rpmsign-gnupg"
  mkdir -p "$sign_gnupg"
  chmod 700 "$sign_gnupg"

  gpg_wrapper="$work_dir/gpg-wrapper.sh"
  if [[ -n "${OPENZA_GPG_PASSPHRASE:-}" ]]; then
    pass_file="$work_dir/rpm-passphrase"
    printf '%s' "$OPENZA_GPG_PASSPHRASE" > "$pass_file"
    chmod 600 "$pass_file"
    gpg_pass_args=(--pinentry-mode loopback --passphrase-file "$pass_file")
    cat >"$gpg_wrapper" <<EOF
#!/bin/sh
exec "$(command -v gpg)" --batch --pinentry-mode loopback --passphrase-file "$pass_file" "\$@"
EOF
  else
    gpg_pass_args=()
    cat >"$gpg_wrapper" <<EOF
#!/bin/sh
exec "$(command -v gpg)" --batch "\$@"
EOF
  fi
  chmod 700 "$gpg_wrapper"

  GNUPGHOME="$sign_gnupg" gpg --batch "${gpg_pass_args[@]}" --import "$gpg_private_key" >/dev/null 2>&1
  rpm_gpg_key_id="$(GNUPGHOME="$sign_gnupg" gpg --list-secret-keys --with-colons | awk -F: '$1 == "fpr" { print $10; exit }')"
  if [[ -z "$rpm_gpg_key_id" ]]; then
    echo "Failed to determine GPG key fingerprint for RPM signing." >&2
    exit 1
  fi

  GNUPGHOME="$sign_gnupg" rpmsign \
    --define "_gpg_name $rpm_gpg_key_id" \
    --define "__gpg $gpg_wrapper" \
    --addsign "$rpm_path" >/dev/null
fi

(
  cd "$output_dir"
  sha256sum "$deb_name" > "${deb_name}.sha256"
  sha256sum "$rpm_name" > "${rpm_name}.sha256"
)

echo "Built Linux packages:"
echo "  $deb_path"
echo "  $rpm_path"
