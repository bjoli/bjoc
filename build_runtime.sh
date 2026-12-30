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

# The runtime: the C# assemblies every program links (BjolangRuntime and
# SchemeList, BjoString and BjoRx, which it references), in runtime/.
#
#   ./build_runtime.sh           publish it if any of its sources is newer
#   ./build_runtime.sh --force   publish it, and let MSBuild decide what is current
#   ./build_runtime.sh --path    print where it is, and build nothing
#   ./build_runtime.sh --rid     print the platform, as linux-x64, and build nothing
#
# - Each assembly is precompiled with ReadyToRun on its own, not in a
#   composite image: `bjo publish` copies the runtime without an image beside
#   it, and a program would otherwise map one to load the runtime.
# - Where ReadyToRun has no crossgen package, the assemblies are IL.
# - `dotnet build -c Release` of BjolangRuntime still writes
#   BjolangRuntime/bin/Release/<tfm>, which programs link with
#   BJOLANG_NO_R2R=1 (`runtime-dir` in bjo.bjo).
set -e

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RUNTIME_DIR="$ROOT/runtime"
RUNTIME_DLL="$RUNTIME_DIR/BjolangRuntime.dll"
PROJECT="$ROOT/BjolangRuntime/BjolangRuntime.csproj"

# The portable runtime identifier for this machine, which is what ReadyToRun
# needs: it precompiles for one platform, with a crossgen package that exists
# only for portable identifiers. Worked out from the OS and the CPU rather than
# asked of the SDK, because a distribution's own SDK returns one of its own
# (Fedora's is fedora.43-x64) that no crossgen package is published for.
portable_rid() {
    local os arch

    case "$(uname -s)" in
        Linux)
            if ldd --version 2>&1 | grep -qi musl; then os=linux-musl; else os=linux; fi ;;
        Darwin) os=osx ;;
        MINGW* | MSYS* | CYGWIN*) os=win ;;
        *) return 1 ;;
    esac

    case "$(uname -m)" in
        x86_64 | amd64) arch=x64 ;;
        aarch64 | arm64) arch=arm64 ;;
        *) return 1 ;;
    esac

    echo "$os-$arch"
}

if [ "$1" = "--path" ]; then
    echo "$RUNTIME_DIR"
    exit 0
fi

if [ "$1" = "--rid" ]; then
    portable_rid || { echo "build_runtime.sh: no runtime identifier for $(uname -s) $(uname -m)" >&2; exit 1; }
    exit 0
fi

# A release has the runtime published and not its sources.
if [ ! -f "$PROJECT" ]; then
    exit 0
fi

# Whether a C# source or project of the runtime is newer than it. `obj` and
# `bin` are skipped: a build writes generated C# into them.
is_stale() {
    [ -f "$RUNTIME_DLL" ] || return 0
    [ -n "$(find "$ROOT/BjolangRuntime" \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' \) \
                 -not -path '*/obj/*' -not -path '*/bin/*' -newer "$RUNTIME_DLL" -print -quit)" ]
}

if [ "$1" != "--force" ] && ! is_stale; then
    exit 0
fi

if rid=$(portable_rid); then
    echo "Building the runtime (ReadyToRun, $rid)..."
    dotnet publish "$PROJECT" -c Release -r "$rid" --self-contained false \
        -p:PublishReadyToRun=true -o "$RUNTIME_DIR" -v q --nologo -nodeReuse:false
else
    echo "Building the runtime (no ReadyToRun for $(uname -s) $(uname -m))..."
    dotnet publish "$PROJECT" -c Release -o "$RUNTIME_DIR" -v q --nologo -nodeReuse:false
fi

# MSBuild does not rewrite an output that comes out the same, so a touched
# source can leave the runtime older than it. Touched only in that case: the
# runtime is an input of every module, so touching it otherwise would make all
# of them stale.
if is_stale; then
    touch "$RUNTIME_DLL"
fi
