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

# The compiler of this tree: where it is, and what it needs.
#
#   ./build_compiler.sh           build the runtime if it is stale
#   ./build_compiler.sh --force   build the runtime
#   ./build_compiler.sh --path    print where the compiler is, and build nothing
#
# - The compiler is bin/main.exe: the installed bjoc. bin is a link into
#   installs/, made by bootstrap.sh (a release) or install.sh (a commit of
#   this tree, built and tested).
# - BJOLANG_COMPILER, when set, names another compiler; the tools that call
#   this script keep it.
# - Programs link the runtime in runtime/ (build_runtime.sh), so this
#   script builds it.
# - bjo, build_std.sh, run_tests.py, run_bjo_tests.py and bench/run.sh
#   call this script, for the path or to have what the compiler needs
#   built.
set -e

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
COMPILER="$ROOT/bin/main.exe"

if [ "$1" = "--path" ]; then
    echo "$COMPILER"
    exit 0
fi

"$ROOT/build_runtime.sh" ${1:+"$1"}

if [ ! -f "$COMPILER" ] && [ -z "$BJOLANG_COMPILER" ]; then
    echo "There is no compiler at $COMPILER. Run ./bootstrap.sh to install a release, or set BJOLANG_COMPILER." >&2
    exit 1
fi
