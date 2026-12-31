#!/usr/bin/env bash
# Builds the native library for each desktop platform with Zig. See ../README.md.
# Usage: build.sh <luau source folder> [rid...]
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
luau="${1:?usage: build.sh <luau source folder> [rid...]}"; shift
rids=("$@"); [[ ${#rids[@]} -gt 0 ]] || rids=(win-x64 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64)

sources=("$here/prowl_luau.cpp" "$luau"/VM/src/*.cpp "$luau"/Compiler/src/*.cpp "$luau"/Common/src/*.cpp
         "$luau"/Ast/src/{Allocator,Ast,Confusables,Cst,Lexer,Location,Parser}.cpp)
flags=(-std=c++17 -O2 -w -DNDEBUG -fno-math-errno -fvisibility=hidden -shared -s
       "-I$luau/VM/include" "-I$luau/VM/src" "-I$luau/Compiler/include" "-I$luau/Common/include" "-I$luau/Ast/include")

build() {
  local rid="$1" target file extra=()
  case "$rid" in
    win-x64)     target=x86_64-windows-gnu      file=prowl_luau.dll ;;
    win-arm64)   target=aarch64-windows-gnu     file=prowl_luau.dll ;;
    linux-x64)   target=x86_64-linux-gnu.2.17   file=libprowl_luau.so ;;
    linux-arm64) target=aarch64-linux-gnu.2.17  file=libprowl_luau.so ;;
    osx-x64)     target=x86_64-macos.13.0       file=libprowl_luau.dylib ;;
    osx-arm64)   target=aarch64-macos.13.0      file=libprowl_luau.dylib ;;
    *) echo "unknown rid $rid" >&2; return 1 ;;
  esac
  if [[ $file == *.dylib ]]; then extra=("-Wl,-install_name,@rpath/$file"); fi

  # Built aside, as the linker leaves import libraries and symbols next to its output.
  mkdir -p "$here/obj/$rid" "$here/../../Plugins/runtimes/$rid/native"
  zig c++ -target "$target" "${flags[@]}" ${extra[@]+"${extra[@]}"} "${sources[@]}" -o "$here/obj/$rid/$file"
  cp "$here/obj/$rid/$file" "$here/../../Plugins/runtimes/$rid/native/$file"
  echo "built $rid"
}

# Two at a time, as each one compiles its files in parallel already.
failed=0
for rid in "${rids[@]}"; do
  while (( $(jobs -rp | wc -l) >= 2 )); do wait -n || failed=1; done
  build "$rid" &
done
while (( $(jobs -p | wc -l) > 0 )); do wait -n || failed=1; done
exit $failed
