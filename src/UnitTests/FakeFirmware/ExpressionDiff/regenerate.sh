#!/bin/sh
# Regenerate the expected results (*.rrf.txt) of the differential test with RRF's real ExpressionParser (README.md next to this file).
# Needs the submodules RepRapFirmware, RRFLibraries and CANlib (git submodule update --init firmware/RepRapFirmware firmware/RRFLibraries
# firmware/CANlib), g++ and make. Builds Tools/expression-fuzz/build/expression-diff of the RRF submodule, as it is checked out, and runs it
# on the three corpora. The RRF pin must contain Tools/expression-diff; until it does, check out the RRF branch tools/expression-diff, which
# is the pin plus that tool.
#
#   src/UnitTests/FakeFirmware/ExpressionDiff/regenerate.sh
set -e
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../../../.." && pwd)
tools="$root/firmware/RepRapFirmware/Tools/expression-fuzz"

make -C "$tools" build/expression-diff
harness="$tools/build/expression-diff"
echo "RRF $(git -C "$root/firmware/RepRapFirmware" rev-parse --short HEAD), RRFLibraries $(git -C "$root/firmware/RRFLibraries" rev-parse --short HEAD)"

"$harness" "$here/cases.txt" > "$here/cases.rrf.txt"
"$harness" "$here/chx-evaluate.txt" > "$here/chx-evaluate.rrf.txt"
"$harness" -parse "$here/chx-parse.txt" > "$here/chx-parse.rrf.txt"
wc -l "$here"/*.rrf.txt
