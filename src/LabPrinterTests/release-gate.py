#!/usr/bin/env python3
"""Show which lab checks a DSF tag still needs (R1 of design/job-path-regression-plan.md)

Usage: release-gate.py [--r2-base <tree-ish>] [--r3-base <tree-ish>] [<candidate>]
  <candidate>  commit that is to be tagged (default HEAD)
  --r2-base    DSF tree of the last passed release smoke (R2). Default: the last line "DSF-Baum (R2): <hash>" in section 14 of
               design/lab-test-plan.md
  --r3-base    DSF tree of the last passed M-5 (R3). Default: the last line "DSF-Baum (R3): <hash>" there

Decided by Tim on 2026-11-30 (D2, D3 in section 8 of the plan):
  R2  Every tag, DSF-only rcs too, needs a passed release smoke on the candidate (block 0, E, RG with --side-load) once code that ships
      changed since the last one. Shipping code is src/ without src/UnitTests, src/LabPrinterTests and Markdown files; a change of
      src/Directory.Build.props that only touches <Version> does not count.
  R3  When the job path changed since the last passed M-5, M-5 runs before the tag (stage 4, Tim on site), and its virtual sequence
      must pass in the unit tests.
The only way around an open check is an entry in section 14 that names the candidate's tree in a line "Ausnahme (R1): <hash>" and states
the risk in plain words.

Exit code: 0 no check open (or an exception is recorded), 1 a check is open, 2 a tree cannot be resolved
"""

import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
PLAN = ROOT / 'design' / 'lab-test-plan.md'

# Code that ships, compared between trees. git diff takes trees as well as commits
SHIPPING = ['src/', ':(exclude)src/UnitTests/', ':(exclude)src/LabPrinterTests/', ':(exclude,glob)**/*.md']
VERSION_FILE = 'src/Directory.Build.props'

# The job path of R3 (plan section 4, R3). MCodeHandler.cs counts as a whole, because its job codes (M0, M1, M2, M24, M25, M226, M32, ...)
# share helpers with the other codes and a diff cannot be told apart reliably
JOB_PATH = [
    'src/DuetControlServer/Files/JobProcessor.cs',
    'src/DuetControlServer/Files/MacroFile.cs',
    'src/DuetControlServer/Files/CodeFile.cs',
    'src/DuetControlServer/Codes/Handlers/MCodeHandler.cs',
    'src/DuetControlServer/Link/Channel/',
]

# Pins that ship with or next to DSF, shown for information: firmware/ follows the scope "Neues RRF-Release" of section 4, the CHX configuration
# is checked by the unit tests in CI (K3)
PINS = ['firmware/', 'config/', 'pkg/dwc-version', 'pkg/firmware-version']


def git(*args: str) -> subprocess.CompletedProcess:
    return subprocess.run(['git', '-C', str(ROOT), *args], capture_output=True, text=True)


def tree_of(name: str) -> str | None:
    result = git('rev-parse', '--verify', '-q', f'{name}^{{tree}}')
    return result.stdout.strip() if result.returncode == 0 else None


def section_14() -> str:
    text = PLAN.read_text(encoding='utf-8')
    start = text.find('\n## 14.')
    return text[start:] if start >= 0 else ''


def last_tree(field: str) -> str | None:
    """Last tree named in a line '<field>: <hash>' of section 14, in document order (the runs are listed oldest first)"""
    found = re.findall(rf'^{re.escape(field)}:\s*([0-9a-f]{{7,40}})\b', section_14(), re.MULTILINE)
    return found[-1] if found else None


def exception_for(tree: str) -> str | None:
    """Heading of the section 14 entry that records an exception for this tree"""
    heading = None
    for line in section_14().splitlines():
        if line.startswith('### '):
            heading = line[4:].strip()
        match = re.match(r'^Ausnahme \(R1\):\s*([0-9a-f]{7,40})\b', line)
        if match and tree.startswith(match.group(1)):
            return heading or '(without heading)'
    return None


def changed(base: str, candidate: str, paths: list) -> list:
    """Changed files as (status, path), without a version-only change of src/Directory.Build.props"""
    result = git('diff', '--name-status', '--no-renames', base, candidate, '--', *paths)
    files = [tuple(line.split('\t', 1)) for line in result.stdout.splitlines() if '\t' in line]
    if any(path == VERSION_FILE for _, path in files):
        diff = git('diff', '-U0', base, candidate, '--', VERSION_FILE).stdout
        lines = [line for line in diff.splitlines() if line[:1] in '+-' and not line.startswith(('+++', '---'))]
        if lines and all(re.fullmatch(r'[+-]\s*<Version>[^<]*</Version>\s*', line) for line in lines):
            files = [(status, path) for status, path in files if path != VERSION_FILE]
    return files


def stat(base: str, candidate: str, files: list) -> str:
    return git('diff', '--stat=120', base, candidate, '--', *[path for _, path in files]).stdout.rstrip()


def main() -> int:
    arguments = sys.argv[1:]
    options = {}
    while arguments[:1] and arguments[0] in ('--r2-base', '--r3-base'):
        if len(arguments) < 2:
            print(__doc__)
            return 2
        options[arguments[0]] = arguments[1]
        arguments = arguments[2:]
    if len(arguments) > 1 or arguments[:1] and arguments[0].startswith('-'):
        print(__doc__)
        return 2
    candidate_name = arguments[0] if arguments else 'HEAD'

    candidate = tree_of(candidate_name)
    if candidate is None:
        print(f'Cannot resolve the candidate {candidate_name}')
        return 2
    revision = git('rev-parse', '--short', f'{candidate_name}^{{commit}}').stdout.strip()
    print(f'Candidate {candidate_name} ({revision}), tree {candidate}')
    if git('status', '--porcelain', '--', *SHIPPING).stdout.strip() and candidate_name == 'HEAD':
        print('  Note: the working tree has uncommitted changes in shipping code, they are not part of the candidate')

    is_open = False
    for gate, option, field, paths, what in (
            ('R2', '--r2-base', 'DSF-Baum (R2)', SHIPPING, 'release smoke: block 0, E, RG with --side-load of the candidate (lab-test-plan.md section 4)'),
            ('R3', '--r3-base', 'DSF-Baum (R3)', JOB_PATH, 'M-5 on the machine (stage 4, Tim on site) and its virtual sequence in the unit tests')):
        base_name = options.get(option) or last_tree(field)
        print()
        if base_name is None:
            print(f'{gate}: no passed run recorded ("{field}: <hash>" in section 14), so {what} is needed')
            is_open = True
            continue
        base = tree_of(base_name)
        if base is None:
            print(f'{gate}: cannot resolve the base {base_name}, fetch it or pass {option}')
            return 2
        files = changed(base, candidate, paths)
        if not files:
            print(f'{gate}: no change since the last passed run (tree {base[:12]}), not needed')
            continue
        print(f'{gate}: {len(files)} file(s) changed since the last passed run (tree {base[:12]}), so {what} is needed')
        print(stat(base, candidate, files))
        is_open = True

    # Pins, for information
    base = tree_of(options.get('--r2-base') or last_tree('DSF-Baum (R2)') or '')
    if base is not None:
        pins = changed(base, candidate, PINS)
        if pins:
            print()
            print('Pins changed since the last release smoke (scope of section 4, for information):')
            for status, path in pins:
                print(f'  {status} {path}')

    print()
    if not is_open:
        print('No check open')
        return 0
    exception = exception_for(candidate)
    if exception is not None:
        print(f'Checks open, but section 14 records an exception for this tree: "{exception}"')
        return 0
    print('Checks open: run them on the candidate and record the result with "DSF-Baum (R2|R3): <tree>" in section 14, '
          f'or record an exception "Ausnahme (R1): {candidate}" with the risk in plain words')
    return 1


if __name__ == '__main__':
    sys.exit(main())
