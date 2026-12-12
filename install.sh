#!/bin/bash
# install.sh: builds bjoc from a commit, checks it, and installs it as bin/
# with the standard library and runtime it was checked with. Nothing else
# writes bin/.
#
# Usage:
#   install.sh [--rev REV] [--force] [--keep N]
#   install.sh --rollback
#   install.sh --use ID
#   install.sh --status
#
# - --rev REV: the commit to install, HEAD by default. Uncommitted changes are
#   never installed: with REV HEAD, a tree with changes to tracked files is
#   rejected.
# - --force: installs a commit that is not newer than the installed one, or
#   a Bjolang tree whose commit is not.
# - --keep N: how many installs to keep, 3 by default. The installed one is
#   always kept.
# - --rollback: makes bin/ the install it replaced again. Nothing is built.
# - --use ID: makes bin/ the kept install installs/ID, as after --rollback.
# - --status: prints what bin/ is.
#
# The steps. Any that fails leaves bin/ as it was.
# 1. Rejects REV unless the installed commit is an ancestor of it, and the
#    Bjolang tree unless it has no uncommitted changes to tracked files and
#    the installed Bjolang commit is an ancestor of its HEAD (--force skips
#    the ancestor checks). An install with no commit recorded may be
#    replaced by any.
# 2. The installation the install carries (`home`): a copy of the Bjolang
#    tree's lib/ and runtime assemblies (bin/compiler), with their file
#    times, after build_compiler.sh has brought the runtime up to date.
#    Every step below builds and tests against it (BJOLANG_HOME), so the
#    standard library bjoc runs on is the one it compiles against.
#    `home/fallback-compiler` names the tree's F# compiler, which bjoc hands
#    what it cannot build to.
#    Stage 1: checks REV out in a worktree of its own, and builds it with
#    the installed bjoc (the F# compiler when there is none).
# 3. Stage 2: builds REV again, in a second worktree, with stage 1 and the
#    F# fallback off (BJOC_FALLBACK). This is what is installed.
# 4. bundle.sh --r2r makes a copy of stage 2 that runs from any directory.
# 5. Stage 3: the copy builds REV once more, with the fallback off.
# 6. The copy runs the full run_tests.py and run_bjo_tests.py in the
#    Bjolang tree. A run_tests.py failure, of a check or of a numbered
#    test, must be listed in REV's install-known-failures.txt;
#    run_bjo_tests.py must pass whole. The library in `home` must be
#    current before them (build_std.sh in the tree makes it so), and they
#    must leave it as it was.
# 7. The copy goes to installs/ID, with INSTALL-INFO, and bin becomes a
#    symbolic link to it, in one rename.
#
# - ID is the time and the commit, as 20261212-133000-3fc334c.
# - A running compile server of the old install is not reused: a server's
#   identity includes the newest file time of the compiler's directory
#   (`identity` in serve-client.bjo).
# - The logs of a run are in installs/.logs/ID. Those of a run that failed
#   are kept.
# - The Bjolang tree is $BJOLANG_TREE, else ../Bjolang. The tests run in it
#   against the install's `home`, and INSTALL-INFO records its commit.
# - An installed bjoc uses its `home` unless BJOLANG_HOME names another
#   installation (`installation` in driver.bjo).
# - One install runs at a time (flock on installs/.lock).
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
tree=$(cd "${BJOLANG_TREE:-$here/../Bjolang}" && pwd)
bjo="$tree/bjo/bjo"
installs="$here/installs"
bin="$here/bin"

args=("$@")
rev=HEAD
force=0
keep=3
mode=install
while [ $# -gt 0 ]; do
    case $1 in
        --rev) rev=$2; shift 2 ;;
        --force) force=1; shift ;;
        --keep) keep=$2; shift 2 ;;
        --rollback) mode=rollback; shift ;;
        --use) mode=use; target=$2; shift 2 ;;
        --status) mode=status; shift ;;
        *) echo "usage: install.sh [--rev REV] [--force] [--keep N] | --rollback | --use ID | --status" >&2; exit 2 ;;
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
if [ -n "$(git -C "$tree" status --porcelain --untracked-files=no)" ]; then
    die "$tree has uncommitted changes; commit them first, so that the install's library is a commit"
fi
bjolang=$(git -C "$tree" rev-parse HEAD)
installed_bjolang=""
if [ -n "$current" ]; then installed_bjolang=$(info "$installs/$current" bjolang | cut -d' ' -f1); fi
if [ "$force" = 0 ] && [ -n "$installed_bjolang" ] && [ "$installed_bjolang" != "$bjolang" ]; then
    if ! git -C "$tree" merge-base --is-ancestor "$installed_bjolang" "$bjolang" 2>/dev/null; then
        die "$tree is at $(git -C "$tree" rev-parse --short HEAD), which is not newer than the installed Bjolang $(git -C "$tree" rev-parse --short "$installed_bjolang" 2>/dev/null || echo "$installed_bjolang") (--force installs it anyway)"
    fi
fi
installed=""
if [ -n "$current" ]; then installed=$(info "$installs/$current" commit); fi
if [ "$force" = 0 ] && [ -n "$installed" ] && [ "$installed" != unknown ]; then
    if [ "$installed" = "$commit" ] && [ "$installed_bjolang" = "$bjolang" ]; then
        die "$short with Bjolang $(git -C "$tree" rev-parse --short HEAD) is installed already (--force installs it again)"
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

# Builds the commit in a new worktree NAME with COMPILER (empty: the F#
# compiler), and FALLBACK (empty: the F# fallback stays on). The caller's
# BJOLANG_COMPILER and BJOC_FALLBACK are not passed on.
build() {
    local name=$1 compiler=$2 fallback=$3
    local dir="$work/$name"
    git -C "$here" worktree add --quiet --detach "$dir" "$commit"
    worktrees+=("$dir")
    local start=$SECONDS
    local vars=(-u BJOLANG_COMPILER -u BJOC_FALLBACK)
    if [ -n "$compiler" ]; then vars+=("BJOLANG_COMPILER=$compiler"); fi
    if [ -n "$fallback" ]; then vars+=("BJOC_FALLBACK=$fallback"); fi
    if ! (cd "$dir" && env "${vars[@]}" BJOLANG_HOME="$staged" "$bjo" build > "$logs/$name.log" 2>&1); then
        die "$name failed to build; see $logs/$name.log"
    fi
    [ -f "$dir/src/main.exe" ] || die "$name built no src/main.exe; see $logs/$name.log"
    say "$name built in $((SECONDS - start)) s"
}

seed=""
if [ -n "$current" ]; then seed="$installs/$current/main.exe"; fi
say "installing $short with Bjolang $(git -C "$tree" rev-parse --short HEAD) (stage 1 is built by ${current:-the F# compiler})"
nofallback=/nonexistent/Bjolang.dll

# 2. The installation it carries.
(cd "$tree" && ./build_compiler.sh) > "$logs/build_compiler.log" 2>&1 \
    || die "build_compiler.sh failed; see $logs/build_compiler.log"
fsharp=$(cd "$tree" && ./build_compiler.sh --path)
staged="$work/home"
mkdir -p "$staged/bin/compiler"
cp -a "$tree/lib" "$staged/lib"
for name in BjolangRuntime SchemeList BjoString BjoRx; do
    for ext in dll pdb xml; do
        if [ -f "$tree/bin/compiler/$name.$ext" ]; then cp -a "$tree/bin/compiler/$name.$ext" "$staged/bin/compiler/"; fi
    done
done
printf '%s\n' "$fsharp" > "$staged/fallback-compiler"
say "copied the library and runtime of $tree"

# Stage 1 and stage 2.
build stage1 "$seed" "$fsharp"
build stage2 "$work/stage1/src/main.exe" "$nofallback"

# 4. The copy.
candidate="$work/candidate"
"$here/bundle.sh" "$work/stage2/src" "$candidate" --r2r > "$logs/bundle.log" 2>&1 \
    || die "bundle.sh failed; see $logs/bundle.log"
say "$(tail -1 "$logs/bundle.log")"
# The installation goes with the copy, and the rest runs against it there.
mv "$staged" "$candidate/home"
staged="$candidate/home"

# 5. Stage 3.
build stage3 "$candidate/main.exe" "$nofallback"

# 6. The tests. The library the install carries is the one its main.exe
# links, so it must be current before them, and nothing may change it.
dotnet "$candidate/main.exe" --build-graph "$staged/lib" --dry-run > "$logs/std-check.log" 2>&1 \
    || die "the library check failed; see $logs/std-check.log"
grep -q '^Graph: [0-9]* modules, 0 to build' "$logs/std-check.log" \
    || die "the library copied from $tree is not current: $(grep -m1 '^Graph:' "$logs/std-check.log"); run build_std.sh there first"
library() { (cd "$staged" && find lib bin -type f -printf '%p %s %T@\n' | sort | md5sum); }
before=$(library)
start=$SECONDS
(cd "$tree" && BJOLANG_HOME="$staged" BJOLANG_COMPILER="$candidate/main.exe" PYTHONUNBUFFERED=1 \
     timeout 1200 ./run_tests.py > "$logs/run_tests.log" 2>&1) || true
python3 - "$logs/run_tests.log" "$work/stage1/install-known-failures.txt" <<'EOF' || die "run_tests.py: see $logs/run_tests.log"
import re, sys
text = re.sub(r'\x1b\[[0-9;]*m', '', open(sys.argv[1], errors='replace').read())
if '=== Summary ===' not in text:
    print('install.sh: run_tests.py did not finish')
    sys.exit(1)
summary = text[text.index('=== Summary ==='):]
if not re.search(r'^Skipped:\s+0$', summary, re.M):
    print('install.sh: run_tests.py skipped groups')
    sys.exit(1)
known = set()
for line in open(sys.argv[2]):
    line = line.strip()
    if line and not line.startswith('#'):
        known.add(line)
found, section = [], None
for line in summary.splitlines():
    m = re.match(r'=== (.*) ===$', line)
    if m:
        f = re.match(r'(.*) Failures$', m.group(1))
        section = f.group(1) if f else None
    elif section and line.startswith('  ') and not line.startswith('   '):
        found.append(f'{section}: {line.strip().split(": ")[0]}')
# The numbered tests that failed are under "Failure Details", one
# FAIL_COMPILE, FAIL_RUN or FAIL_LOGIC line each.
programs = []
for kind, name in re.findall(r'^FAIL_(COMPILE|RUN|LOGIC): (\S+)', summary, re.M):
    programs.append(f'{"Compile" if kind == "COMPILE" else "Run"}: {name}')
found += sorted(set(programs))
counts = [int(x) for x in re.findall(r'^(?:Compile|Execution) failures:\s+(\d+)$', summary, re.M)]
if len(counts) != 2 or sum(counts) != len(set(programs)):
    print(f'install.sh: run_tests.py reports {sum(counts)} failed numbered tests, and names {len(set(programs))}')
    sys.exit(1)
new = [f for f in found if f not in known]
for f in new:
    print(f'install.sh: a failure not in install-known-failures.txt: {f}')
sys.exit(1 if new else 0)
EOF
say "run_tests.py passed in $((SECONDS - start)) s"
start=$SECONDS
(cd "$tree" && BJOLANG_HOME="$staged" BJOLANG_COMPILER="$candidate/main.exe" timeout 1200 ./run_bjo_tests.py > "$logs/run_bjo_tests.log" 2>&1) \
    || die "run_bjo_tests.py failed; see $logs/run_bjo_tests.log"
grep -q "Everything bjo was asked to do, it did." "$logs/run_bjo_tests.log" \
    || die "run_bjo_tests.py did not pass whole; see $logs/run_bjo_tests.log"
[ "$(library)" = "$before" ] || die "the tests changed the library in $staged"
say "run_bjo_tests.py passed in $((SECONDS - start)) s"

# 7. The install.
{
    echo "commit $commit"
    echo "subject $(git log -1 --format=%s "$commit")"
    echo "installed $(date -Iseconds)"
    echo "built-by ${current:-the F# compiler}"
    echo "bjolang $bjolang"
    echo "bjolang-tree $tree"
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
