#!/bin/bash
# install.sh: builds bjoc from a commit, checks it, and installs it as bin/
# with the standard library and runtime it was checked with. Nothing else
# writes bin/ but bootstrap.sh, which installs a release.
#
# Usage:
#   install.sh [--rev REV] [--force] [--keep N] [--seed BJOC] [--no-tests]
#   install.sh --rollback
#   install.sh --use ID
#   install.sh --status
#
# - --rev REV: the commit to install, HEAD by default. Uncommitted changes are
#   never installed: with REV HEAD, a tree with changes to tracked files is
#   rejected.
# - --force: installs a commit that is not newer than the installed one.
# - --keep N: how many installs to keep, 3 by default. The installed one is
#   always kept.
# - --seed BJOC: builds stage 1 with the bjoc main.exe BJOC instead of the
#   installed one, for an installed bjoc that cannot build REV.
# - --no-tests: leaves out step 6. For a bjoc that only builds the next one
#   (bootstrap.sh); INSTALL-INFO says so.
# - --rollback: makes bin/ the install it replaced again. Nothing is built.
# - --use ID: makes bin/ the kept install installs/ID, as after --rollback.
# - --status: prints what bin/ is.
#
# The steps. Any that fails leaves bin/ as it was.
# 1. Rejects REV unless the installed commit is an ancestor of it (--force
#    skips the check). An install with no commit recorded, or one this
#    repository does not have (a release, in a shallow clone), may be
#    replaced by any.
# 2. An installation for stage 1 (`stage1-home`): a copy of this tree's
#    lib/ and runtime/, with their file times, after build_runtime.sh has
#    brought the runtime up to date.
#    Stage 1: checks REV out in a worktree of its own, and builds it with
#    the installed bjoc (or --seed), moved onto the tree's runtime first if
#    it carries another (stage 0).
# 3. Stage 2: builds REV again, in a second worktree, with stage 1. This is
#    what is installed. It gets the installation that the install carries
#    (`home`): a second copy, with the sources of the library and no build
#    output, so all of the library is compiled by REV. Every later step
#    builds and tests against it (BJOLANG_HOME), so the standard library bjoc
#    runs on is the one it compiles against. Stage 1 runs on the library it was built against: if it rebuilt
#    that one in place, modules would be compiled against the assemblies the
#    process has loaded, not against the ones it just wrote.
# 4. bundle.sh --r2r makes a copy of stage 2 that runs from any directory.
#    With BJOC_PORTABLE=1, --r2r-portable makes it: slower, and not bound to
#    the .NET patch of this machine, as a release must be.
# 5. Stage 3: the copy builds REV once more.
# 6. The copy runs the full run_tests.py and run_bjo_tests.py in this tree.
#    A run_tests.py failure, of a check or of a numbered test, must be
#    listed in REV's install-known-failures.txt; run_bjo_tests.py must pass
#    whole. The copy first builds what of the library in `home` stage 2 did
#    not import, and the tests must leave it as it was.
# 7. The copy goes to installs/ID, with INSTALL-INFO, and bin becomes a
#    symbolic link to it, in one rename.
#
# - ID is the time and the commit, as 20261212-133000-3fc334c.
# - A running compile server of the old install is not reused: a server's
#   identity includes the newest file time of the compiler's directory
#   (`identity` in serve-client.bjo).
# - The logs of a run are in installs/.logs/ID. Those of a run that failed
#   are kept.
# - An installed bjoc uses its `home` unless BJOLANG_HOME names another
#   installation (`installation` in driver.bjo).
# - One install runs at a time (flock on installs/.lock).
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
tree=$here
bjo="$tree/bjo/bjo"
installs="$here/installs"
bin="$here/bin"

args=("$@")
rev=HEAD
force=0
keep=3
seed_arg=""
tests=1
mode=install
while [ $# -gt 0 ]; do
    case $1 in
        --rev) rev=$2; shift 2 ;;
        --force) force=1; shift ;;
        --keep) keep=$2; shift 2 ;;
        --seed) seed_arg=$(cd "$(dirname "$2")" && pwd)/$(basename "$2"); shift 2 ;;
        --no-tests) tests=0; shift ;;
        --rollback) mode=rollback; shift ;;
        --use) mode=use; target=$2; shift 2 ;;
        --status) mode=status; shift ;;
        *) echo "usage: install.sh [--rev REV] [--force] [--keep N] [--seed BJOC] [--no-tests] | --rollback | --use ID | --status" >&2; exit 2 ;;
    esac
done

say() { printf 'install.sh: %s\n' "$*"; }
die() { printf 'install.sh: %s\n' "$*" >&2; exit 1; }

# The value of KEY in the INSTALL-INFO of the install DIR, or nothing.
info() { sed -n "s/^$2 //p" "$1/INSTALL-INFO" 2>/dev/null | head -1; }

# Points bin at installs/ID, in one rename.
switch_to() {
    ln -sfn "installs/$1" "$here/.bin-next"
    mv -T "$here/.bin-next" "$bin"
}

# The lock is held by flock(1), which runs this script again with
# INSTALL_SH_LOCKED set. `-o` keeps the lock's descriptor from the script's
# children: a compile server that a build starts outlives the install.
mkdir -p "$installs"
if [ -z "${INSTALL_SH_LOCKED:-}" ]; then
    status=0
    INSTALL_SH_LOCKED=1 flock -n -E 75 -o "$installs/.lock" "$0" "${args[@]}" || status=$?
    if [ "$status" = 75 ]; then die "another install is running"; fi
    exit "$status"
fi

# A bin/ that install.sh did not make becomes an install without a commit.
if [ -d "$bin" ] && [ ! -L "$bin" ]; then
    legacy="00000000-000000-legacy"
    [ -e "$installs/$legacy" ] && die "$installs/$legacy exists; move bin/ away by hand"
    mv "$bin" "$installs/$legacy"
    printf 'commit unknown\nmade before install.sh\n' > "$installs/$legacy/INSTALL-INFO"
    switch_to "$legacy"
    say "bin/ was made before install.sh; it is now installs/$legacy"
fi

current=""
if [ -L "$bin" ]; then current=$(basename "$(readlink "$bin")"); fi

case $mode in
    status)
        if [ -z "$current" ]; then say "nothing is installed"; exit 0; fi
        echo "bin -> installs/$current"
        cat "$installs/$current/INSTALL-INFO"
        echo "kept: $(find "$installs" -mindepth 1 -maxdepth 1 -type d ! -name '.*' -printf '%f ' | tr ' ' '\n' | sort | tr '\n' ' ')"
        exit 0 ;;
    rollback)
        [ -n "$current" ] || die "nothing is installed"
        previous=$(info "$installs/$current" previous)
        [ -n "$previous" ] || die "installs/$current records no install it replaced"
        [ -f "$installs/$previous/main.exe" ] || die "installs/$previous is gone"
        switch_to "$previous"
        say "bin -> installs/$previous (was installs/$current)"
        exit 0 ;;
    use)
        [ -f "$installs/$target/main.exe" ] || die "installs/$target is not an install"
        switch_to "$target"
        say "bin -> installs/$target${current:+ (was installs/$current)}"
        exit 0 ;;
esac

# 1. The commit, and whether it may replace the installed one.
cd "$here"
commit=$(git rev-parse --verify "$rev^{commit}") || die "$rev is not a commit"
if [ "$rev" = HEAD ] && [ -n "$(git status --porcelain --untracked-files=no)" ]; then
    die "the tree has uncommitted changes, which would not be installed; commit them, or pass --rev"
fi
short=$(git rev-parse --short "$commit")
installed=""
if [ -n "$current" ]; then installed=$(info "$installs/$current" commit); fi
if [ "$force" = 0 ] && [ -n "$installed" ] && [ "$installed" != unknown ] \
       && git cat-file -e "$installed^{commit}" 2>/dev/null; then
    if [ "$installed" = "$commit" ]; then
        die "$short is installed already (--force installs it again)"
    fi
    if [ "$installed" != "$commit" ] && ! git merge-base --is-ancestor "$installed" "$commit" 2>/dev/null; then
        die "$short is not newer than the installed $(git rev-parse --short "$installed" 2>/dev/null || echo "$installed"): the installed commit is not an ancestor of it (--force installs it anyway)"
    fi
fi

id="$(date +%Y%m%d-%H%M%S)-$short"
work="$installs/.work-$id"
logs="$installs/.logs/$id"
mkdir -p "$work" "$logs"
worktrees=()
cleanup() {
    for w in "${worktrees[@]}"; do git -C "$here" worktree remove --force "$w" > /dev/null 2>&1 || true; done
    rm -rf "$work"
}
trap cleanup EXIT

# Builds the commit in a new worktree NAME with the bjoc COMPILER. Any
# further arguments are VAR=VALUE settings for the build. The caller's
# BJOLANG_COMPILER is not passed on.
build() {
    local name=$1 compiler=$2
    shift 2
    local dir="$work/$name"
    git -C "$here" worktree add --quiet --detach "$dir" "$commit"
    worktrees+=("$dir")
    local start=$SECONDS
    if ! (cd "$dir" && env "$@" BJOLANG_COMPILER="$compiler" BJOLANG_HOME="$staged" "$bjo" build > "$logs/$name.log" 2>&1); then
        die "$name failed to build; see $logs/$name.log"
    fi
    if [ ! -f "$dir/.bjo/build/src/main.exe" ] && [ ! -f "$dir/src/main.exe" ]; then
        die "$name built no main.exe; see $logs/$name.log"
    fi
    say "$name built in $((SECONDS - start)) s"
}

# Stage 1 is built by the installed bjoc, or --seed: the seed.
# - The seed must run on the runtime it compiles against: bjoc shares the
#   runtime with the modules it loads, and .NET does not load a second copy
#   of an assembly. A seed carries its runtime as runtime.NAME.dll beside
#   main.exe. An install's are rewritten into its composite image, so the
#   runtime it was built on is compared instead: the copy in its home.
# - When those copies differ from the tree's runtime, stage 0 is a copy of
#   the seed with the tree's runtime in their place. It runs with
#   ReadyToRun off: a composite image rejects a changed component, and the
#   component assemblies keep their IL.
# - Stage 0 works while the tree's runtime keeps what the seed calls. A
#   runtime that removed or changed it needs a seed built from a commit
#   between the two.
(cd "$tree" && ./build_runtime.sh) > "$logs/build_runtime.log" 2>&1 \
    || die "build_runtime.sh failed; see $logs/build_runtime.log"
seed=""
seeded_by=""
seed_env=()
if [ -n "$seed_arg" ]; then
    [ -f "$seed_arg" ] || die "--seed: $seed_arg is not there"
    seed=$seed_arg
    seeded_by=$seed_arg
elif [ -n "$current" ]; then
    seed="$installs/$current/main.exe"
    seeded_by=$current
else
    die "there is no installed bjoc to build stage 1; run ./bootstrap.sh, or pass --seed"
fi
seed_dir=$(dirname "$seed")
runtime_names=(BjolangRuntime SchemeList BjoString BjoRx)
for name in "${runtime_names[@]}"; do
    carried="$seed_dir/home/runtime/$name.dll"
    [ -f "$carried" ] || carried="$seed_dir/runtime.$name.dll"
    if [ -f "$carried" ] && ! cmp -s "$carried" "$tree/runtime/$name.dll"; then
        cp -a "$seed_dir/." "$work/stage0"
        for n in "${runtime_names[@]}"; do cp "$tree/runtime/$n.dll" "$work/stage0/runtime.$n.dll"; done
        seed="$work/stage0/main.exe"
        seed_env=(DOTNET_ReadyToRun=0)
        seeded_by="$seeded_by on the tree's runtime (stage 0)"
        break
    fi
done
say "installing $short (stage 1 is built by $seeded_by)"

# Copies the tree's library and runtime to the new directory DIR.
copy_installation() {
    mkdir -p "$1/runtime"
    cp -a "$tree/lib" "$1/lib"
    local name ext
    for name in "${runtime_names[@]}"; do
        for ext in dll pdb xml; do
            if [ -f "$tree/runtime/$name.$ext" ]; then cp -a "$tree/runtime/$name.$ext" "$1/runtime/"; fi
        done
    done
}

# 2. The installation stage 1 is built against, and runs on.
staged="$work/stage1-home"
copy_installation "$staged"
say "copied the library and runtime of $tree"

# Stage 1 and stage 2.
build stage1 "$seed" "${seed_env[@]}"
stage1_exe="$work/stage1/.bjo/build/src/main.exe"
[ -f "$stage1_exe" ] || stage1_exe="$work/stage1/src/main.exe"
# The installation it carries, whose library stage 1 compiles from nothing.
staged="$work/home"
copy_installation "$staged"
find "$staged/lib" -type f \( -name '*.dll' -o -name '*.pdb' -o -name '*.bjoi' -o -name '*.bjobuild' \) -delete
build stage2 "$stage1_exe"

# 4. The copy.
candidate="$work/candidate"
image=local
image_flag=--r2r
if [ "${BJOC_PORTABLE:-0}" = 1 ]; then
    image=portable
    image_flag=--r2r-portable
fi
"$here/bundle.sh" "$work/stage2/src" "$candidate" "$image_flag" > "$logs/bundle.log" 2>&1 \
    || die "bundle.sh failed; see $logs/bundle.log"
say "$(tail -1 "$logs/bundle.log")"
# The installation goes with the copy, and the rest runs against it there.
mv "$staged" "$candidate/home"
staged="$candidate/home"

# 5. Stage 3.
build stage3 "$candidate/main.exe"

# 6. The tests. The library the install carries is the one its main.exe
# links: main.exe builds the rest of it first, and the tests must not
# change it.
start=$SECONDS
BJOLANG_HOME="$staged" BJOLANG_SERVE=0 dotnet "$candidate/main.exe" --build-graph "$staged/lib" --quiet \
    > "$logs/std.log" 2>&1 || die "the library failed to build; see $logs/std.log"
say "the library is current ($((SECONDS - start)) s)"
library() { (cd "$staged" && find lib runtime -type f -printf '%p %s %T@\n' | sort | md5sum); }
if [ "$tests" = 1 ]; then
before=$(library)
start=$SECONDS
(cd "$tree" && BJOLANG_HOME="$staged" BJOLANG_COMPILER="$candidate/main.exe" PYTHONUNBUFFERED=1 \
     timeout 1200 ./run_tests.py > "$logs/run_tests.log" 2>&1) || true
gate=$(python3 "$work/stage1/check-failures.py" "$logs/run_tests.log" "$work/stage1/install-known-failures.txt") || {
    printf '%s\n' "$gate" | sed 's/^/install.sh: /'
    die "run_tests.py: see $logs/run_tests.log"
}
say "run_tests.py passed in $((SECONDS - start)) s"
start=$SECONDS
(cd "$tree" && BJOLANG_HOME="$staged" BJOLANG_COMPILER="$candidate/main.exe" timeout 1200 ./run_bjo_tests.py > "$logs/run_bjo_tests.log" 2>&1) \
    || die "run_bjo_tests.py failed; see $logs/run_bjo_tests.log"
grep -q "Everything bjo was asked to do, it did." "$logs/run_bjo_tests.log" \
    || die "run_bjo_tests.py did not pass whole; see $logs/run_bjo_tests.log"
[ "$(library)" = "$before" ] || die "the tests changed the library in $staged"
say "run_bjo_tests.py passed in $((SECONDS - start)) s"
fi

# 7. The install.
{
    echo "commit $commit"
    echo "subject $(git log -1 --format=%s "$commit")"
    echo "installed $(date -Iseconds)"
    echo "image $image"
    if [ "$tests" = 0 ]; then echo "tests none"; fi
    echo "built-by ${seed_arg:-${current:-unknown}}"
    if [ -n "$current" ]; then echo "previous $current"; fi
} > "$candidate/INSTALL-INFO"
mv "$candidate" "$installs/$id"
switch_to "$id"
rm -rf "$logs"
say "bin -> installs/$id"

# Old installs, oldest first, past the newest KEEP. The installed one is kept.
mapfile -t all < <(find "$installs" -mindepth 1 -maxdepth 1 -type d ! -name '.*' -printf '%f\n' | sort)
excess=$(( ${#all[@]} - keep ))
for old in "${all[@]}"; do
    [ "$excess" -gt 0 ] || break
    [ "$old" = "$id" ] && continue
    rm -rf "${installs:?}/$old"
    excess=$((excess - 1))
done
