#!/bin/sh
# Run at the workspace root. GNU tar keeps permissions stable even on Windows.
set -eu
[ "$#" = 3 ] || { echo 'usage: deploy/package.sh amd64|arm64 BIN_DIR OUT_DIR' >&2; exit 2; }
case "$1" in amd64) machine=3e00 ;; arm64) machine=b700 ;; *) exit 2 ;; esac
version=$(sed -n 's/^version = "\([0-9A-Za-z.+-]*\)"$/\1/p' Cargo.toml)
[ -n "$version" ]
name=lightning-monitor-$version-linux-$1
mkdir -p "$3"
out=$(cd "$3" && pwd -P)
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
mkdir "$stage/$name"
for app in lightning-master lightning-agent; do
    exe=$2/$app
    # ELF64, little-endian, then e_machine. Never execute a foreign binary here.
    [ "$(od -An -tx1 -N6 "$exe" | tr -d ' \n')" = 7f454c460201 ] &&
    [ "$(od -An -tx1 -j18 -N2 "$exe" | tr -d ' \n')" = "$machine" ] || {
        echo "not a Linux $1 ELF64 executable: $exe" >&2; exit 1;
    }
    cp "$exe" deploy/systemd/"$app.service" "$stage/$name/"
done
mkdir "$stage/$name/docs" "$stage/$name/deploy"
cp deploy/install.sh LICENSE README.md README.en.md CHANGELOG.md "$stage/$name/"
cp docs/release.md docs/linux.md docs/architecture.md docs/security.md "$stage/$name/docs/"
cp deploy/release.py deploy/release.pub deploy/Caddyfile deploy/nginx.conf deploy/quick-install.sh deploy/uninstall-v1.sh deploy/uninstall-v1.ps1 "$stage/$name/deploy/"
printf '%s\n' "$1" > "$stage/$name/ARCH"
printf '%s\n' "$version" > "$stage/$name/VERSION"
(
    cd "$stage/$name"
    LC_ALL=C; export LC_ALL
    sha256sum ARCH VERSION LICENSE README.md README.en.md CHANGELOG.md docs/*.md deploy/* install.sh lightning-* > checksums.tmp
    sed 's/ [*]/  /' checksums.tmp > SHA256SUMS
)
(
    cd "$stage"
    # A constant mtime and normalized file owners make repacking reproducible.
    set -- --format=ustar --mtime=@0 --owner=0 --group=0 --numeric-owner
    tar "$@" --mode=0755 --no-recursion -cf bundle.tar "$name" "$name/docs" "$name/deploy" "$name/install.sh" "$name/lightning-master" "$name/lightning-agent"
    tar "$@" --mode=0644 -rf bundle.tar "$name/ARCH" "$name/VERSION" "$name/LICENSE" "$name/README.md" "$name/README.en.md" "$name/CHANGELOG.md" "$name/docs/"*.md "$name/deploy/"* "$name/SHA256SUMS" "$name/"*.service
    gzip -n -9 bundle.tar
    mv bundle.tar.gz "$out/$name.tar.gz"
)
(cd "$out" && sha256sum "$name.tar.gz" > "$stage/archive.sum" && sed 's/ [*]/  /' "$stage/archive.sum" > "$name.tar.gz.sha256" && cat "$name.tar.gz.sha256")
