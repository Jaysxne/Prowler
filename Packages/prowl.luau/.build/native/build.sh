#!/usr/bin/env bash
# Builds the native libraries for each desktop platform with Zig: the one that runs scripts, and the editor's type checker.
# See ../README.md.
# Usage: build.sh <luau source folder> [rid...]
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
luau="${1:?usage: build.sh <luau source folder> [rid...]}"; shift
rids=("$@"); [[ ${#rids[@]} -gt 0 ]] || rids=(win-x64 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64)

sources=("$here/prowl_luau.cpp" "$luau"/VM/src/*.cpp "$luau"/Compiler/src/*.cpp "$luau"/Common/src/*.cpp
         "$luau"/Ast/src/{Allocator,Ast,Confusables,Cst,Lexer,Location,Parser}.cpp)
analysis_sources=("$here/prowl_luau_analysis.cpp" "$luau"/{Analysis,Ast,Config,Compiler,Common,VM}/src/*.cpp)
flags=(-std=c++17 -O2 -w -DNDEBUG -fno-math-errno -fvisibility=hidden -shared -s
       "-I$luau/VM/include" "-I$luau/VM/src" "-I$luau/Compiler/include" "-I$luau/Common/include" "-I$luau/Ast/include"
       "-I$luau/Config/include" "-I$luau/Analysis/include")

# compile <rid> <library name> <plugins folder> <source>...
compile() {
  local rid="$1" name="$2" plugins="$3" target file extra=(); shift 3
  case "$rid" in
    win-x64)     target=x86_64-windows-gnu      file=$name.dll ;;
    win-arm64)   target=aarch64-windows-gnu     file=$name.dll ;;
    linux-x64)   target=x86_64-linux-gnu.2.17   file=lib$name.so ;;
    linux-arm64) target=aarch64-linux-gnu.2.17  file=lib$name.so ;;
    osx-x64)     target=x86_64-macos.13.0       file=lib$name.dylib ;;
    osx-arm64)   target=aarch64-macos.13.0      file=lib$name.dylib ;;
    *) echo "unknown rid $rid" >&2; return 1 ;;
  esac
  if [[ $file == *.dylib ]]; then extra=("-Wl,-install_name,@rpath/$file"); fi

  # Built aside, as the linker leaves import libraries and symbols next to its output.
  mkdir -p "$here/obj/$rid" "$plugins/runtimes/$rid/native"
  zig c++ -target "$target" "${flags[@]}" ${extra[@]+"${extra[@]}"} "$@" -o "$here/obj/$rid/$file"
  cp "$here/obj/$rid/$file" "$plugins/runtimes/$rid/native/$file"
  echo "built $file for $rid"
}

build() {
  compile "$1" prowl_luau "$here/../../Plugins" "${sources[@]}"
  compile "$1" prowl_luau_analysis "$here/../../Editor/Plugins" -Os "${analysis_sources[@]}" # It is large, and has time
}

# Two at a time, as each one compiles its files in parallel already.
failed=0
for rid in "${rids[@]}"; do
  while (( $(jobs -rp | wc -l) >= 2 )); do wait -n || failed=1; done
  build "$rid" &
done
while (( $(jobs -p | wc -l) > 0 )); do wait -n || failed=1; done
exit $failed
