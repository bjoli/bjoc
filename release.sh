#!/bin/bash
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at http://mozilla.org/MPL/2.0/.
#
# As a special exception to the Mozilla Public License, version 2.0, if you
# compile your application source code and portions of this software are
# embedded into the generated object code or executable form as a normal
# consequence of the compilation process (such as inline functions,
# templates, generics, or macros), you may redistribute such embedded portions
# in such object code or executable form without complying with the source code
# availability requirements or notice obligations of Section 3 of the MPL 2.0.

# Makes the release VERSION of the installed bjoc, for this platform.
#
#   ./release.sh VERSION [--any]
#
# - Writes dist/bjolang-VERSION-RID.tar.gz, where RID is the platform
#   (`build_runtime.sh --rid`), and adds its line to dist/SHA256SUMS.
# - With --any, RID is `any`: the same release without precompiled code. Every
#   assembly is IL, so it runs on each processor and system that .NET does,
#   and starts more slowly. It is for a platform without a release of its own,
#   whose first bjoc it is (bootstrap.sh).
# - The installed bjoc (bin) must be HEAD's, installed by install.sh with
#   BJOC_PORTABLE=1, and the tree must have no uncommitted changes.
#
# The tarball holds one directory, bjolang-VERSION-RID, laid out as this
# tree is, with what is needed to compile and run programs:
# - bin/: the installed bjoc. Its home/lib and home/runtime are links to
#   lib/ and runtime/.
# - runtime/: the runtime the installed bjoc carries. A compiler runs only
#   on the runtime it was built with.
# - lib/: the library, built by bin/main.exe. Its build records hold
#   relative paths, so it is current wherever the tarball is unpacked.
# - bjo/: the sources of bjo. A program records the absolute paths of what
#   it links, so a built bjo would not run from another directory; bjo/bjo
#   builds it on its first run, in about 10 seconds.
# - build_compiler.sh, build_runtime.sh and build_std.sh, which bjo calls.
#
# A release is used in two ways:
# - Unpacked anywhere, with bjo/bjo on the PATH.
# - By bootstrap.sh in a checkout, as the bjoc that builds it.
#
# Before it is written to SHA256SUMS, the tarball is unpacked in a temporary
# directory, where bjo builds itself and runs a program. With
# BJOC_OTHER_DOTNET=DIR, it does so again on the .NET SDK in DIR, which should
# have another patch of the same version.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
say() { printf 'release.sh: %s\n' "$*"; }
die() { printf 'release.sh: %s\n' "$*" >&2; exit 1; }

any=0
if [ "${2:-}" = --any ]; then
    any=1
    set -- "$1"
fi
[ $# -eq 1 ] || { echo "usage: release.sh VERSION [--any]" >&2; exit 2; }
version=$1
case $version in
    *[!A-Za-z0-9._-]* | "") die "'$version' is not a version: use letters, digits, '.', '_' and '-'" ;;
esac

cd "$here"
[ -L bin ] || die "bin is not an install; run ./install.sh"
install_dir=$(readlink -f bin)
commit=$(git rev-parse HEAD)
installed=$(sed -n 's/^commit //p' "$install_dir/INSTALL-INFO" | head -1)
[ "$installed" = "$commit" ] || die "the installed bjoc is not HEAD's; run ./install.sh"
[ "$any" = 1 ] || grep -qx "image portable" "$install_dir/INSTALL-INFO" \
    || die "the installed bjoc runs only on this machine's .NET patch; run BJOC_PORTABLE=1 ./install.sh --force"
[ -z "$(git status --porcelain --untracked-files=no)" ] || die "the tree has uncommitted changes"

rid=$(./build_runtime.sh --rid)
platform=$rid
if [ "$any" = 1 ]; then rid=any; fi
name="bjolang-$version-$rid"
dist="$here/dist"
stage="$dist/$name"
mkdir -p "$dist"
rm -rf "${stage:?}" "$dist/$name.tar.gz"
mkdir -p "$stage"

# The sources, as committed.
git archive HEAD lib bjo build_compiler.sh build_runtime.sh build_std.sh LICENSE README.md \
    | tar -x -C "$stage"

clean_env=(env -u BJOLANG_COMPILER -u BJOLANG_HOME -u BJOLANG_LIB -u BJO_ROOT BJOLANG_SERVE=0)

# Prints each assembly in DIR that is for one processor: one whose PE header
# names it, or whose CLI header has a managed native header, which is
# precompiled code.
for_one_processor() {
    python3 -I - "$1" <<'PY'
import os, struct, sys
for folder, _, files in os.walk(sys.argv[1]):
    for name in files:
        if not name.endswith(('.dll', '.exe')): continue
        b = open(os.path.join(folder, name), 'rb').read()
        pe = struct.unpack_from('<I', b, 60)[0]
        if struct.unpack_from('<H', b, pe + 4)[0] != 0x14c: print(os.path.join(folder, name)); continue
        optional = pe + 24
        plus = struct.unpack_from('<H', b, optional)[0] == 0x20b
        cli = struct.unpack_from('<I', b, optional + (112 if plus else 96) + 14 * 8)[0]
        first = optional + struct.unpack_from('<H', b, pe + 20)[0]
        for i in range(struct.unpack_from('<H', b, pe + 6)[0]):
            size, start, raw, at = struct.unpack_from('<IIII', b, first + 40 * i + 8)
            if start <= cli < start + max(size, raw):
                if struct.unpack_from('<I', b, cli - start + at + 68)[0] != 0:
                    print(os.path.join(folder, name))
PY
}

# The compiler, and the runtime it carries.
mkdir -p "$stage/runtime"
if [ "$any" = 1 ]; then
    # The installed bjoc builds itself once more, against a library and a runtime
    # that are IL, and bundle.sh copies what that gives.
    work=$(mktemp -d "$dist/.any-XXXXXX")
    trap 'rm -rf "${work:?}"' EXIT
    dotnet publish BjolangRuntime/BjolangRuntime.csproj -c Release -r "$platform" --self-contained false \
        -p:PublishReadyToRun=false -o "$work/published" -v q --nologo -nodeReuse:false > "$work/publish.log" 2>&1 \
        || die "the runtime failed to build: $(tail -3 "$work/publish.log")"
    for file in "$install_dir"/home/runtime/*; do cp -p "$work/published/$(basename "$file")" "$stage/runtime/"; done
    mkdir "$work/tree"
    git archive HEAD | tar -x -C "$work/tree"
    rm -rf "${work:?}/tree/runtime" "${work:?}/tree/BjolangRuntime"
    cp -a "$stage/runtime" "$work/tree/runtime"
    (cd "$work/tree" && "${clean_env[@]}" BJOLANG_NO_R2R=1 BJOLANG_HOME="$work/tree" \
        dotnet "$install_dir/main.exe" --build-graph "$work/tree/lib" --quiet > "$work/lib.log" 2>&1) \
        || die "the library failed to build: $(tail -3 "$work/lib.log")"
    (cd "$work/tree" && "${clean_env[@]}" BJOLANG_COMPILER="$install_dir/main.exe" BJOLANG_HOME="$work/tree" \
        "$here/bjo/bjo" build > "$work/build.log" 2>&1) || die "bjoc failed to build: $(tail -3 "$work/build.log")"
    ./bundle.sh "$work/tree/src" "$stage/bin" > /dev/null
    for file in "$stage"/runtime/*.dll; do cp -p "$file" "$stage/bin/runtime.$(basename "$file")"; done
    sed 's/^image .*/image il/' "$install_dir/INSTALL-INFO" > "$stage/bin/INSTALL-INFO"
    mkdir "$stage/bin/home"
    rm -rf "${work:?}"
    trap - EXIT
else
    cp -a "$install_dir/." "$stage/bin"
    cp -a "$install_dir/home/runtime/." "$stage/runtime"
fi
rm -rf "${stage:?}/bin/home/lib" "${stage:?}/bin/home/runtime"
ln -s ../../lib "$stage/bin/home/lib"
ln -s ../../runtime "$stage/bin/home/runtime"
say "copied $(basename "$install_dir")"

# The library, built by the compiler of the release, without a compile
# server: one would outlive the directory.
(cd "$stage" && "${clean_env[@]}" BJOLANG_NO_R2R="$any" ./build_std.sh --quiet > /dev/null) || die "the library failed to build"
if [ "$any" = 1 ]; then
    left=$(for_one_processor "$stage" | head -3)
    [ -z "$left" ] || die "these assemblies are for one processor: $left"
fi
say "built the library"

tar -C "$dist" --sort=name --owner=0 --group=0 --numeric-owner -czf "$dist/$name.tar.gz" "$name"
rm -rf "${stage:?}"

# The check: unpacked elsewhere, bjo builds itself and runs a program, and
# the library is not built again.
check=$(mktemp -d)
trap 'rm -rf "${check:?}"' EXIT
tar -xzf "$dist/$name.tar.gz" -C "$check"
mkdir "$check/work"
printf '(import (std prelude))\n(defun (main args) (println "hello") 0)\n' > "$check/work/hello.bjo"
said=$(cd "$check/work" && "${clean_env[@]}" "$check/$name/bjo/bjo" run hello.bjo 2>&1) \
    || die "the unpacked release does not run a program: $said"
[ "$(printf '%s\n' "$said" | tail -1)" = hello ] || die "the unpacked release printed: $said"
rebuilt=$(find "$check/$name/lib" -newer "$check/$name/bjo/bjo.exe" -name '*.dll' | head -3)
[ -z "$rebuilt" ] || die "the unpacked release built its library again: $rebuilt"
say "checked: unpacked elsewhere, it builds bjo and runs a program"

if [ -n "${BJOC_OTHER_DOTNET:-}" ]; then
    other=$(cd "$BJOC_OTHER_DOTNET" && pwd)
    mkdir "$check/other"
    tar -xzf "$dist/$name.tar.gz" -C "$check/other"
    cp "$check/work/hello.bjo" "$check/other/hello.bjo"
    said=$(cd "$check/other" && PATH="$other:$PATH" DOTNET_ROOT="$other" "${clean_env[@]}" "./$name/bjo/bjo" run hello.bjo 2>&1) \
        || die "the release does not run on .NET SDK $("$other/dotnet" --version): $said"
    [ "$(printf '%s\n' "$said" | tail -1)" = hello ] || die "on another .NET patch, the release printed: $said"
    say "checked: runs on .NET SDK $("$other/dotnet" --version) too, made with $(dotnet --version)"
fi

# SHA256SUMS keeps the lines of the other platforms' tarballs.
sums="$dist/SHA256SUMS"
touch "$sums"
grep -v "  $name.tar.gz\$" "$sums" > "$sums.next" || true
(cd "$dist" && sha256sum "$name.tar.gz") >> "$sums.next"
sort -k2 "$sums.next" > "$sums"
rm -f "$sums.next"
say "wrote dist/$name.tar.gz ($(du -h "$dist/$name.tar.gz" | cut -f1))"
grep "  $name.tar.gz\$" "$sums"
