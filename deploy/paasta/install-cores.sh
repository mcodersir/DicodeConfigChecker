#!/bin/sh
set -eu
dest="$1"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cd "$work"
a='https://github.com/XTLS/Xray-core/releases/download/v26.3.27/Xray-linux-64.zip'
b='https://github.com/SagerNet/sing-box/releases/download/v1.13.19/sing-box-1.13.19-linux-amd64.tar.gz'
curl -fsSL --retry 2 "$a" -o core-a.zip
printf '%s  core-a.zip\n' '23cd9af937744d97776ee35ecad4972cf4b2109d1e0fe6be9930467608f7c8ae' | sha256sum -c -
curl -fsSL --retry 2 "$b" -o core-b.tar.gz
printf '%s  core-b.tar.gz\n' 'ef88a9e577d474210867bd708933d042e9b70106529df2656182c9db90106aa1' | sha256sum -c -
unzip -q core-a.zip xray
tar -xzf core-b.tar.gz sing-box-1.13.19-linux-amd64/sing-box
mkdir -p "$dest"
install -m 755 xray "$dest/core-a"
install -m 755 sing-box-1.13.19-linux-amd64/sing-box "$dest/core-b"
