#!/bin/bash
# bundle.sh SRC OUT [--r2r | --r2r-portable]: makes a copy of a built bjoc that runs from any
# directory.
#
# - SRC is a src/ directory that `bjo build` has built. Its main.exe names
#   each module by its absolute path, so it runs only where it was built.
# - OUT gets main.exe with every assembly its build record links (`link`
#   lines of main.bjobuild): bjoc's modules, the standard library's and the
#   runtime's. main.bjolinks names the file of each assembly, so main.exe
#   loads only these copies (the published-program resolver).
# - A module's file is named after its assembly. The runtime's are named
#   runtime.NAME.dll, so that no tool takes the bundle's copies for the
#   installation's runtime (`$BJOLANG_HOME/runtime`).
# - Without --r2r, the assemblies are the IL `bjo build` wrote: portable, and
#   what a release ships.
# - With --r2r, OUT has one composite ReadyToRun image of them all, in one
#   version bubble, so the generic code of the runtime and std that bjoc
#   instantiates is precompiled too. It starts in about half the time of the
#   IL (a cold compile of hello: 0.53 s against 0.93 s).
#   `--codegenopt JitObjectStackAllocation=0`: see compile-speed-plan.org.
#   The bubble holds the .NET framework too, so the image runs only on the
#   exact .NET patch it was made with. On any other, .NET stops the process
#   ("MVID mismatch").
# - With --r2r-portable, the bubble holds only our own assemblies, and the
#   image runs on every patch of its .NET version. For releases. Less is
#   precompiled: a cold compile of one file takes 0.9 s against 0.5, and a
#   self-build about 10% longer.
# - The image is compiled with the profile in pgo/bjoc.mibc, which makes
#   bjoc compile 3-6% faster (speed-15kloc-plan.org, step 1.2). The task
#   `bjo task pgo-profile` makes a new one. BJOC_MIBC names another profile;
#   BJOC_MIBC= (empty) compiles without one.
# - OUT must not exist. The bundle is made beside it and moved to OUT when
#   it is complete, so a failed run leaves nothing at OUT.
# - The installation is $BJOLANG_HOME, else $BJO_ROOT, else this tree
#   (the .NET runtime is found as precompile.sh finds it).
# - find-crossgen2.sh downloads crossgen2 when it is missing.
set -euo pipefail

usage() { echo "usage: bundle.sh SRC OUT [--r2r | --r2r-portable]" >&2; exit 2; }
[ $# -ge 2 ] || usage
src=$(cd "$1" && pwd)
out=$2
r2r=0
portable=0
case ${3:-} in
    --r2r) r2r=1 ;;
    --r2r-portable) r2r=1; portable=1 ;;
    "") ;;
    *) usage ;;
esac
if [ -e "$out" ]; then
    echo "bundle.sh: $out exists" >&2
    exit 1
fi
if [ ! -f "$src/main.bjobuild" ] || [ ! -f "$src/main.exe" ]; then
    alt="$(dirname "$src")/.bjo/build/src"
    if [ -f "$alt/main.bjobuild" ] && [ -f "$alt/main.exe" ]; then
        src="$alt"
    else
        echo "bundle.sh: $src has no built main.exe (run bjo build)" >&2
        exit 1
    fi
fi

parent=$(cd "$(dirname "$out")" && pwd)
stage=$(mktemp -d "$parent/.bundle-XXXXXX")
trap 'rm -rf "$stage"' EXIT
mkdir "$stage/in"
: > "$stage/in/main.bjolinks"
while read -r kind name path; do
    [ "$kind" = link ] || continue
    case $name in
        BjoMod.*) file=$name.dll ;;
        *) file=runtime.$name.dll ;;
    esac
    case $path in
        /*) from=$path ;;
        *) from=$src/$path ;;
    esac
    cp "$from" "$stage/in/$file"
    printf 'link\t%s\t%s\n' "$name" "$file" >> "$stage/in/main.bjolinks"
done < "$src/main.bjobuild"
cp "$src/main.exe" "$src/main.runtimeconfig.json" "$src/main.deps.json" "$stage/in/"

if [ "$r2r" = 0 ]; then
    mv "$stage/in" "$out"
    printf 'Made %s: %d assemblies, IL.\n' "$out" "$(grep -c '' "$out/main.bjolinks")"
    exit 0
fi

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
    echo "bundle.sh: no .NET runtime for $wanted (main.runtimeconfig.json)" >&2
    exit 1
fi
crossgen2=$("$(dirname "$0")/find-crossgen2.sh" "$version")
# The platform to compile for, which is this one.
rid=$("$(dirname "$0")/build_runtime.sh" --rid)
target_arch=${rid##*-}
target_os=${rid%%-*}

# The profile. A profile of an older bjoc still works: crossgen2 uses the
# methods it finds and skips the others.
mibc=${BJOC_MIBC-$(dirname "$0")/pgo/bjoc.mibc}
profile=()
if [ -n "$mibc" ]; then
    if [ ! -f "$mibc" ]; then
        echo "bundle.sh: no profile at $mibc (set BJOC_MIBC= to bundle without one)" >&2
        exit 1
    fi
    profile=(--mibc "$mibc" --embed-pgo-data)
fi

bubble=(--inputbubble)
if [ "$portable" = 1 ]; then
    bubble+=(--inputbubbleref "$stage/in/*.dll" --inputbubbleref "$stage/in/main.exe")
fi

start=$(date +%s.%N)
mkdir "$stage/out"
if ! "$crossgen2" -O --targetos "$target_os" --targetarch "$target_arch" --codegenopt JitObjectStackAllocation=0 "${profile[@]}" \
        -r "$framework/*.dll" --composite "${bubble[@]}" "$stage/in"/*.dll "$stage/in/main.exe" \
        -o "$stage/out/main.r2r.dll" > "$stage/crossgen2.log" 2>&1; then
    echo "bundle.sh: crossgen2 failed: $(grep -m1 -v '^\s*$' "$stage/crossgen2.log")" >&2
    exit 1
fi
cp "$stage/in/main.bjolinks" "$stage/in/main.runtimeconfig.json" "$stage/in/main.deps.json" "$stage/out/"
mv "$stage/out" "$out"
printf 'Made %s: one composite image of %d assemblies, in %.1f s.\n' \
    "$out" "$(grep -c '' "$out/main.bjolinks")" "$(echo "$(date +%s.%N) - $start" | bc)"
