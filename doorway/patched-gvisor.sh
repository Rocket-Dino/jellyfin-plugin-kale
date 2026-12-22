#!/bin/sh
# Prepare kale-doorway's one gVisor change (patches/gvisor/snd.go.patched: restartCwndAfterIdle = false, kale#372)
# and print the go.mod to build with: `go build -modfile "$(./patched-gvisor.sh)" …`.
#
# It copies the pinned gVisor module out of the module cache into .gvisor-patched/ (gitignored), puts the
# patched snd.go in it, and writes .build.mod: go.mod plus `replace gvisor.dev/gvisor => ./.gvisor-patched`.
# The replace path is RELATIVE, so the binary (which records it) is the same on every machine. It refuses
# when the pinned gVisor's original snd.go is not the file the patch was made from: a gVisor bump means
# re-porting the patch, never building without it. (Go refuses -overlay for files in the module cache.)
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
cd "$HERE"
GV=$(sed -nE 's#^[[:space:]]*gvisor.dev/gvisor (v[^ ]+).*#\1#p' go.mod | head -1)
[ -n "$GV" ] || { echo "patched-gvisor.sh: no gvisor.dev/gvisor in go.mod" >&2; exit 1; }
SRC=$(go mod download -json gvisor.dev/gvisor | sed -nE 's/^[[:space:]]*"Dir": "(.*)",?$/\1/p')
[ -d "$SRC" ] || { echo "patched-gvisor.sh: gVisor $GV not downloaded" >&2; exit 1; }
SUMS=patches/gvisor/snd.go.upstream.sha256
grep -q "gvisor.dev/gvisor@$GV/" "$SUMS" || { echo "patched-gvisor.sh: the patch was made for another gVisor than $GV: re-port patches/gvisor/snd.go.patched" >&2; exit 1; }
want=$(awk '{print $1}' "$SUMS")
have=$(shasum -a 256 "$SRC/pkg/tcpip/transport/tcp/snd.go" | awk '{print $1}')
[ "$want" = "$have" ] || { echo "patched-gvisor.sh: gVisor's snd.go is not the file the patch was made from" >&2; exit 1; }
if [ ! -f .gvisor-patched/.from ] || [ "$(cat .gvisor-patched/.from)" != "$GV" ]; then
  rm -rf .gvisor-patched
  cp -R "$SRC" .gvisor-patched
  chmod -R u+w .gvisor-patched
  echo "$GV" > .gvisor-patched/.from
fi
cp patches/gvisor/snd.go.patched .gvisor-patched/pkg/tcpip/transport/tcp/snd.go
[ -f .gvisor-patched/go.mod ] || { echo "patched-gvisor.sh: the gVisor copy has no go.mod" >&2; exit 1; }
{ cat go.mod; printf '\nreplace gvisor.dev/gvisor => ./.gvisor-patched\n'; } > .build.mod
cp go.sum .build.sum
echo "$HERE/.build.mod"
