#!/usr/bin/env bash
#
# build.sh — build the ENTIRE MacBookLibConnect macOS app in one command:
#   1. the .NET Native-AOT core library (libMacBookLibConnect.Core.dylib), and
#   2. the SwiftUI app (MacBookLibConnect.app) with both native dylibs embedded.
#
# When it finishes, a ready-to-run app bundle is at:
#   build/MacBookLibConnect.app   (a copy, for convenience)
# and also at its original xcodebuild output location, printed at the end.
#
# The steps run STRICTLY SEQUENTIALLY: dotnet and xcodebuild must never run at
# the same time (they race over the Core project's obj/project.assets.json).
#
# Usage:  ./build.sh          (works from any directory)
set -euo pipefail

# --- Locate the repo root from this script's own location (so cwd does not matter) -----
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$SCRIPT_DIR"

# --- Where things land ------------------------------------------------------------------
PUBLISH_SCRIPT="$REPO_ROOT/src/Core/publish-macos.sh"
XCODE_PROJ="$REPO_ROOT/macos/MacBookLibConnect.xcodeproj"
DERIVED_DATA="$REPO_ROOT/build"
BUILT_APP="$DERIVED_DATA/Build/Products/Release/MacBookLibConnect.app"
STABLE_APP="$DERIVED_DATA/MacBookLibConnect.app"   # convenience copy at a known path

# --- Step 0: prerequisites (fail early with clear, human-readable messages) -------------
echo "==> Checking prerequisites"

if ! command -v dotnet >/dev/null 2>&1; then
  echo ""
  echo "ERROR: 'dotnet' was not found on your PATH — the .NET 11 SDK is required." >&2
  echo "       Install it from:  https://dotnet.microsoft.com/download/dotnet/11.0" >&2
  echo "       (or: brew install dotnet-sdk — then restart your terminal)" >&2
  exit 1
fi

if ! dotnet --list-sdks 2>/dev/null | grep -q '^11\.'; then
  echo ""
  echo "ERROR: a .NET SDK that supports net11.0 is required, but none was found." >&2
  echo "       Installed SDKs:" >&2
  dotnet --list-sdks >&2 || true
  echo "       Install the .NET 11 SDK from:  https://dotnet.microsoft.com/download/dotnet/11.0" >&2
  exit 1
fi

if ! command -v xcodebuild >/dev/null 2>&1; then
  echo ""
  echo "ERROR: 'xcodebuild' was not found — full Xcode (not just Command Line Tools) is required." >&2
  echo "       Install Xcode from the Mac App Store, then run:" >&2
  echo "         sudo xcode-select --switch /Applications/Xcode.app" >&2
  exit 1
fi

echo "    dotnet:    $(dotnet --version)"
echo "    xcodebuild: $(xcodebuild -version | head -1)"

# --- Step 1: publish the Native-AOT core library ----------------------------------------
# Produces libMacBookLibConnect.Core.dylib + libe_sqlite3.dylib under
# src/Core/MacBookLibConnect.Core/bin/Release/net11.0/osx-arm64/publish/.
# (Explicit here rather than relying on the Xcode embed phase's stale-check.)
echo ""
echo "==> Step 1/4: publishing the .NET Native-AOT core library (this can take a few minutes)"
"$PUBLISH_SCRIPT"

# --- Step 2: build the SwiftUI app ------------------------------------------------------
# The project's pre-build script (macos/Scripts/embed-core.sh) embeds both native
# dylibs into the .app, adds the @loader_path rpath, and ad-hoc-signs them.
# Built unsigned (CODE_SIGNING_ALLOWED=NO) for local use.
echo ""
echo "==> Step 2/4: building the SwiftUI app with xcodebuild"
xcodebuild \
  -project "$XCODE_PROJ" \
  -scheme MacBookLibConnect \
  -configuration Release \
  -derivedDataPath "$DERIVED_DATA" \
  CODE_SIGNING_ALLOWED=NO \
  build

if [[ ! -d "$BUILT_APP" ]]; then
  echo "ERROR: expected app bundle not found after build: $BUILT_APP" >&2
  exit 1
fi

# --- Step 3: ad-hoc sign the whole bundle -----------------------------------------------
# xcodebuild runs with CODE_SIGNING_ALLOWED=NO, so the bundle itself is never sealed (only
# the linker's ad-hoc signature on the executable + embed-core.sh's on the dylibs), and
# `codesign --verify` fails. Sign the bundle ad-hoc ("-") so it verifies cleanly; on another
# Mac a quarantined copy then gets the normal "Open Anyway" Gatekeeper flow rather than
# "app is damaged". This is NOT Developer ID signing / notarization.
echo ""
echo "==> Step 3/4: ad-hoc signing the app bundle"
codesign --force --deep --sign - "$BUILT_APP"
codesign --verify --deep --strict "$BUILT_APP"

# --- Step 4: put the finished app at a stable, easy-to-find path ------------------------
echo ""
echo "==> Step 4/4: copying the app to a stable location"
rm -rf "$STABLE_APP"
ditto "$BUILT_APP" "$STABLE_APP"

echo ""
echo "============================================================================"
echo " BUILD SUCCEEDED"
echo ""
echo " Your app is here: $STABLE_APP"
echo ""
echo " (original xcodebuild output: $BUILT_APP)"
echo ""
echo " Run it with:  open \"$STABLE_APP\""
echo "============================================================================"