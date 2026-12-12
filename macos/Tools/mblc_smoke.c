/* mblc_smoke.c — headless interop smoke test for the mblc_* C ABI (plan.md Task 13
 * verification, 2026-12-12). New dev tool — no original counterpart.
 *
 * dlopen's the published Native-AOT core dylib, dlsym's mblc_init + mblc_version (+
 * mblc_string_free / mblc_last_error for cleanup/detail), calls them, and proves:
 *   - the C ABI exports resolve (nm-level: the [UnmanagedCallersOnly] EntryPoint roots),
 *   - the dylib loads,
 *   - the runtime libe_sqlite3.dylib dependency resolves (mblc_init starts the book DB →
 *     SQLitePCLRaw dlopen's libe_sqlite3.dylib by bare name),
 *   - mblc_init returns MBLC_OK (0) and mblc_version returns a version string.
 * No GUI/display needed.
 *
 * Build + run (from the repo root):
 *   clang -O1 -o /tmp/mblc_smoke macos/Tools/mblc_smoke.c
 *   PUB=src/Core/MacBookLibConnect.Core/bin/Release/net11.0/osx-arm64/publish
 *   # The harness is the MAIN executable: dyld searches ITS rpaths when the core dylib
 *   # dlopen's libe_sqlite3.dylib by bare name — so give the harness an rpath to the
 *   # publish dir (exactly how the app binary gets @executable_path/../Frameworks).
 *   DYLD_FALLBACK_LIBRARY_PATH="$PWD/$PUB" /tmp/mblc_smoke \
 *     "$PWD/$PUB/libMacBookLibConnect.Core.dylib" "$(mktemp -d)/mblc-data"
 *
 * Exit code: 0 = smoke passed, 1 = failure (message on stderr).
 */
#include <dlfcn.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef int32_t (*mblc_init_fn)(const char *dataDir, int32_t logLevel);
typedef char *(*mblc_version_fn)(void);
typedef void (*mblc_string_free_fn)(char *s);
typedef char *(*mblc_last_error_fn)(void);

int main(int argc, char **argv) {
  if (argc != 3) {
    fprintf(stderr, "usage: %s <path-to-libMacBookLibConnect.Core.dylib> <temp-dataDir>\n", argv[0]);
    return 1;
  }
  const char *dylibPath = argv[1];
  const char *dataDir = argv[2];

  void *handle = dlopen(dylibPath, RTLD_NOW);
  if (!handle) {
    fprintf(stderr, "FAIL: dlopen(%s): %s\n", dylibPath, dlerror());
    return 1;
  }
  printf("dlopen OK: %s\n", dylibPath);

  mblc_init_fn mblc_init = (mblc_init_fn)dlsym(handle, "mblc_init");
  mblc_version_fn mblc_version = (mblc_version_fn)dlsym(handle, "mblc_version");
  mblc_string_free_fn mblc_string_free = (mblc_string_free_fn)dlsym(handle, "mblc_string_free");
  mblc_last_error_fn mblc_last_error = (mblc_last_error_fn)dlsym(handle, "mblc_last_error");
  if (!mblc_init || !mblc_version || !mblc_string_free || !mblc_last_error) {
    fprintf(stderr, "FAIL: dlsym (init=%p version=%p string_free=%p last_error=%p): %s\n",
            (void *)mblc_init, (void *)mblc_version, (void *)mblc_string_free,
            (void *)mblc_last_error, dlerror());
    return 1;
  }
  printf("dlsym OK: mblc_init, mblc_version, mblc_string_free, mblc_last_error\n");

  /* mblc_version first (core-allocated string; release via mblc_string_free ONLY —
   * never free(): the core allocates with NativeMemory.Alloc, not libc malloc). */
  char *version = mblc_version();
  if (!version) {
    char *err = mblc_last_error();
    fprintf(stderr, "FAIL: mblc_version returned NULL (last_error: %s)\n", err ? err : "none");
    if (err) mblc_string_free(err);
    return 1;
  }
  printf("mblc_version OK: \"%s\"\n", version);
  mblc_string_free(version);

  /* mblc_init(dataDir, logLevel=1) — also proves the libe_sqlite3.dylib runtime load
   * (DB schema startup). Idempotent in the core (first call wins). */
  int32_t status = mblc_init(dataDir, 1);
  if (status != 0) {
    char *err = mblc_last_error();
    fprintf(stderr, "FAIL: mblc_init returned %d (last_error: %s)\n", status, err ? err : "none");
    if (err) mblc_string_free(err);
    return 1;
  }
  printf("mblc_init OK: status=%d (MBLC_OK), dataDir=%s\n", status, dataDir);

  printf("SMOKE PASS: C ABI + dylib load + libe_sqlite3.dylib resolution verified\n");
  dlclose(handle);
  return 0;
}