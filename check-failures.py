#!/usr/bin/env python3
# check-failures.py LOG KNOWN...: checks a run_tests.py log against lists of
# failures that are allowed.
#
# - LOG is the output of a whole run_tests.py run, colours and all.
# - Each KNOWN file lists allowed failures, one per line, as SECTION: NAME
#   (see install-known-failures.txt). Lines starting with # are comments.
# - A numbered test that failed is "Compile: FILE" or "Run: FILE", from the
#   FAIL_COMPILE, FAIL_RUN and FAIL_LOGIC lines of the summary.
# - Prints one line for each failure no list allows:
#   "a failure not in the known lists: SECTION: NAME". Exits with 1.
# - Exits with 2 when the log is not of a whole run: it has no summary, a
#   group was skipped, or the counts of failed numbered tests do not match
#   the tests it names.
# - Exits with 0 otherwise.
#
# Used by install.sh and by the `test` task (tasks.bjo).
import re
import sys

if len(sys.argv) < 3:
    print("usage: check-failures.py LOG KNOWN...", file=sys.stderr)
    sys.exit(2)

text = re.sub(r'\x1b\[[0-9;]*m', '', open(sys.argv[1], errors='replace').read())
if '=== Summary ===' not in text:
    print('run_tests.py did not finish')
    sys.exit(2)
summary = text[text.index('=== Summary ==='):]
if not re.search(r'^Skipped:\s+0$', summary, re.M):
    print('run_tests.py skipped groups')
    sys.exit(2)

known = set()
for path in sys.argv[2:]:
    for line in open(path):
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

programs = set()
for kind, name in re.findall(r'^FAIL_(COMPILE|RUN|LOGIC): (\S+)', summary, re.M):
    programs.add(f'{"Compile" if kind == "COMPILE" else "Run"}: {name}')
found += sorted(programs)

counts = [int(x) for x in re.findall(r'^(?:Compile|Execution) failures:\s+(\d+)$', summary, re.M)]
if len(counts) != 2 or sum(counts) != len(programs):
    print(f'run_tests.py reports {sum(counts)} failed numbered tests, and names {len(programs)}')
    sys.exit(2)

new = [f for f in found if f not in known]
for f in new:
    print(f'a failure not in the known lists: {f}')
sys.exit(1 if new else 0)
