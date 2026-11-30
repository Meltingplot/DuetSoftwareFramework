#!/usr/bin/env python3
"""Table of the upstream commits of a sync that change the job or macro path (U8 of design/job-path-regression-plan.md)

Usage: upstream-sync-table.py [<range>]
  <range>  upstream commits of the sync, default HEAD^1..HEAD^2 (run it on the merge commit of the sync branch).
           Before the merge: origin/v3.7-dev..upstream/v3.7-dev

Prints a Markdown table for the body of the sync PR with one line per upstream commit that changes src/DuetControlServer/Files/,
src/DuetControlServer/Codes/ or src/DuetControlServer/Link/Channel/. The columns "Muster" (J1 to J8 of section 3 of the plan) and
"Test" are left for the person who does the sync: the test must run the change in the origin the CHX uses (for example M24 from a macro
that returns with M99, not only from HTTP). "Stichworte" only lists which job codes and names occur in the added or removed lines, it does
not classify anything
"""

import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
PATHS = ['src/DuetControlServer/Files/', 'src/DuetControlServer/Codes/', 'src/DuetControlServer/Link/Channel/']

# Codes and names of the job control in the CHX (section 3 of the plan) and the DSF parts that handle them
KEYWORDS = [
    ('M0', r'\bM0\b|case 0:'), ('M1', r'\bM1\b|case 1:'), ('M2', r'\bM2\b|case 2:'), ('M24', r'\bM24\b|case 24:'), ('M25', r'\bM25\b|case 25:'),
    ('M226', r'\bM226\b|case 226:'), ('M957', r'\bM957\b'), ('M98', r'\bM98\b'), ('M99', r'\bM99\b'), ('abort', r'\babort\b|Abort'),
    ('Pause', r'Pause'), ('Resume', r'Resume'), ('CancellationToken', r'CancellationToken|\.Token\b'), ('await', r'\bawait\b'),
]


def git(*args: str) -> str:
    return subprocess.run(['git', '-C', str(ROOT), *args], capture_output=True, text=True, check=True).stdout


def main() -> int:
    if len(sys.argv) > 2 or sys.argv[1:2] and sys.argv[1].startswith('-'):
        print(__doc__)
        return 2
    commit_range = sys.argv[1] if len(sys.argv) > 1 else 'HEAD^1..HEAD^2'
    try:
        commits = git('log', '--no-merges', '--reverse', '--format=%h%x09%s', commit_range, '--', *PATHS).splitlines()
    except subprocess.CalledProcessError as e:
        print(e.stderr.strip() or f'Cannot list {commit_range}')
        return 2

    print('| Upstream-Commit | Titel | Dateien | Stichworte im Diff | Muster (J1-J8) | Test im Ursprung der CHX |')
    print('|---|---|---|---|---|---|')
    for line in commits:
        commit, title = line.split('\t', 1)
        files = git('diff-tree', '--no-commit-id', '--name-only', '-r', commit, '--', *PATHS).split()
        diff = git('show', '--format=', '-U0', commit, '--', *PATHS)
        changed = '\n'.join(text for text in diff.splitlines() if text[:1] in '+-' and not text.startswith(('+++', '---')))
        keywords = [name for name, pattern in KEYWORDS if re.search(pattern, changed)]
        names = ', '.join(f'`{Path(path).name}`' for path in files)
        title = title.replace('|', '\\|')
        print(f'| {commit} | {title} | {names} | {", ".join(keywords) or "-"} | ? | ? |')
    if not commits:
        print('| - | No upstream commit in this range changes the job or macro path | | | | |')
    return 0


if __name__ == '__main__':
    sys.exit(main())
