#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
root="$PWD"
abi="${1:-arm64-v8a}"
case "$abi" in arm64-v8a|x86_64) ;; *) echo "Expected arm64-v8a or x86_64" >&2; exit 2;; esac
: "${ANDROID_NDK_HOME:?Set ANDROID_NDK_HOME to an installed Android NDK}"
toolchain="$ANDROID_NDK_HOME/build/cmake/android.toolchain.cmake"
if [[ ! -f "$toolchain" ]]; then echo "Android NDK CMake toolchain missing" >&2; exit 2; fi
export ANDROID_NDK_ROOT="$ANDROID_NDK_HOME"
host_platform=linux-x86_64
root_cmake="$root"
case "$(uname -s)" in
    MINGW*|MSYS*)
        host_platform=windows-x86_64
        ANDROID_NDK_ROOT="$(cygpath -au "$ANDROID_NDK_HOME")"
        export MSYS2_ENV_CONV_EXCL="${MSYS2_ENV_CONV_EXCL:+$MSYS2_ENV_CONV_EXCL;}ANDROID_NDK_ROOT;PERL5LIB"
        root_cmake="$(cygpath -am "$root")"
        toolchain="$(cygpath -am "$toolchain")"
        command -v perl >/dev/null && command -v make >/dev/null || {
            echo "Windows Android builds require MSYS-compatible Perl and GNU Make on PATH" >&2; exit 2;
        }
        ;;
esac
export PATH="$ANDROID_NDK_ROOT/toolchains/llvm/prebuilt/$host_platform/bin:$PATH"

mkdir -p build
msquic="$root/build/android-msquic"
juice="$root/build/ice-libjuice"
checkout() {
    local path="$1" tag="$2" commit="$3" remote="$4"
    if [[ ! -d "$path/.git" ]]; then git clone --depth 1 --branch "$tag" "$remote" "$path"; fi
    if [[ "$(git -C "$path" rev-parse HEAD)" != "$commit" || -n "$(git -C "$path" status --porcelain --ignore-submodules=untracked)" ]]; then
        echo "Expected an unmodified $tag checkout at $path" >&2; exit 1
    fi
}
checkout "$msquic" v2.5.13 30622042eb5f81371a07c545f2240ef0ed309172 https://github.com/microsoft/msquic.git
checkout "$juice" v1.7.6 9924b454794e00237192c799b7d07d9c7b00af2e https://github.com/paullouisageneau/libjuice.git
git -C "$msquic" submodule update --init submodules/quictls

options=(-G Ninja "-DCMAKE_TOOLCHAIN_FILE=$toolchain" "-DANDROID_ABI=$abi" -DANDROID_PLATFORM=android-29
    -DANDROID_STL=c++_static -DCMAKE_BUILD_TYPE=Release -DCMAKE_SHARED_LINKER_FLAGS=-Wl,-z,max-page-size=16384)
quic_build="$root/build/android-native-build/$abi/quic"
juice_build="$root/build/android-native-build/$abi/ice"
stage="$root/build/android-native/$abi"
cmake -S src/RelaxDesk.Mobile.Native -B "$quic_build" "${options[@]}" "-DMSQUIC_SOURCE_DIR=$root_cmake/build/android-msquic" \
    -DQUIC_TLS_LIB=quictls -DQUIC_USE_SYSTEM_LIBCRYPTO=OFF
if [[ "$host_platform" == windows-x86_64 ]]; then
    # Ninja launches this upstream custom command through cmd.exe on Windows.
    # Invoke the shebang interpreter explicitly and set SYSTEM in the environment.
    ninja_file="$quic_build/build.ninja"
    if [[ "$(grep -c 'SYSTEM=Windows ' "$ninja_file" || true)" == 1 ]]; then
        sed -i 's/SYSTEM=Windows /perl /' "$ninja_file"
    elif ! grep -q 'perl .*quictls/Configure' "$ninja_file"; then
        echo "Expected QuicTLS Configure command missing from $ninja_file" >&2; exit 1
    fi
    SYSTEM=MSYS cmake --build "$quic_build" --target relaxdesk_quic_client --parallel
else
    cmake --build "$quic_build" --target relaxdesk_quic_client --parallel
fi
cmake -S "$juice" -B "$juice_build" "${options[@]}" -DNO_TESTS=ON
cmake --build "$juice_build" --target juice --parallel
mkdir -p "$stage/notices"
cp "$quic_build/librelaxdesk_quic_client.so" "$stage/"
cp "$juice_build/libjuice.so" "$stage/"
cp "$msquic/LICENSE" "$stage/notices/MsQuic-LICENSE"
cp "$msquic/THIRD-PARTY-NOTICES" "$stage/notices/MsQuic-THIRD-PARTY-NOTICES"
cp "$msquic/submodules/quictls/LICENSE.txt" "$stage/notices/QuicTLS-LICENSE"
cp "$juice/LICENSE" "$stage/notices/libjuice-LICENSE"
printf '%s\n' "$stage"
