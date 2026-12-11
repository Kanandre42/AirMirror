#!/usr/bin/env bash
# =============================================================================
#  AirMirror - build of the AirPlay engine (UxPlay) on Windows / MSYS2
# =============================================================================
#  Run this INSIDE an "MSYS2 UCRT64" terminal (not MSYS, not MINGW64).
#
#  UxPlay is distributed under GPLv3. The pinned 1.74 revision includes its own
#  mDNS responder, so discovery does not require Apple's Bonjour SDK.
# =============================================================================
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="$ROOT/build/uxplay"
SRC_DIR="$BUILD_DIR/UxPlay"
OUT_DIR="$ROOT/engine"
UXPLAY_REVISION=f2c4a66e704859e791e139db4f3fdba79cd838f9

mkdir -p "$BUILD_DIR" "$OUT_DIR"
cd /tmp

echo "==> [1/5] Updating MSYS2"
# The very first update replaces msys2-runtime: pacman then closes the terminal.
# That is expected: just run this script a second time.
if pacman -Qu 2>/dev/null | grep -q '^msys2-runtime'; then
    echo "    msys2-runtime has to be updated: the terminal will close."
    echo "    >>> RUN THIS SCRIPT AGAIN AFTER IT CLOSES <<<"
    pacman -Syu --noconfirm || true
    exit 0
fi
pacman -Sy --noconfirm || true
[ -d /etc/pacman.d/gnupg ] || { pacman-key --init && pacman-key --populate msys2; }

echo "==> [2/5] Installing dependencies (GStreamer, OpenSSL, libplist...)"
pacman -S --needed --noconfirm \
    git \
    mingw-w64-ucrt-x86_64-cmake \
    mingw-w64-ucrt-x86_64-ninja \
    mingw-w64-ucrt-x86_64-gcc \
    mingw-w64-ucrt-x86_64-pkgconf \
    mingw-w64-ucrt-x86_64-openssl \
    mingw-w64-ucrt-x86_64-libplist \
    mingw-w64-ucrt-x86_64-gstreamer \
    mingw-w64-ucrt-x86_64-gst-plugins-base \
    mingw-w64-ucrt-x86_64-gst-plugins-good \
    mingw-w64-ucrt-x86_64-gst-plugins-bad \
    mingw-w64-ucrt-x86_64-gst-plugins-ugly \
    mingw-w64-ucrt-x86_64-gst-libav

echo "==> [3/5] Checking out UxPlay $UXPLAY_REVISION"
if [ ! -d "$SRC_DIR/.git" ]; then
    git init "$SRC_DIR"
fi
if ! git -C "$SRC_DIR" cat-file -e "$UXPLAY_REVISION^{commit}" 2>/dev/null; then
    git -C "$SRC_DIR" fetch --depth 1 https://github.com/FDH2/UxPlay.git "$UXPLAY_REVISION"
fi
git -C "$SRC_DIR" checkout --detach "$UXPLAY_REVISION"
if ! git -C "$SRC_DIR" diff --quiet "$UXPLAY_REVISION" --; then
    echo "UxPlay checkout has local modifications. Use a clean build directory." >&2
    exit 1
fi

echo "==> [4/5] Configure + build (Ninja)"
cd "$SRC_DIR"
rm -rf build
cmake -S . -B build -G Ninja \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_PREFIX=/ucrt64 \
    -DUSE_MDNS=1 \
    -DNO_MARCH_NATIVE=ON
cmake --build build --parallel

echo "==> [5/5] Copying uxplay.exe to engine/"
cp build/uxplay.exe "$OUT_DIR/uxplay.exe"
"$OUT_DIR/uxplay.exe" -v || true

echo
echo "Done: $OUT_DIR/uxplay.exe"
echo "The GStreamer/OpenSSL DLLs stay in C:\\msys64\\ucrt64\\bin:"
echo "the AirMirror app adds that folder to uxplay.exe's PATH at startup."
