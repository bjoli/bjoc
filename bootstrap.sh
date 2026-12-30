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

# Gives a checkout its first compiler: the release that bootstrap-version
# names, which then builds the checkout.
#
#   ./bootstrap.sh [--from TARBALL] [--force]
#
# - Downloads bjolang-VERSION-RID.tar.gz from the GitHub release VERSION,
#   where RID is the platform (`build_runtime.sh --rid`), and checks it
#   against the sha256 that bootstrap-version gives for RID. For a platform
#   without one of its own, RID is `any`: a release without precompiled code,
#   which runs wherever .NET does, and compiles more slowly.
# - --from TARBALL: uses a tarball on disk instead of downloading one. It is
#   checked the same way.
# - --force: replaces the compiler the tree has (bin).
#
# The steps:
# 1. The release's compiler goes to installs/release-VERSION, with the
#    library and runtime it carries as its home, and bin becomes a link to
#    it.
# 2. Each commit on a `via` line of bootstrap-version is built with the bjoc
#    before it, in a clone, without tests: the release cannot build this tree
#    itself.
# 3. ./install.sh --force builds, tests and installs the checkout.
#    The release carries its own runtime, which the tree's differs from
#    (a build of it records the directory it was built in), so install.sh
#    moves the release onto the tree's runtime first (its stage 0).
#
# Requires curl, sha256sum, tar, and a .NET SDK of the version the release
# was built with.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
say() { printf 'bootstrap.sh: %s\n' "$*"; }
die() { printf 'bootstrap.sh: %s\n' "$*" >&2; exit 1; }

from=""
force=0
while [ $# -gt 0 ]; do
    case $1 in
        --from) from=$(cd "$(dirname "$2")" && pwd)/$(basename "$2"); shift 2 ;;
        --force) force=1; shift ;;
        *) echo "usage: bootstrap.sh [--from TARBALL] [--force]" >&2; exit 2 ;;
    esac
done

cd "$here"
if [ -e bin ] && [ "$force" = 0 ]; then
    die "this tree has a compiler (bin); ./install.sh builds the tree with it, and --force replaces it"
fi

# bootstrap-version: `version VERSION`, and `sha256 RID HASH` per platform.
version=$(sed -n 's/^version //p' bootstrap-version | head -1)
[ -n "$version" ] || die "bootstrap-version names no version"
rid=$(./build_runtime.sh --rid)
sha=$(sed -n "s/^sha256 $rid //p" bootstrap-version | head -1)
if [ -z "$sha" ]; then
    rid=any
    sha=$(sed -n "s/^sha256 any //p" bootstrap-version | head -1)
fi
[ -n "$sha" ] || die "release $version has no build for $(./build_runtime.sh --rid); build bjoc from source and pass it to ./install.sh --seed"
name="bjolang-$version-$rid"

mkdir -p installs
tmp=$(mktemp -d "$here/installs/.bootstrap-XXXXXX")
trap 'rm -rf "${tmp:?}"' EXIT

tarball=$from
if [ -z "$tarball" ]; then
    url="https://github.com/bjoli/bjoc/releases/download/$version/$name.tar.gz"
    say "downloading $url"
    tarball="$tmp/$name.tar.gz"
    curl -fL --retry 4 --retry-delay 2 -o "$tarball" "$url" || die "could not download $url"
fi
[ -f "$tarball" ] || die "$tarball is not there"
echo "$sha  $tarball" | sha256sum -c --quiet - > /dev/null 2>&1 \
    || die "$tarball is not the release bootstrap-version names: its sha256 is $(sha256sum "$tarball" | cut -d' ' -f1)"

# 1. The release's compiler, with the library and runtime as its home.
tar -xzf "$tarball" -C "$tmp"
[ -f "$tmp/$name/bin/main.exe" ] || die "$tarball has no $name/bin/main.exe"
id="release-$version"
dest="$here/installs/$id"
rm -rf "${dest:?}"
mv "$tmp/$name/bin" "$dest"
rm -f "$dest/home/lib" "$dest/home/runtime"
mv "$tmp/$name/lib" "$dest/home/lib"
mv "$tmp/$name/runtime" "$dest/home/runtime"
ln -sfn "installs/$id" "$here/.bin-next"
mv -T "$here/.bin-next" "$here/bin"
say "bin -> installs/$id"

# 2. The commits between the release and this tree. Each is built by the
# scripts of this tree with its own bjo, library and runtime.
while read -r commit; do
    git rev-parse --verify --quiet "$commit^{commit}" > /dev/null \
        || die "bootstrap-version names $commit, which this clone does not have (a shallow clone? git fetch --unshallow)"
    short=$(git rev-parse --short "$commit")
    say "building $short, on the way to this tree"
    way="$tmp/$short"
    git clone --quiet --shared --no-checkout "$here" "$way"
    git -C "$way" checkout --quiet --detach "$commit"
    cp install.sh bundle.sh find-crossgen2.sh "$way/"
    (cd "$way" && BJOLANG_SERVE=0 ./install.sh --rev "$commit" --force --no-tests --seed "$here/bin/main.exe") \
        || die "$short was not built"
    id="via-$short"
    rm -rf "${here:?}/installs/$id"
    mv "$(readlink -f "$way/bin")" "$here/installs/$id"
    ln -sfn "installs/$id" "$here/.bin-next"
    mv -T "$here/.bin-next" "$here/bin"
    rm -rf "${way:?}"
done < <(sed -n 's/^via //p' bootstrap-version)

# 3. The checkout.
rm -rf "${tmp:?}"
trap - EXIT
exec "$here/install.sh" --force
