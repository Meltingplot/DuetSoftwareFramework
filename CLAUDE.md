# CLAUDE.md

## References

- **Duet3D wiki content**: https://github.com/Duet3D/wiki-content — source for the official Duet3D documentation (G-code dictionary, object model, RepRapFirmware and DSF behaviour). If a clone exists at `../wiki-content`, pull it and search there.
- **RepRapFirmware source**: https://github.com/Meltingplot/RepRapFirmware — our RRF fork, what the firmware actually does on the other side of the SBC link.

## No guessing

Do not guess. This applies to everything: G-code semantics, parameters and replies, object model keys, DSF and RRF behaviour, and the SBC protocol. Before writing, changing, or explaining any of it, including in tests, commits, PRs and replies:

1. Check the code that actually runs: the DSF source (`src/`) for how DSF parses and handles it, and the RRF source (link above) for what the firmware does.
2. Check the Duet3D wiki content (link above) for what is documented: the command, its parameters, and the expected output.
3. Name the file and line or wiki page that each statement rests on, instead of stating it from memory.

If the code and the docs disagree, or neither covers the case, say so explicitly instead of filling the gap with an assumption.

## Reuse

Do not solve a problem a second time. Before writing new code (a helper, a wait, a parser, a test fixture, a fake firmware part, a fix), search DSF, the RRF fork and `src/UnitTests` for a solution that already exists.

- If one exists, use it or extend it. Do not copy it with changes, and do not write a second version next to it.
- If it cannot be used, say why in the commit or PR: name the existing solution (file and line) and the constraint that stops it.
- If that constraint is a gap or a defect of the existing solution, fix it there and use it. If that does not fit into the same PR, record the duplication and the constraint in `design/open-findings.md`.

## Bug fixes

Write fixes the way upstream (Christian Hammacher) would. Upstream usually fixes the same bug soon after us, and a fix built the same way merges cleanly or can be replaced by upstream's without surprises.

1. Fix the code that produces the wrong state, not the code that receives it. If the protocol is wrong, fix RRF and DSF together. A fix that has to guess which event belongs to what sits on the wrong side.
2. Find a path that already works (USB vs SPI, v3.6, reset vs new instance, RRF behaviour) and make the broken path do the same.
3. Keep state on the object whose lifetime it shares. Pass missing context as a parameter even if that changes a signature in several files. No side tables, no lookups.
4. Prefer removing code (a second writer, an old workaround) over adding counters, heuristics or diagnostics.
5. Choose the simplest invariant that removes the bug, and state any behaviour change in the commit.
6. Commit title `Fixed <symptom> [when <condition>]`, one body line per change, forum thread if there is one.
7. Every fix comes with unit tests in fork-only files under `src/UnitTests`, so an upstream fix for the same bug can be checked against them.
8. When upstream fixes the same bug, switch to upstream's fix. If a case is still broken, fix that case at its source; do not keep the old fork fix on top as a safety net.
9. Model the unit that RRF has. When RRF treats several steps as one (for example one print over the files chained with M32), make them one unit in DSF too: one loop pass, one object, one end path. A flag carried from one pass or object to the next, or a second copy of an end or cleanup path, shows that DSF splits where RRF does not. Restructure instead of bridging the gap (#313).

## Git workflow

Every feature goes through a feature branch and a pull request. Never commit feature work directly to `v3.6-dev`, `v3.7-dev`, or any other integration branch.

1. Before starting a feature, create a branch from the target integration branch (for example `feature/<short-name>`) and commit there.
2. When the work is complete and tests pass, push the branch and open a PR against the integration branch with `gh pr create`.
3. The feature lands on the integration branch only by merging the PR, never by a direct commit or push.

If a commit was made on an integration branch by mistake and has not been pushed, move it to a feature branch first (`git branch feature/<name>` then `git reset --hard <previous commit>` on the integration branch).

## Versioning rules

Fork versions have the form `<Duet3D version>+mp.N`, for example `3.7.0-rc.2+mp.7`. This covers the DSF version in `src/Directory.Build.props` and the DWC tag pinned in `pkg/dwc-version`.

- Never change the Duet3D version part (`3.7.0-rc.2`). It changes only when an upstream merge brings in a new Duet3D version; the next fork release of that version is `+mp.1`.
- A new release, including a request for a "new rc", only increments `+mp.N`, counting on from the last fork tag of the current Duet3D version (`git tag -l 'v<version>+mp.*'`).
- DSF and DWC count `+mp.N` independently, so DSF `3.7.0-rc.2+mp.7` can ship DWC `3.7.0-rc.2+mp.6`.
