#!/usr/bin/env bash
# Builds the Native-AOT shared library for the MacBookLibConnect ported core
# (plan.md Section 2.3 / Task 11): libMacBookLibConnect.Core.dylib (osx-arm64).
#
# The mblc_* C-ABI exports (src/Core/MacBookLibConnect.Core/Interop/MblcApi.cs,
# [UnmanagedCallersOnly]) are the REAL roots of the AOT graph — this publish is the
# non-vacuous Native-AOT gate from Task 11 on (plan Section 3 gate-integrity note).
# Verify the exports afterwards with:  nm -gU <artifact> | grep mblc_
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
cd "$REPO_ROOT"

dotnet publish src/Core/MacBookLibConnect.Core \
  -c Release \
  -r osx-arm64 \
  -p:PublishAot=true \
  -p:NativeLib=Shared

DYLIB="$REPO_ROOT/src/Core/MacBookLibConnect.Core/bin/Release/net11.0/osx-arm64/publish/libMacBookLibConnect.Core.dylib"

if [[ ! -f "$DYLIB" ]]; then
  echo "ERROR: expected artifact not found: $DYLIB" >&2
  exit 1
fi

echo ""
echo "Artifact: $DYLIB"
ls -lh "$DYLIB"