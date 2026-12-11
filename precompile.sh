#!/bin/bash
# precompile.sh: precompiles bjoc's assemblies in src/ with crossgen2
# (ReadyToRun), in place, so that a run starts without JIT-compiling bjoc.
#
# - Run it after `bjo build`. A build writes IL again: main.exe is rebuilt
#   when the libraries it loads change, and each library bjoc rebuilds.
# - Each assembly is compiled on its own, as the F# compiler does for the
#   standard library (`Build.fs`, "ReadyToRun"), so that `bjo build` can
#   rebuild one of them: it then runs as IL. A composite image is 0.16 s
#   faster to start, but the runtime rejects it once one assembly
#   changes, and needs `--codegenopt JitObjectStackAllocation=0` (see
#   compile-speed-plan.org).
# - Needs tiered compilation on (manifest.bjodat): precompiled code is not
#   optimized as fully, and only tiering compiles the hot methods again.
# - Running it again gives the same files: crossgen2 compiles the IL a
#   precompiled assembly keeps.
# - The installation is $BJOLANG_HOME, else $BJO_ROOT, else ../Bjolang.
# - BJOC_NO_R2R=1 does nothing.
set -euo pipefail

if [ "${BJOC_NO_R2R:-}" = "1" ]; then exit 0; fi

here=$(cd "$(dirname "$0")" && pwd)
src="$here/src"
home=${BJOLANG_HOME:-${BJO_ROOT:-$(cd "$here/../Bjolang" && pwd)}}

# The runtime main.exe runs on, as its runtimeconfig.json names it.
version=$(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' "$src/main.runtimeconfig.json" | head -1)
framework=$(dotnet --list-runtimes | sed -n "s/^Microsoft.NETCore.App $version \[\(.*\)\]$/\1/p")/$version
if [ ! -f "$framework/System.Private.CoreLib.dll" ]; then
    echo "precompile.sh: no .NET runtime $version (main.runtimeconfig.json)" >&2
    exit 1
fi

# The crossgen2 of that runtime, as the F# compiler's own publish restored it.
packages=${NUGET_PACKAGES:-$HOME/.nuget/packages}
crossgen2="$packages/microsoft.netcore.app.crossgen2.linux-x64/$version/tools/crossgen2"
if [ ! -x "$crossgen2" ]; then
    echo "precompile.sh: no crossgen2 $version at $crossgen2" >&2
    exit 1
fi

# The inputs are copied first, so that crossgen2 reads the references while
# the results are moved over src/.
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
mkdir "$stage/in" "$stage/out"
cp "$src"/*.dll "$src/main.exe" "$stage/in/"

# Every directory bjoc loads assemblies from. crossgen2 skips a method that
# needs a reference it cannot find, without a word, so each one is given.
refs=(-r "$framework/*.dll" -r "$home/bin/compiler/*.dll" -r "$stage/in/*.dll" -r "$stage/in/main.exe")
while read -r dir; do refs+=(-r "$dir/*.dll"); done < <(find "$home/lib" -name '*.dll' -printf '%h\n' | sort -u)

export crossgen2 stage
printf '%s\0' "${refs[@]}" > "$stage/refs"
compile() {
    local name
    name=$(basename "$1")
    local refs=()
    while IFS= read -r -d '' r; do refs+=("$r"); done < "$stage/refs"
    if "$crossgen2" -O --targetos linux --targetarch x64 "${refs[@]}" "$1" -o "$stage/out/$name" \
            > "$stage/out/$name.log" 2>&1; then
        rm -f "$stage/out/$name.log"
    else
        rm -f "$stage/out/$name"
    fi
}
export -f compile
start=$(date +%s.%N)
find "$stage/in" -maxdepth 1 \( -name '*.dll' -o -name main.exe \) -print0 |
    xargs -0 -P "$(nproc)" -I{} bash -c 'compile "$1"' _ {}

failed=0
for log in "$stage/out"/*.log; do
    [ -e "$log" ] || continue
    echo "precompile.sh: $(basename "$log" .log) stays IL: $(grep -m1 -v '^\s*$' "$log")" >&2
    failed=$((failed + 1))
done
count=0
for f in "$stage/out"/*.dll "$stage/out"/main.exe; do
    [ -e "$f" ] || continue
    mv "$f" "$src/$(basename "$f")"
    count=$((count + 1))
done
printf 'Precompiled %d assemblies in %.1f s' "$count" "$(echo "$(date +%s.%N) - $start" | bc)"
if [ "$failed" -gt 0 ]; then printf ', %d left as IL' "$failed"; fi
echo .
