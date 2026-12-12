#!/bin/bash
# precompile.sh: precompiles bjoc with crossgen2 (ReadyToRun), so that a run
# starts without JIT-compiling bjoc.
#
# - Run it after `bjo build`. A build writes IL again: main.exe is rebuilt
#   when the libraries it loads change, and each library bjoc rebuilds.
# - src/: each assembly is compiled on its own, in place, as the F#
#   compiler does for the standard library (`Build.fs`, "ReadyToRun"), so
#   that `bjo build` can rebuild one of them: it then runs as IL.
# - bin/: a copy of bjoc with one composite image, which starts in about
#   half the time (a cold compile of hello: 0.53 s against 0.93 s). Use
#   bin/main.exe as BJOLANG_COMPILER. See the end of this file.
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

# bin/: an installed copy of bjoc, which starts in about half the time.
# - main.exe with every assembly its build record links (`link` lines of
#   main.bjobuild): bjoc's modules, the standard library's and the
#   runtime's. main.bjolinks names the file of each assembly, so main.exe
#   loads only these copies (the published-program resolver).
# - A module's file is named after its assembly. The runtime's are named
#   runtime.NAME.dll: bjo takes a compiler with BjolangRuntime.dll beside
#   it for the F# compiler, and runs Bjolang.dll from there (`compiler-dir`).
# - One composite ReadyToRun image of them all, in one version bubble: the
#   generic code of the runtime and std that bjoc instantiates is then
#   precompiled too, where each assembly on its own leaves it to the JIT.
# - A rebuilt std or runtime does not change bin/, and the runtime rejects
#   a composite one of whose assemblies changed, so bin/ is made again
#   whole, here, and replaces the old one at the end.
# - `--codegenopt JitObjectStackAllocation=0`: see compile-speed-plan.org.
# - BJOC_NO_COMPOSITE=1 skips it.
if [ "${BJOC_NO_COMPOSITE:-}" = "1" ]; then exit 0; fi
start=$(date +%s.%N)
bundle="$stage/bundle"
mkdir "$bundle" "$bundle/in" "$bundle/out"
: > "$bundle/in/main.bjolinks"
while read -r kind name path; do
    [ "$kind" = link ] || continue
    case $name in
        BjoMod.*) file=$name.dll ;;
        *) file=runtime.$name.dll ;;
    esac
    cp "$src/$path" "$bundle/in/$file"
    printf 'link\t%s\t%s\n' "$name" "$file" >> "$bundle/in/main.bjolinks"
done < "$src/main.bjobuild"
cp "$src/main.exe" "$src/main.runtimeconfig.json" "$src/main.deps.json" "$bundle/in/"
if ! "$crossgen2" -O --targetos linux --targetarch x64 --codegenopt JitObjectStackAllocation=0 \
        -r "$framework/*.dll" --composite --inputbubble "$bundle/in"/*.dll "$bundle/in/main.exe" \
        -o "$bundle/out/main.r2r.dll" > "$bundle/crossgen2.log" 2>&1; then
    echo "precompile.sh: bin/ is left as it was: $(grep -m1 -v '^\s*$' "$bundle/crossgen2.log")" >&2
    exit 1
fi
cp "$bundle/in/main.bjolinks" "$bundle/in/main.runtimeconfig.json" "$bundle/in/main.deps.json" "$bundle/out/"
rm -rf "$here/bin.old"
if [ -d "$here/bin" ]; then mv "$here/bin" "$here/bin.old"; fi
mv "$bundle/out" "$here/bin"
rm -rf "$here/bin.old"
printf 'Made bin/main.exe, one composite image of %d assemblies, in %.1f s.\n' \
    "$(grep -c '' "$bundle/in/main.bjolinks")" "$(echo "$(date +%s.%N) - $start" | bc)"
