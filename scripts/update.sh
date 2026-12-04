#!/bin/sh
# Updates ./TwitchMiner in this folder to the newest build of the same kind:
# a numbered release stays on numbered releases, a "latest" build takes the newest "latest".
# config.json, the token and the history (data/) are not touched.
set -eu
repo=sanioooook/twitch-miner
dir=$(cd "$(dirname "$0")" && pwd)
exe="$dir/TwitchMiner"

# "1.2.3+commit" or "0.0.0-dev.45+commit". Builds older than --version would start mining instead,
# so (where `timeout` exists) give it a few seconds and treat silence as an old "latest" build.
version_of() {
  if command -v timeout >/dev/null 2>&1; then
    timeout 5 "$1" --version 2>/dev/null || echo "0.0.0-dev.0"
  else
    "$1" --version
  fi
}

[ -x "$exe" ] || { echo "TwitchMiner is not next to this script ($dir)."; exit 1; }

if pgrep -x TwitchMiner >/dev/null 2>&1; then
  echo "A miner is running. Stop it first (Ctrl+C), then run the update again."
  exit 1
fi

case "$(uname -s)-$(uname -m)" in
  Linux-x86_64)               rid=linux-x64 ;;
  Linux-aarch64|Linux-arm64)  rid=linux-arm64 ;;
  Darwin-arm64)               rid=osx-arm64 ;;
  *) echo "No build for $(uname -s) $(uname -m)."; exit 1 ;;
esac
asset="TwitchMiner-$rid.tar.gz"

current=$(version_of "$exe")
case "$current" in
  *-dev.*) url="https://github.com/$repo/releases/download/latest/$asset" ;;
  *)       url="https://github.com/$repo/releases/latest/download/$asset" ;;
esac

temp=$(mktemp -d)
trap 'rm -rf "$temp"' EXIT
echo "Downloading $url"
curl -fsSL "$url" -o "$temp/$asset"
tar xzf "$temp/$asset" -C "$temp"
new="$temp/TwitchMiner-$rid/TwitchMiner"
[ -x "$new" ] || { echo "The download has no TwitchMiner."; exit 1; }

new_version=$(version_of "$new")
if [ "$new_version" = "$current" ]; then
  echo "Already up to date (${current%%+*})."
  exit 0
fi
# The binary, README, config.example.json and this script; config.json and data/ stay as they are.
# curl doesn't mark files as downloaded, so macOS won't ask about the new binary.
cp "$temp/TwitchMiner-$rid/"* "$dir/"
chmod +x "$exe" "$dir/update.sh"
echo "Updated ${current%%+*} -> ${new_version%%+*}. Start the miner again."
