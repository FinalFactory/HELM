#!/bin/sh
# Regenerates utmp-x64.bin and utmp-arm64.bin with glibc (Docker Desktop runs arm64 under QEMU).
# From Git Bash: MSYS_NO_PATHCONV=1 sh capture.sh
set -e
here="$(cd "$(dirname "$0")" && pwd -W 2>/dev/null || pwd)"
for arch in amd64 arm64; do
  name=$arch; [ "$arch" = amd64 ] && name=x64
  docker run --rm --platform "linux/$arch" -v "$here:/f" gcc:latest \
    sh -c "gcc -O0 -o /tmp/make-utmp /f/make-utmp.c && /tmp/make-utmp /f/utmp-$name.bin"
done
