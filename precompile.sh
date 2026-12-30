#!/bin/bash
# precompile.sh: precompiles bjoc with crossgen2 (ReadyToRun), so that a run
# starts without JIT-compiling bjoc.
#
# - Run it after `bjo build`. A build writes IL again: main.exe is rebuilt
#   when the libraries it loads change, and each library bjoc rebuilds.
# - src/: each assembly is compiled on its own, in place, as the F#
#   compiler does for the standard library (`Build.fs`, "ReadyToRun"), so
#   that `bjo build` can rebuild one of them: it then runs as IL.
# - It does not touch bin/, the installed bjoc: only install.sh replaces
#   that, after it has checked the new bjoc (bundle.sh makes the copy).
# - Needs tiered compilation on (manifest.bjodat): precompiled code is not
#   optimized as fully, and only tiering compiles the hot methods again.
# - Running it again gives the same files: crossgen2 compiles the IL a
#   precompiled assembly keeps.
# - The installation is $BJOLANG_HOME, else $BJO_ROOT, else this tree.
# - BJOC_NO_R2R=1 does nothing.
set -euo pipefail

if [ "${BJOC_NO_R2R:-}" = "1" ]; then exit 0; fi

here=$(cd "$(dirname "$0")" && pwd)
src="$here/src"
home=${BJOLANG_HOME:-${BJO_ROOT:-$here}}

# The runtime main.exe runs on: the newest installed patch of the version that
# its runtimeconfig.json names, as .NET picks it. A preview is taken as named.
wanted=$(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' "$src/main.runtimeconfig.json" | head -1)
case $wanted in
    *-*) pattern=$wanted ;;
    *) pattern="${wanted%.*}\.[0-9][0-9]*" ;;
esac
read -r version framework < <(dotnet --list-runtimes |
    sed -n "s/^Microsoft\.NETCore\.App \($pattern\) \[\(.*\)\]$/\1 \2/p" | sort -V | tail -1) || true
framework=$framework/$version
if [ ! -f "$framework/System.Private.CoreLib.dll" ]; then
    echo "precompile.sh: no .NET runtime for $wanted (main.runtimeconfig.json)" >&2
    exit 1
fi

crossgen2=$("$(dirname "$0")/find-crossgen2.sh" "$version")
# The platform to compile for, which is this one.
rid=$("$(dirname "$0")/build_runtime.sh" --rid)
target_arch=${rid##*-}
target_os=${rid%%-*}

# The inputs are copied first, so that crossgen2 reads the references while
# the results are moved over src/.
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
mkdir "$stage/in" "$stage/out"
cp "$src"/*.dll "$src/main.exe" "$stage/in/"

# Every directory bjoc loads assemblies from. crossgen2 skips a method that
# needs a reference it cannot find, without a word, so each one is given.
refs=(-r "$framework/*.dll" -r "$home/runtime/*.dll" -r "$stage/in/*.dll" -r "$stage/in/main.exe")
while read -r dir; do refs+=(-r "$dir/*.dll"); done < <(find "$home/lib" -name '*.dll' -printf '%h\n' | sort -u)

export crossgen2 stage target_os target_arch
printf '%s\0' "${refs[@]}" > "$stage/refs"
compile() {
    local name
    name=$(basename "$1")
    local refs=()
    while IFS= read -r -d '' r; do refs+=("$r"); done < "$stage/refs"
    if "$crossgen2" -O --targetos "$target_os" --targetarch "$target_arch" "${refs[@]}" "$1" -o "$stage/out/$name" \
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
