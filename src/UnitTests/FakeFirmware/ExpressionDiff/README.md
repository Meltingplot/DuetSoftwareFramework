# Expression evaluator differential test

Fork-only (Meltingplot). `FakeExpressionEvaluatorDiffTests` evaluates each expression of the corpora here with the fake firmware's
evaluator (`FakeExpressionEvaluator.cs`) and compares the result with the output of RRF's real `ExpressionParser`, which is checked in
next to each corpus. CI does not build RRF.

## Files

| Corpus | Expected output | Content |
|---|---|---|
| `cases.txt` | `cases.rrf.txt` | Expressions of the fake evaluator's own tests, the expression-fuzz seeds that use only shared values, and edge cases: number literals and formatting, int/uint/float promotion, operators, strings (also non-ASCII), arrays, null, object model arrays, functions, and error messages |
| `chx-evaluate.txt` | `chx-evaluate.rrf.txt` | The distinct expressions of `config/chx350-config` (sys, macros, filaments) that use no variable, object model value or channel constant, and none of `fileexists`, `fileread`, `datetime` or `random` |
| `chx-parse.txt` | `chx-parse.rrf.txt` | Every distinct expression of the CHX configuration, parsed without evaluation |

- The CHX corpora are written by the explicit test `WriteChxCorpora` from the pinned configuration.
- `regenerate.sh` builds `Tools/expression-fuzz/build/expression-diff` in the RRF submodule and writes the three `*.rrf.txt` files.
- The checked-in output was made at RRF `00da63feb` with RRFLibraries `8bfd1fe`. The tool itself is on the RRF branch
  `tools/expression-diff`, which is `00da63feb` plus the tool and changes no firmware source. Until the RRF pin contains the tool, check
  out that branch in the submodule before running `regenerate.sh`.
- Run `regenerate.sh` after a corpus changes, and after the RRF pin changes. Then run the test: every difference it shows is either a
  change in RRF that the fake has to follow, or a fake bug.

## Line format

One output line per expression. Empty lines and lines that start with `//` are skipped.

- `<type> <text>`: the value, as the SBC interface evaluates an expression (`Parse` and `CheckForExtraCharacters`).
  - `<text>` is `AppendAsString` without quotes, as echo prints it.
  - `<type>` is `null`, `bool`, `char`, `int`, `uint`, `uint64`, `float(<digits>)`, `string`, `array` or `object`.
  - `<digits>` is the digit count of the float (`ExpressionValue::param`), which decides how it is printed.
- `error <message>`: the `GCodeException` text that RRF sends to DSF, without a column.
- `parsed` (chx-parse only): the expression parses without evaluation.

`firmware/RepRapFirmware/Tools/expression-diff/README.md` in the RRF submodule describes the RRF side, including its host caveats.

## Shared setup

Both sides evaluate every expression in the same state: the values of `Initialise()`, `SetUpBuffer()` and the object model tables of
`Tools/expression-fuzz/expression_fuzz.cpp`. The fake gets them from `FakeExpressionEvaluatorDiffTests.HarnessContext`.

| Kind | Values |
|---|---|
| Global variables | `count` 3, `name` "global name", `temps` [1.5, 2.25, -4], `matrix` [[1,2],[3,"four"],[]], `flag` true, `nothing` null |
| `job.file.customInfo` | `slicer` "PrusaSlicer 2.9", `layers` 120 |
| Local variables | `i` 7, `f` 0.1, `s` "hello", `c` 'Q', `list` [10,20,30], `strs` ["a","bc"], `big` 2147483647 |
| Parameters | `S` 100, `P` "0:/macros/x.g", `A` [1.0, 2.0] |
| Named constants | `iterations` 2, `line` 42, `result` 1, `input` 1 |
| Object model | `boards`, `heat`, `job`, `move`, `network`, `state` and `tools`, as in `HarnessContext.ObjectModel` |

The object model leaves out what the fake cannot hold: date/time values, IP and MAC addresses, driver IDs, bitmaps, expansion board
details and sysDir. Floats carry the digit count RRF gives them in the harness.

## What the corpus leaves out

| Left out | Why |
|---|---|
| `datetime()` and DateTime values | The fake does not emulate them; it throws its "not emulated" gap error. |
| `fileexists()`, `fileread()` | In SBC mode DSF evaluates them, not RRF (see the fake's `CallSbcFunction`). |
| `random(n)` for n > 1 | The harness draws from its own LCG, the fake from `System.Random`. `random(1)` and the errors are in the corpus. |
| int32 overflow of `+`, `-`, `*` and unary minus | Signed overflow is undefined behaviour in RRF (ExpressionParser.cpp:213, :534, :570, :584). The fake wraps around. |
| Nesting deep enough for "Expression nesting too deep" | RRF checks the board stack, the harness models it (`FUZZ_STACK_BYTES`), and the fake has no stack model. |
| Indexing or `take`/`drop` inside a multi-byte UTF-8 character | RRF returns single bytes that are not UTF-8, so neither side can give them as text. Cuts at character boundaries are in the corpus. |

## Known differences that the corpus cannot show

- **Floats that the fake keeps as JSON.** This covers the fake object model and global variables set through it. They have no digit
  count, so the fake gives them the smallest count from 1 to 7 whose text reads back as the same float (`FallbackDigits`). In RRF the
  digit count depends on how the value was set.
- **Float results sent to DSF.** RRF sends a float result to DSF with its digit count (`DataTransfer.cpp:1740-1745`). DSF rounds it to a
  decimal (`Link/Protocol/Reader.cs:239-264`, `RoundFloat` :620-632). The fake hands DSF the plain float (`ToSbcResult`).
- **Transcendental functions.** The fake uses .NET's `MathF`, the board uses newlib. The last bit of a result may differ.
