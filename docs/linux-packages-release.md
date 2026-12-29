# Linux `.deb` and `.rpm` Release Runbook

Openza Tasks ships native 64-bit (`amd64` / `x86_64`) `.deb` and `.rpm` packages alongside the Snap package. Both formats bundle the Avalonia desktop app (`/usr/bin/openza-tasks`), the CLI (`/usr/bin/openza`), desktop metadata, and the system keyring dependency (`libsecret-tools` on Debian/Ubuntu, `libsecret` on Fedora/RPM distros).

Installing either package automatically registers the signed `https://packages.openza.org` repository so users receive future `stable` updates through their OS software updater (`apt` or `dnf`).

### System ICU handling

- **`.deb`:** Lists versioned `libicu*` packages under `Recommends` rather than `Depends` so newer Debian/Ubuntu releases (which bump the `libicu` SONAME) never block installation.
- **`.rpm`:** Keeps the unversioned `libicu` dependency (`Fedora`/`RHEL` provide unversioned `libicu`).
- **Runtime fallback:** `.NET` dynamically loads any installed system `libicuuc.so.*` at runtime. Both launchers (`/usr/bin/openza-tasks` and `/usr/bin/openza`) probe for `libicuuc.so.*` via `ldconfig -p` and library directory globs; if no system ICU is found and `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT` is unset, they export `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` and emit a one-line notice to `stderr` while keeping `stdout` clean.

## One-time maintainer setup

1. **Create the Cloudflare R2 bucket and custom domain**
   - In the Cloudflare dashboard, open **R2 Object Storage** and create a bucket (for example, `openza-packages`).
   - Open the bucket's **Settings → Public access → Custom Domains** and attach `packages.openza.org`.
   - Under **R2 → Manage R2 API Tokens**, create a token with **Object Read & Write** permission scoped to that bucket. Save the Account ID, Access Key ID, and Secret Access Key.

2. **Generate a GPG signing key**
   Run on a trusted machine:
   ```bash
   gpg --full-generate-key
   ```
   Choose **RSA and RSA**, **4096 bits**, and an identity such as `Openza Packages <packages@openza.org>`. Export the private key for GitHub Actions and the public key for verification:
   ```bash
   gpg --armor --export-secret-keys "Openza Packages" > openza-gpg-private.asc
   gpg --armor --export "Openza Packages" > packaging/linux/openza-tasks-archive-keyring.asc
   ```
   Never commit `openza-gpg-private.asc`; store a backup offline and delete the local file after adding it to GitHub Secrets.

3. **Create the GitHub Actions environment and secrets**
   In `openza/tasks` → **Settings → Environments**, create an environment named **`linux-packages`**, restrict **Deployment branches and tags** to `main` and `v*` release tags (and optionally require maintainer review), and add these secrets:
   - `OPENZA_LINUX_GPG_PRIVATE_KEY`: full ASCII-armored private key from `openza-gpg-private.asc`
   - `OPENZA_LINUX_GPG_PASSPHRASE`: passphrase for the GPG key (leave empty if none)
   - `CLOUDFLARE_R2_ACCOUNT_ID`: Cloudflare account ID
   - `CLOUDFLARE_R2_BUCKET`: R2 bucket name (for example, `openza-packages`)
   - `CLOUDFLARE_R2_ACCESS_KEY_ID`: R2 API Access Key ID
   - `CLOUDFLARE_R2_SECRET_ACCESS_KEY`: R2 API Secret Access Key

## Local build and verification

Requires `.NET 10 SDK` and `nfpm`:

```bash
bash packaging/linux/build-linux-packages.sh --output-dir artifacts/linux
bash packaging/linux/inspect-linux-packages.sh \
  --deb artifacts/linux/openza-tasks_<version>_amd64.deb \
  --rpm artifacts/linux/openza-tasks-<version>-1.x86_64.rpm
```

To skip writing `/etc/apt/sources.list.d/openza-tasks.sources` or `/etc/yum.repos.d/openza-tasks.repo` during local test installs, pass `OPENZA_SKIP_REPO_SETUP=1` after `sudo` (so `sudo` does not strip it):

```bash
sudo OPENZA_SKIP_REPO_SETUP=1 apt-get install ./artifacts/linux/openza-tasks_<version>_amd64.deb
sudo OPENZA_SKIP_REPO_SETUP=1 dnf install ./artifacts/linux/openza-tasks-<version>-1.x86_64.rpm
```

## Publishing a release

1. Tag and verify the release as usual (`v<version>`). The Release Validation workflow automatically builds and smoke-tests the `.deb` and `.rpm` packages.
2. Open **Actions → Publish Linux Packages (.deb / .rpm)** and click **Run workflow**:
   - Optionally run once with **`dry_run: true`** (allowed from `main` or a `v<version>` tag) to verify GPG signing, key fingerprint matching, read-only Cloudflare R2 bucket access, retained-package verification, the overwrite guard, and repository generation without uploading or deleting anything.
   - For a real publish (**`dry_run: false`**), select the **`v<version>`** release tag (untagged branches are rejected and the tag must match `Directory.Build.props`) to sign and publish the updated APT and RPM repositories to `https://packages.openza.org`.
   - **`allow_overwrite: true`** is intended only for recovering an interrupted publish before indexes go live. Because versioned pool packages are served with long `immutable` caching, prefer bumping the patch version rather than overwriting an already-live release; if you must overwrite a live package, purge the Cloudflare cache for `packages.openza.org`.
   - **Version retention:** The repository retains up to 5 versions per format (`--keep-versions 5`) and never prunes the version being published; when all 5 slots are full, publishing an older-line hotfix keeps the hotfix and prunes the oldest other retained version.
3. Download the verified `.deb`, `.rpm`, and `.sha256` files from the workflow artifact and attach them to the GitHub Release for `v<version>`.

## Openza Reader in the same repository

`packages.openza.org` also serves Openza Reader, so one signing key and one publisher cover both apps.

- Reader's packages are built by `packaging/linux/build-linux-packages.sh` in [openza/reader](https://github.com/openza/reader).
- To publish: tag Reader `v<version>`, then run **Publish Linux Packages (.deb / .rpm)** from `main` with `app: reader` and `reader_version: <version>`. Run it once with `dry_run: true` first.
- Publishing one app keeps the other app's packages. Version retention counts each app separately.
- Do not rerun this workflow from a `v*` tag made before Reader was added: that older copy removes Reader from the repository.
- Keep the APT `Origin` and `Label` as first published. Changing either stops updates until each user confirms.

## Repository layout on `packages.openza.org`

- `https://packages.openza.org/openza-tasks.asc` — ASCII-armored public GPG signing key
- `https://packages.openza.org/apt/` — signed APT repository (`Suites: stable`, `Components: main`, `Architectures: amd64`, `Acquire-By-Hash: yes`)
- `https://packages.openza.org/rpm/x86_64/` — signed RPM repository (`repodata/repomd.xml` + `repomd.xml.asc`)
