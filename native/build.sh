#!/usr/bin/env bash
# Builds the native library for Windows, Linux and macOS into native/bin. Needs only zig (0.17), on any system.
# Names of targets build just these: native/build.sh x86_64-windows-gnu
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p bin
for target in "${@:-x86_64-windows-gnu x86_64-linux-gnu.2.17 x86_64-macos.11.0 aarch64-macos.11.0}"; do
    for t in $target; do
        # Every processor since 2009 has what x86_64_v2 stands for. More brings nothing with all workers busy: memory is the limit.
        case $t in
            x86_64-windows*) out=PotatoNative.dll cpu=x86_64_v2 ;;
            x86_64-linux*) out=PotatoNative.so cpu=x86_64_v2 ;;
            x86_64-macos*) out=PotatoNative-x64.dylib cpu=x86_64_v2 ;;
            aarch64-macos*) out=PotatoNative-arm64.dylib cpu=apple_m1 ;;
            *) echo "Unknown target $t"; exit 1 ;;
        esac
        # Joined products would change the last bit of a float.
        zig cc -std=gnu17 -O3 -Wall -Wno-parentheses -ffp-contract=off -fwrapv -fno-strict-aliasing -fno-sanitize=all \
            -fvisibility=hidden -shared -s -target "$t" -mcpu="$cpu" c/*.c -o "bin/$out"
        rm -f bin/*.lib bin/*.pdb
        echo "$out: $(wc -c < "bin/$out") bytes"
    done
done
