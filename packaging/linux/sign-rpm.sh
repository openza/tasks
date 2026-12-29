#!/usr/bin/env bash
# Signs an .rpm built elsewhere (another Openza app) with the repository key.
# Optional env var: OPENZA_GPG_PASSPHRASE.
set -Eeuo pipefail

if [[ $# -ne 2 || ! -f "$1" || ! -f "$2" ]]; then
  echo "Usage: sign-rpm.sh <gpg-private-key> <package.rpm>" >&2
  exit 2
fi

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/openza-rpm-sign.XXXXXX")"
export GNUPGHOME="$work_dir/gnupg"
trap 'gpgconf --kill gpg-agent >/dev/null 2>&1 || true; rm -rf -- "$work_dir"' EXIT
mkdir -p "$GNUPGHOME"
chmod 700 "$GNUPGHOME"

pass_args=""
if [[ -n "${OPENZA_GPG_PASSPHRASE:-}" ]]; then
  printf '%s' "$OPENZA_GPG_PASSPHRASE" > "$work_dir/passphrase"
  chmod 600 "$work_dir/passphrase"
  pass_args="--pinentry-mode loopback --passphrase-file $work_dir/passphrase"
fi

wrapper="$work_dir/gpg-wrapper.sh"
printf '#!/bin/sh\nexec "%s" --batch %s "$@"\n' "$(command -v gpg)" "$pass_args" > "$wrapper"
chmod 700 "$wrapper"

"$wrapper" --import "$1" >/dev/null 2>&1
key_id="$(gpg --list-secret-keys --with-colons | awk -F: '$1 == "fpr" { print $10; exit }')"
rpmsign --define "_gpg_name $key_id" --define "__gpg $wrapper" --addsign "$2" >/dev/null
