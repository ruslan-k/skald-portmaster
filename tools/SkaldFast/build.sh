#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
OUT="$DIR/out/arm64"
mkdir -p "$OUT"

if [ "$(uname -m)" = "aarch64" ]; then
  gcc -shared -fPIC -O3 -march=armv8-a+simd -fvisibility=hidden -Wall -Wextra \
    -o "$OUT/libskald_fast.so" "$DIR/skald_fast.c"
  strip --strip-unneeded "$OUT/libskald_fast.so"
else
  IMAGE="${UA_BUILD_ARM64_IMAGE:-ua-build-arm64}"
  if ! docker image inspect "$IMAGE" >/dev/null 2>&1; then
    IMAGE="arm64v8/debian:bullseye"
  fi
  docker run --rm --platform linux/arm64 \
    -v "$DIR:/src" \
    "$IMAGE" \
    bash -c 'gcc -shared -fPIC -O3 -march=armv8-a+simd -fvisibility=hidden -Wall -Wextra -o /src/out/arm64/libskald_fast.so /src/skald_fast.c && strip --strip-unneeded /src/out/arm64/libskald_fast.so'
fi

ls -lh "$OUT/libskald_fast.so"
file "$OUT/libskald_fast.so"
