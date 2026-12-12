#!/usr/bin/env bash
# Xcode pre-build phase (plan.md Task 13): build the Native-AOT core when needed and
# embed BOTH native dylibs into the app bundle.
#
#   1. Publishes libMacBookLibConnect.Core.dylib via src/Core/publish-macos.sh when the
#      artifact is missing or stale relative to the C# sources (set MBLC_FORCE_PUBLISH=1
#      to force a re-publish). Incremental on purpose: the AOT publish is minutes-slow and
#      the Swift app does not change the core — the supervisor's Verify gate re-runs the
#      publish regardless.
#   2. Copies libMacBookLibConnect.Core.dylib AND libe_sqlite3.dylib (SQLitePCLRaw — the
#      core dlopen's it at runtime by bare name; the AOT dylib ships with NO LC_RPATH and
#      e_sqlite3's own install name is a relative build path) into
#      <app>.app/Contents/Frameworks.
#   3. Adds an @loader_path LC_RPATH to the BUNDLE COPY of the core dylib (the publish
#      folder original is NOT modified) so the runtime dlopen of libe_sqlite3.dylib
#      resolves next to the core dylib; the app binary also carries
#      @executable_path/../Frameworks rpaths (OTHER_LDFLAGS in project.yml).
#   4. Ad-hoc-signs both embedded dylibs (best-effort; the app itself is unsigned for
#      local builds — CODE_SIGNING_ALLOWED=NO).
#
# Fails loudly (non-zero exit) if the publish, the artifact checks, or the copy fail.
set -euo pipefail

# SRCROOT is set by Xcode to the directory containing the .xcodeproj (macos/).
SRCROOT="${SRCROOT:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}"
REPO_ROOT="$(cd "$SRCROOT/.." && pwd)"

PUBLISH_DIR="$REPO_ROOT/src/Core/MacBookLibConnect.Core/bin/Release/net11.0/osx-arm64/publish"
CORE_DYLIB="$PUBLISH_DIR/libMacBookLibConnect.Core.dylib"
SQLITE_DYLIB="$PUBLISH_DIR/libe_sqlite3.dylib"
CORE_SRC_DIR="$REPO_ROOT/src/Core/MacBookLibConnect.Core"

# --- 1. Publish the core when missing / stale / forced ---------------------------------
needs_publish=0
if [[ ! -f "$CORE_DYLIB" ]]; then
  echo "==> core dylib missing — publishing"
  needs_publish=1
elif [[ -n "${MBLC_FORCE_PUBLISH:-}" ]]; then
  echo "==> MBLC_FORCE_PUBLISH set — re-publishing"
  needs_publish=1
elif [[ -n "$(find "$CORE_SRC_DIR" -name '*.cs' -newer "$CORE_DYLIB" -print -quit 2>/dev/null)" ]]; then
  echo "==> C# sources newer than the core dylib — re-publishing"
  needs_publish=1
fi

if [[ "$needs_publish" == "1" ]]; then
  # Xcode exports TARGETNAME=<target name> into every Run-Script phase environment, and
  # MSBuild imports environment variables as properties — TARGETNAME collides with the
  # SDK's $(TargetName) property (normally defaulted to $(AssemblyName)), so the publish
  # emits libMacBookLibConnect.dylib instead of libMacBookLibConnect.Core.dylib and the
  # artifact check below fails (reproduced 2026-12-12 on a clean publish/ dir; verified
  # empirically that TARGET_NAME, PRODUCT_NAME, PROJECT_NAME, EXECUTABLE_NAME,
  # PRODUCT_MODULE_NAME and PROJECT do NOT collide). Unset it for the child publish only —
  # publish-macos.sh itself is untouched and works standalone in a clean shell.
  env -u TARGETNAME "$REPO_ROOT/src/Core/publish-macos.sh"
fi

# --- 2. Verify artifacts + AOT-root integrity (gate-integrity note, plan Section 3) -----
for artifact in "$CORE_DYLIB" "$SQLITE_DYLIB"; do
  if [[ ! -f "$artifact" ]]; then
    echo "ERROR: expected artifact not found: $artifact" >&2
    exit 1
  fi
done

EXPORT_COUNT="$(nm -gU "$CORE_DYLIB" 2>/dev/null | grep -c '_mblc_' || true)"
if [[ "$EXPORT_COUNT" -lt 1 ]]; then
  echo "ERROR: core dylib exports no mblc_* symbols — the publish is a stripped baseline" >&2
  echo "       (the [UnmanagedCallersOnly] EntryPoint roots must survive; see MblcApi.cs)." >&2
  exit 1
fi

# --- 3. Embed BOTH dylibs into the app bundle -------------------------------------------
APP_BUNDLE="$TARGET_BUILD_DIR/$FULL_PRODUCT_NAME"
FRAMEWORKS_DIR="$APP_BUNDLE/Contents/Frameworks"
mkdir -p "$FRAMEWORKS_DIR"
install -m 0755 "$CORE_DYLIB"   "$FRAMEWORKS_DIR/libMacBookLibConnect.Core.dylib"
install -m 0755 "$SQLITE_DYLIB" "$FRAMEWORKS_DIR/libe_sqlite3.dylib"

# The core dylib dlopen's libe_sqlite3.dylib at runtime by bare name (SQLitePCLRaw); the
# AOT dylib has no LC_RPATH, so give the bundle copy an @loader_path rpath — the loader
# then finds libe_sqlite3.dylib next to the core dylib in Contents/Frameworks. (The
# publish-folder original is left untouched; the app binary's own rpaths cover the app
# side of the same search.)
EMBEDDED_CORE="$FRAMEWORKS_DIR/libMacBookLibConnect.Core.dylib"
if ! otool -l "$EMBEDDED_CORE" | grep -q 'LC_RPATH'; then
  install_name_tool -add_rpath @loader_path "$EMBEDDED_CORE"
fi

# --- 4. Ad-hoc sign the embedded dylibs (best-effort) ------------------------------------
# The app is unsigned for local builds (CODE_SIGNING_ALLOWED=NO); ad-hoc signatures keep
# the dylibs loadable if signing is re-enabled later. Failure here must not break the
# build, hence the `|| true` (the publish/copy steps above DO fail loudly).
codesign --sign - --force "$FRAMEWORKS_DIR/libe_sqlite3.dylib" >/dev/null 2>&1 || true
codesign --sign - --force "$EMBEDDED_CORE" >/dev/null 2>&1 || true

echo "==> embedded: libMacBookLibConnect.Core.dylib ($EXPORT_COUNT mblc_* exports) + libe_sqlite3.dylib -> $FRAMEWORKS_DIR"