#!/bin/sh
# Installs the Tunnelite NativeAOT binary. Windows stays on the release zip.
# Asset names match .github/workflows/release.yml. Keep this file identical to
# src/Tunnelite.Server/wwwroot/install.sh.
set -eu

repo="${TUNNELITE_REPO:-cristipufu/tunnelite}"
version="${TUNNELITE_VERSION:-latest}"
version="${version#v}"

os_name=$(uname -s)
machine=$(uname -m)

case "$os_name" in
  Linux) platform=linux ;;
  Darwin) platform=osx ;;
  MINGW*|MSYS*|CYGWIN*)
    echo "On Windows, download tunnelite-win-x64.zip from https://github.com/${repo}/releases/latest" >&2
    exit 1
    ;;
  *)
    echo "Unsupported operating system: ${os_name}" >&2
    exit 1
    ;;
esac

case "$machine" in
  x86_64|amd64) arch=x64 ;;
  arm64|aarch64) arch=arm64 ;;
  *)
    echo "Unsupported architecture: ${machine}" >&2
    exit 1
    ;;
esac

rid="${platform}-${arch}"
asset="tunnelite-${rid}.tar.gz"

if [ "$version" = "latest" ]; then
  base="https://github.com/${repo}/releases/latest/download"
else
  base="https://github.com/${repo}/releases/download/v${version}"
fi

if ! command -v curl >/dev/null 2>&1; then
  echo "curl is required." >&2
  exit 1
fi

tmpdir=$(mktemp -d)
cleanup() { rm -rf "$tmpdir"; }
trap cleanup EXIT

curl -fsSL "${base}/${asset}" -o "${tmpdir}/${asset}"
curl -fsSL "${base}/SHA256SUMS" -o "${tmpdir}/SHA256SUMS"

expected=$(awk -v file="$asset" '$2 == file || $2 == "*" file { print $1; exit }' "${tmpdir}/SHA256SUMS")
if [ -z "$expected" ]; then
  echo "SHA256SUMS has no entry for ${asset}." >&2
  exit 1
fi

if command -v sha256sum >/dev/null 2>&1; then
  actual=$(sha256sum "${tmpdir}/${asset}" | awk '{ print $1 }')
elif command -v shasum >/dev/null 2>&1; then
  actual=$(shasum -a 256 "${tmpdir}/${asset}" | awk '{ print $1 }')
else
  echo "sha256sum or shasum is required to check the release." >&2
  exit 1
fi

if [ "$expected" != "$actual" ]; then
  echo "Checksum mismatch for ${asset}." >&2
  exit 1
fi

tar -xzf "${tmpdir}/${asset}" -C "$tmpdir"
bin="${tmpdir}/tunnelite-${rid}/tunnelite"
if [ ! -f "$bin" ]; then
  echo "The archive does not contain tunnelite-${rid}/tunnelite." >&2
  exit 1
fi

if [ -n "${TUNNELITE_INSTALL_DIR:-}" ]; then
  dest=$TUNNELITE_INSTALL_DIR
elif [ "$(id -u)" -eq 0 ]; then
  dest=/usr/local/bin
else
  dest="${HOME}/.local/bin"
fi

mkdir -p "$dest"
cp "$bin" "${dest}/tunnelite"
chmod +x "${dest}/tunnelite"

echo "Installed ${dest}/tunnelite"
case ":${PATH}:" in
  *":${dest}:"*) ;;
  *) echo "Add ${dest} to PATH, then run: tunnelite http://localhost:3000" ;;
esac
