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

grep -Fq 'https://packages.openza.org/apt' "$script_dir/scripts/postinstall-deb.sh"
grep -Fq 'https://packages.openza.org/rpm/x86_64' "$script_dir/scripts/postinstall-rpm.sh"
grep -Fq 'openza-tasks.sources' "$script_dir/scripts/postremove-deb.sh"
grep -Fq 'openza-tasks.repo' "$script_dir/scripts/postremove-rpm.sh"
grep -Fq 'Exec=/usr/bin/openza-tasks %U' "$script_dir/openza-tasks.desktop"
grep -Fq 'Icon=openza-tasks' "$script_dir/openza-tasks.desktop"

echo "Openza Tasks Linux .deb/.rpm packaging contract is consistent."
