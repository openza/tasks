#!/usr/bin/env bash
set -euo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd -- "$script_dir/../.." && pwd)"

bash -n "$script_dir/build-linux-packages.sh"
bash -n "$script_dir/inspect-linux-packages.sh"
bash -n "$script_dir/build-package-repo.sh"
sh -n "$script_dir/openza-tasks-launch"
sh -n "$script_dir/openza-cli-launch"
sh -n "$script_dir/scripts/postinstall-deb.sh"
sh -n "$script_dir/scripts/postremove-deb.sh"
sh -n "$script_dir/scripts/postinstall-rpm.sh"
sh -n "$script_dir/scripts/postremove-rpm.sh"

if command -v desktop-file-validate >/dev/null 2>&1; then
  desktop-file-validate "$script_dir/openza-tasks.desktop"
fi

manifest="$script_dir/nfpm.yaml"
grep -Fqx 'name: openza-tasks' "$manifest"
grep -Fqx 'arch: amd64' "$manifest"
grep -Fqx 'homepage: https://openza.org/tasks/' "$manifest"
grep -Fq '/opt/openza-tasks/desktop/Openza.Tasks.Desktop' "$manifest"
grep -Fq '/opt/openza-tasks/cli/openza' "$manifest"
grep -Fq '/usr/bin/openza-tasks' "$manifest"
grep -Fq '/usr/bin/openza' "$manifest"
grep -Fq 'libsecret-tools' "$manifest"
grep -Fq 'libsecret' "$manifest"

# Verify .deb keeps versioned libicu packages in Recommends (not Depends) and .rpm keeps unversioned libicu.
python3 - "$manifest" <<'PY'
import sys

with open(sys.argv[1], "r", encoding="utf-8") as f:
    lines = f.readlines()

section = None
subsection = None
deb_depends = []
deb_recommends = []
rpm_depends = []

for raw in lines:
    stripped = raw.strip()
    if not stripped or stripped.startswith("#"):
        continue
    if raw.startswith("  deb:"):
        section = "deb"
        subsection = None
    elif raw.startswith("  rpm:"):
        section = "rpm"
        subsection = None
    elif section in ("deb", "rpm") and raw.startswith("    depends:"):
        subsection = "depends"
    elif section in ("deb", "rpm") and raw.startswith("    recommends:"):
        subsection = "recommends"
    elif section in ("deb", "rpm") and raw.startswith("    ") and not raw.startswith("      "):
        subsection = None
    elif section == "deb" and subsection == "depends" and stripped.startswith("- "):
        deb_depends.append(stripped[2:].strip())
    elif section == "deb" and subsection == "recommends" and stripped.startswith("- "):
        deb_recommends.append(stripped[2:].strip())
    elif section == "rpm" and subsection == "depends" and stripped.startswith("- "):
        rpm_depends.append(stripped[2:].strip())

if any("libicu" in dep for dep in deb_depends):
    raise SystemExit(f".deb depends must not hard-require libicu: {deb_depends}")
if not any("libicu78" in rec and "libicu74" in rec for rec in deb_recommends):
    raise SystemExit(f".deb recommends must include libicu alternatives: {deb_recommends}")
if "libicu" not in rpm_depends:
    raise SystemExit(f".rpm depends must include unversioned libicu: {rpm_depends}")
PY

grep -Fq 'https://packages.openza.org/apt' "$script_dir/scripts/postinstall-deb.sh"
grep -Fq 'https://packages.openza.org/rpm/x86_64' "$script_dir/scripts/postinstall-rpm.sh"
grep -Fq 'openza-tasks.sources' "$script_dir/scripts/postremove-deb.sh"
grep -Fq 'openza-tasks.repo' "$script_dir/scripts/postremove-rpm.sh"
grep -Fq 'Exec=/usr/bin/openza-tasks %U' "$script_dir/openza-tasks.desktop"
grep -Fq 'Icon=openza-tasks' "$script_dir/openza-tasks.desktop"

keyring_file="$script_dir/openza-tasks-archive-keyring.asc"
test -s "$keyring_file"
if command -v gpg >/dev/null 2>&1; then
  keyring_fpr="$(gpg --batch --show-keys --with-colons "$keyring_file" | awk -F: '$1 == "fpr" { print $10; exit }')"
  test "$keyring_fpr" = "3B845FFF9828514EAE9F9C0A7827BC53011F051E"
fi
grep -Fq 'packaging/linux/openza-tasks-archive-keyring.asc' "$repo_root/.github/workflows/linux-packages-publish.yml"
grep -Fq 'aws s3api head-bucket' "$repo_root/.github/workflows/linux-packages-publish.yml"
grep -Fq 'persist-credentials: false' "$repo_root/.github/workflows/linux-packages-publish.yml"
grep -Fq 'openza-tasks.asc' "$script_dir/build-package-repo.sh"
grep -Fq 'Acquire-By-Hash="yes"' "$script_dir/build-package-repo.sh"
grep -Fq 'by-hash_base/SHA512' "$script_dir/build-package-repo.sh" || grep -Fq 'SHA512' "$script_dir/build-package-repo.sh"
grep -Fq 'packages\.openza\.org/apt' "$script_dir/scripts/postinstall-deb.sh"
grep -Fq 'packages\.openza\.org/rpm' "$script_dir/scripts/postinstall-rpm.sh"
grep -Fq '# Managed by openza-tasks package' "$script_dir/scripts/postinstall-deb.sh"
grep -Fq '# Managed by openza-tasks package' "$script_dir/scripts/postremove-deb.sh"
grep -Fq '# Managed by openza-tasks package' "$script_dir/scripts/postinstall-rpm.sh"
grep -Fq '# Managed by openza-tasks package' "$script_dir/scripts/postremove-rpm.sh"

# Verify launcher ICU probe, fallback, and cache-dir resilience (normal + ICU hidden + unset HOME + user overrides).
work_dir="$(mktemp -d "${TMPDIR:-/tmp}/openza-launcher-test.XXXXXX")"
trap 'rm -rf -- "$work_dir"' EXIT

cat >"$work_dir/stub-bin" <<'EOF'
#!/bin/sh
printf 'invariant=%s;extract=%s\n' "${DOTNET_SYSTEM_GLOBALIZATION_INVARIANT-<unset>}" "${DOTNET_BUNDLE_EXTRACT_BASE_DIR-<unset>}"
EOF
chmod +x "$work_dir/stub-bin"

mkdir -p "$work_dir/empty-bin" "$work_dir/empty-lib"
cat >"$work_dir/empty-bin/ldconfig" <<'EOF'
#!/bin/sh
# Emit only a 32-bit entry to verify x86_64 launchers ignore 32-bit ICU.
printf '\tlibicuuc.so.74 (libc6) => /lib/i386-linux-gnu/libicuuc.so.74\n'
EOF
chmod +x "$work_dir/empty-bin/ldconfig"
ln -s "$(command -v grep)" "$work_dir/empty-bin/grep"
ln -s "$(command -v mkdir)" "$work_dir/empty-bin/mkdir"
ln -s "$(command -v chmod)" "$work_dir/empty-bin/chmod"

for launcher_name in openza-tasks-launch openza-cli-launch; do
  launcher_src="$script_dir/$launcher_name"
  grep -Fq 'DOTNET_SYSTEM_GLOBALIZATION_INVARIANT' "$launcher_src"
  grep -Fq 'libicuuc' "$launcher_src"
  if grep -Fq '/usr/lib/libicuuc.so.*' "$launcher_src"; then
    echo "Launcher must not glob /usr/lib/libicuuc.so.* (32-bit on Fedora/RHEL): $launcher_src" >&2
    exit 1
  fi

  # 1. Normal host (with 64-bit ICU present if host has it): verify stub exec and clean stderr when ICU exists.
  normal_copy="$work_dir/${launcher_name}.normal"
  sed "s|exec /opt/openza-tasks/.*|exec \"$work_dir/stub-bin\" \"\$@\"|" "$launcher_src" >"$normal_copy"
  chmod +x "$normal_copy"

  if (command -v ldconfig >/dev/null 2>&1 && ldconfig -p 2>/dev/null | grep -Eq 'libicuuc\.so\.[^[:space:]]+.*x86-64'); then
    out_normal="$(env -u DOTNET_SYSTEM_GLOBALIZATION_INVARIANT -u DOTNET_BUNDLE_EXTRACT_BASE_DIR XDG_CACHE_HOME="$work_dir/cache" "$normal_copy" 2>"$work_dir/err.normal")"
    [[ "$out_normal" == invariant=\<unset\>\;extract="$work_dir/cache/openza-tasks/dotnet/"* ]]
    test ! -s "$work_dir/err.normal"
  fi

  # 2. Hidden 64-bit ICU (only 32-bit entry in stub ldconfig, empty lib dirs): must fall back to invariant=1.
  hidden_copy="$work_dir/${launcher_name}.hidden"
  python3 - "$launcher_src" "$hidden_copy" "$work_dir" <<'PY'
import sys

src, dst, wd = sys.argv[1:4]
text = open(src, "r", encoding="utf-8").read()
text = text.replace("/sbin/ldconfig", f"{wd}/empty-bin/no-ldconfig")
text = text.replace("/usr/sbin/ldconfig", f"{wd}/empty-bin/no-ldconfig")
text = text.replace("/usr/lib/x86_64-linux-gnu/", f"{wd}/empty-lib/")
text = text.replace("/usr/lib64/", f"{wd}/empty-lib/")
text = text.replace("/lib/x86_64-linux-gnu/", f"{wd}/empty-lib/")
text = text.replace("/lib64/", f"{wd}/empty-lib/")
lines = text.splitlines()
lines[-1] = f'exec "{wd}/stub-bin" "$@"'
open(dst, "w", encoding="utf-8").write("\n".join(lines) + "\n")
PY
  chmod +x "$hidden_copy"

  out_hidden="$(env -u DOTNET_SYSTEM_GLOBALIZATION_INVARIANT -u DOTNET_BUNDLE_EXTRACT_BASE_DIR PATH="$work_dir/empty-bin" XDG_CACHE_HOME="$work_dir/cache" "$hidden_copy" 2>"$work_dir/err.hidden")"
  [[ "$out_hidden" == invariant=1\;extract="$work_dir/cache/openza-tasks/dotnet/"* ]]
  test "$(wc -l < "$work_dir/err.hidden")" -eq 1
  grep -Fq 'libicuuc' "$work_dir/err.hidden"

  # 3. Hidden ICU with user-provided DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0: preserve value and stay quiet.
  out_override="$(env DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0 DOTNET_BUNDLE_EXTRACT_BASE_DIR="/custom/extract" PATH="$work_dir/empty-bin" XDG_CACHE_HOME="$work_dir/cache" "$hidden_copy" 2>"$work_dir/err.override")"
  test "$out_override" = "invariant=0;extract=/custom/extract"
  test ! -s "$work_dir/err.override"

  # 4. Unset HOME and XDG_CACHE_HOME under set -u: must not abort before exec.
  out_nohome="$(env -u HOME -u XDG_CACHE_HOME -u DOTNET_BUNDLE_EXTRACT_BASE_DIR DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0 "$normal_copy" 2>"$work_dir/err.nohome")"
  test "$out_nohome" = "invariant=0;extract=<unset>"
  test ! -s "$work_dir/err.nohome"

  # 5. Unwritable cache dir: must not abort before exec.
  out_ro="$(env -u DOTNET_BUNDLE_EXTRACT_BASE_DIR DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=0 XDG_CACHE_HOME="/dev/null/cannot-mkdir" "$normal_copy" 2>"$work_dir/err.ro")"
  test "$out_ro" = "invariant=0;extract=<unset>"
  test ! -s "$work_dir/err.ro"
done

echo "Openza Tasks Linux .deb/.rpm packaging contract is consistent."
