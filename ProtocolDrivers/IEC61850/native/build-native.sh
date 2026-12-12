#!/bin/sh
# Builds the libiec61850 shared library inside a toolchain container.
# Invoked by build-native.ps1; do not run directly on a host.
#
# Usage: build-native.sh <linux|mingw> <git tag> <output dir>
set -eu

kind="$1"
tag="$2"
out="$3"

src=/tmp/libiec61850
scripts=$(dirname "$0")

fetch() {
    git -c advice.detachedHead=false clone --quiet --depth 1 --branch "$tag" https://github.com/mz-automation/libiec61850.git "$src"
    # MmsConnection_connectAsync sets CONNECTING after the connection thread may already have
    # completed the association, so a successful connect can leave a connection that rejects every
    # request with "connection lost" (still present upstream in v1.6.2).
    git -C "$src" apply --verbose "$scripts/libiec61850-connect-state-race.patch"
}

# TLS, R-GOOSE and R-SMV need mbedtls, which is intentionally not fetched, so they are compiled out.
common="-DCMAKE_BUILD_TYPE=Release -DBUILD_EXAMPLES=OFF -DBUILD_PYTHON_BINDINGS=OFF"

build() {
	rid="$1"
	shift
	dir="/tmp/build-$rid"
	# shellcheck disable=SC2086
	cmake -S "$src" -B "$dir" $common "$@" > "$dir.log" 2>&1 || { cat "$dir.log"; exit 1; }
	cmake --build "$dir" --target iec61850-shared --parallel "$(nproc)" >> "$dir.log" 2>&1 || { cat "$dir.log"; exit 1; }
	mkdir -p "$out/$rid/native"
}

case "$kind" in
linux)
	export DEBIAN_FRONTEND=noninteractive
	apt-get update -qq > /dev/null
	apt-get install -y -qq --no-install-recommends ca-certificates git cmake make gcc g++ binutils \
		gcc-aarch64-linux-gnu g++-aarch64-linux-gnu binutils-aarch64-linux-gnu > /dev/null
	fetch

	build linux-x64
	cp -L /tmp/build-linux-x64/src/libiec61850.so "$out/linux-x64/native/libiec61850.so"
	strip --strip-unneeded "$out/linux-x64/native/libiec61850.so"

	build linux-arm64 -DCMAKE_SYSTEM_NAME=Linux -DCMAKE_SYSTEM_PROCESSOR=aarch64 \
		-DCMAKE_C_COMPILER=aarch64-linux-gnu-gcc -DCMAKE_CXX_COMPILER=aarch64-linux-gnu-g++
	cp -L /tmp/build-linux-arm64/src/libiec61850.so "$out/linux-arm64/native/libiec61850.so"
	aarch64-linux-gnu-strip --strip-unneeded "$out/linux-arm64/native/libiec61850.so"
	;;
mingw)
	fetch
	# v1.6.0 unconditionally enables the Windows socket debug output (fixed upstream in v1.6.2).
	sed -i 's/^#define DEBUG_SOCKET 1$/#define DEBUG_SOCKET 0/' "$src/hal/socket/win32/socket_win32.c"
	grep -q '^#define DEBUG_SOCKET 0$' "$src/hal/socket/win32/socket_win32.c"
	for pair in win-x64:x86_64 win-x86:i686 win-arm64:aarch64; do
		rid="${pair%%:*}"
		triple="${pair#*:}-w64-mingw32"
		cflags=""
		# MinGW assumes a 16-byte aligned stack on i686, but Win32 callers such as .NET x86 only
		# guarantee 4 bytes, so let functions realign the stack where they need it.
		if [ "$rid" = win-x86 ]; then
			cflags="-mstackrealign"
		fi
		build "$rid" -DCMAKE_SYSTEM_NAME=Windows -DCMAKE_SYSTEM_PROCESSOR="${pair#*:}" \
			-DCMAKE_C_COMPILER="$triple-clang" -DCMAKE_CXX_COMPILER="$triple-clang++" \
			-DCMAKE_RC_COMPILER="$triple-windres" -DCMAKE_C_FLAGS="$cflags" \
			-DCMAKE_SHARED_LINKER_FLAGS="-static -Wl,--no-insert-timestamp"
		# .NET probes "iec61850.dll" on Windows; MinGW names the library "libiec61850.dll".
		cp "/tmp/build-$rid/src/libiec61850.dll" "$out/$rid/native/iec61850.dll"
		"$triple-strip" --strip-unneeded "$out/$rid/native/iec61850.dll"
	done
	;;
*)
	echo "unknown toolchain '$kind'" >&2
	exit 2
	;;
esac
