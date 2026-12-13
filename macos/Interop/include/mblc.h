/* mblc.h — the C-ABI surface of the MacBookLibConnect ported core (plan.md Section 2.3,
 * Task 11, 2026-12-12). Hand-written; mirrors MacBookLibConnect.Core/Interop/MblcTypes.cs
 * and MblcApi.cs declaration-by-declaration — KEEP THE TWO IN SYNC (field order, types,
 * enum values, function signatures). Consumed from Swift via macos/Interop/module.modulemap
 * (module MBLC) and linked against libMacBookLibConnect.Core.dylib (built by
 * src/Core/publish-macos.sh, .NET Native AOT, osx-arm64).
 *
 * CONTRACT SUMMARY
 * ----------------
 * - All functions are synchronous EXCEPT the two "start" functions (mblc_library_sync,
 *   mblc_convert_start), which return a POSITIVE operation handle immediately and run the
 *   work on core worker threads; completion is reported via the event callback
 *   (MBLC_EVENT_OPERATION_COMPLETED) and pollable with mblc_op_status.
 * - The blocking functions (mblc_init, mblc_login_complete, mblc_profiles_list,
 *   mblc_profile_select, mblc_profile_remove) bridge async core work synchronously with a
 *   120 s timeout (MBLC_ERR_TIMEOUT — the background work keeps running). CALL THEM FROM A
 *   BACKGROUND QUEUE, never from a UI/main thread.
 * - Event callbacks fire SYNCHRONOUSLY on core WORKER THREADS (serialized across threads).
 *   A handler must not block: enqueue/marshal to your own queue (the Swift side marshals to
 *   the main actor). A handler may safely call mblc_string_free / mblc_last_error /
 *   mblc_version; any other mblc_* call from a handler risks deadlock. The MblcEvent struct
 *   itself is only valid DURING the callback — copy what you retain.
 *
 * STRING OWNERSHIP
 * ----------------
 * - Every core->caller string (char*) is NUL-terminated UTF-8 allocated by the CORE with
 *   the .NET runtime native allocator (NativeMemory.Alloc) — deliberately NOT libc malloc.
 *   Release such strings EXCLUSIVELY via mblc_string_free() (or the matching list-free
 *   function for array members). Passing a core-allocated pointer to free() is UB.
 * - Strings the CALLER passes in (mblc_init dataDir, mblc_login_complete pastedUrl,
 *   mblc_convert_start asins[]) are BORROWED for the duration of the call only — the core
 *   never retains them; the caller keeps ownership.
 * - List/array results (MblcProfileList, MblcBookList): the STRUCT is caller memory (yours,
 *   e.g. a local variable passed by pointer); the items ARRAY and each string inside it are
 *   core-allocated — release the whole thing via mblc_profile_list_free /
 *   mblc_book_list_free (which free every string + the array, and zero the struct so a
 *   double free is a no-op). A single mblc_book_at MblcBookDesc: free each of its four
 *   string fields with mblc_string_free (the struct itself is yours).
 *
 * BOOLS
 * -----
 * Boolean parameters are int32_t (0 = false, non-zero = true) on BOTH sides — C _Bool's
 * 1-byte representation is ambiguous against the CLR bool marshaling under
 * [UnmanagedCallersOnly]; int32_t is unambiguous. The same applies to "int bool" fields
 * inside structs (current, isComponent, deleted, multiPart, ...).
 *
 * STATUS CONVENTION
 * -----------------
 * MblcStatus: 0 = success; negative = error. Functions whose contract is "returns an op
 * handle" (mblc_library_sync, mblc_convert_start) return a POSITIVE handle on success or a
 * negative MblcStatus on failure. Details for any failure: mblc_last_error() (NULL when
 * none; every entry point clears it first, every failing call sets it).
 *
 * HANDLES
 * -------
 * Profile handles: one current profile at a time (mirrors the core's single-profile design).
 * Each successful mblc_profile_select allocates a NEW handle; the previous handle becomes
 * STALE (subsequent use returns MBLC_ERR_NOT_FOUND — re-select). mblc_profile_remove takes
 * (configId, region) identity, NOT a handle. Op handles: monotonically increasing; completed
 * handles stay queryable until bounded retention (256) evicts them (then NOT_FOUND).
 *
 * THREADING
 * ---------
 * Exports may be called from any thread; internal state tables are lock-protected. Call
 * them re-entrantly ONLY from an event handler for mblc_string_free / mblc_last_error /
 * mblc_version (see above). mblc_init is idempotent (first call wins).
 */
#ifndef MBLC_H
#define MBLC_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* ------------------------------------------------------------------ */
/* Status codes (MblcTypes.cs: MblcStatus)                             */
/* ------------------------------------------------------------------ */
typedef enum MblcStatus {
  MBLC_OK                 = 0,
  MBLC_ERR_NOT_INITIALIZED = -1,   /* mblc_init has not run (or failed)          */
  MBLC_ERR_INVALID_ARG    = -2,   /* null / out-of-range / wrong-kind parameter */
  MBLC_ERR_NOT_FOUND      = -3,   /* no such profile/book/index/op (or stale)   */
  MBLC_ERR_IO             = -4,   /* file or settings persistence failed        */
  MBLC_ERR_NETWORK        = -5,   /* network op failed / HTTP client unavailable*/
  MBLC_ERR_AUTH           = -6,   /* authorization/registration step failed     */
  MBLC_ERR_OPERATION      = -7,   /* background operation failed                */
  MBLC_ERR_BUSY           = -8,   /* call conflicted with core state            */
  MBLC_ERR_TIMEOUT        = -9,   /* sync bridge exceeded 120 s (work continues)*/
  MBLC_ERR_CANCELLED      = -10,  /* operation cancelled (mblc_convert_cancel)  */
  MBLC_ERR_INTERNAL       = -99,  /* unexpected internal error                  */
  MBLC_RUNNING            = -1000 /* op still running (mblc_op_status out-value)*/
} MblcStatus;

/* Event kinds (MblcTypes.cs: MblcEventKind) */
typedef enum MblcEventKind {
  MBLC_EVENT_STATE_CHANGED      = 0, /* conversion state change; itemId = conversion
                                      * DB Id, state = EConversionState ordinal,
                                      * message = the ASIN (free with mblc_string_free) */
  MBLC_EVENT_PROGRESS           = 1, /* convert progress: progressTotal = batch item count,
                                      * progressDone = items started so far,
                                      * progressPermille = BATCH work progress 0..1000 — all
                                      * step types (download, decrypt, convert-copy) summed
                                      * against the estimated total work (items × 3000 steps,
                                      * capped). The core's ProgressMessage carries only
                                      * deltas with no item identity, and decrypt/convert run
                                      * in background tasks overlapping later items, so a
                                      * per-item figure cannot be tracked across the boundary
                                      * (the facade accumulates — see MblcProgressReporter)  */
  MBLC_EVENT_LOG                = 2, /* formatted log line (level filter applied);
                                      * message = the line (free with mblc_string_free)  */
  MBLC_EVENT_OPERATION_COMPLETED = 3 /* op reached terminal state: opHandle = the op,
                                      * status = MBLC_OK / MBLC_ERR_CANCELLED / MBLC_ERR_*,
                                      * message = optional detail (free)                 */
} MblcEventKind;

/* Settings keys (MblcTypes.cs: MblcSettingsKey). Int-valued keys: boolean toggles (0/1),
 * INITIAL_SORTING (EInitialSorting ordinal 0..4), DOWNLOAD_QUALITY (reduced choices:
 * 0 = Normal, 1 = High), EXPORT_TO_AAX (tri-state: -1 = unset, 0 = false, 1 = true).
 * String-valued keys: DOWNLOAD_DIR, EXPORT_DIR. */
typedef enum MblcSettingsKey {
  MBLC_SETTING_DOWNLOAD_DIR          = 0,  /* string */
  MBLC_SETTING_EXPORT_DIR            = 1,  /* string */
  MBLC_SETTING_AUTO_REFRESH          = 2,  /* int bool */
  MBLC_SETTING_AUTO_UPDATE_LIBRARY   = 3,  /* int bool */
  MBLC_SETTING_AUTO_OPEN_DOWNLOAD_DIALOG = 4, /* int bool */
  MBLC_SETTING_INCLUDE_ADULT_PRODUCTS = 5, /* int bool */
  MBLC_SETTING_HIDE_UNAVAILABLE_PRODUCTS = 6, /* int bool */
  MBLC_SETTING_MULTI_PART_DOWNLOAD   = 7,  /* int bool */
  MBLC_SETTING_KEEP_ENCRYPTED_FILES  = 8,  /* int bool */
  MBLC_SETTING_ENCRYPT_CONFIGURATION = 9,  /* int bool */
  MBLC_SETTING_INITIAL_SORTING       = 10, /* int (EInitialSorting ordinal) */
  MBLC_SETTING_DOWNLOAD_QUALITY      = 11, /* int (0 = Normal, 1 = High) */
  MBLC_SETTING_EXPORT_TO_AAX         = 12  /* int tri-state (-1/0/1) */
} MblcSettingsKey;

/* ------------------------------------------------------------------ */
/* Structs (MblcTypes.cs) — sequential layout, natural alignment;      */
/* field order + types mirror the C# declarations exactly.             */
/* ------------------------------------------------------------------ */

/* The event struct passed to the registered callback. `message` is core-allocated UTF-8
 * (or NULL) — free with mblc_string_free. The struct pointer is only valid DURING the
 * callback invocation. */
typedef struct MblcEvent {
  int32_t kind;             /* MblcEventKind */
  int32_t status;           /* MblcStatus (meaningful for OPERATION_COMPLETED only) */
  int32_t opHandle;         /* operation handle (0 = not operation-related) */
  int32_t profileHandle;    /* profile handle (0 = not profile-related) */
  int32_t itemId;           /* conversion DB Id (STATE_CHANGED); 0 otherwise */
  int32_t state;            /* EConversionState ordinal (STATE_CHANGED); -1 otherwise */
  int32_t progressTotal;    /* PROGRESS: batch item count; 0 otherwise */
  int32_t progressDone;     /* PROGRESS: cumulative completed items; 0 otherwise */
  int32_t progressPermille; /* PROGRESS: batch work progress 0..1000; 0 otherwise */
  char*   message;          /* core-allocated UTF-8 or NULL (mblc_string_free) */
} MblcEvent;

/* One registered Audible profile. The raw AccountId is deliberately NOT exposed (the
 * original UI masked it); selection works on (id, region) alone. */
typedef struct MblcProfileDesc {
  uint32_t id;              /* configuration profile Id */
  int32_t  region;          /* ERegion ordinal (0 = de, 1 = us, 2 = uk, ...) */
  char*    accountName;     /* core-allocated UTF-8 or NULL */
  char*    deviceName;      /* core-allocated UTF-8 or NULL */
  int32_t  current;         /* 1 = currently selected profile, 0 otherwise */
} MblcProfileDesc;

/* Core-allocated array of MblcProfileDesc (mblc_profiles_list). Release the WHOLE thing
 * with mblc_profile_list_free; `items` is NULL when count = 0. */
typedef struct MblcProfileList {
  int32_t        count;
  MblcProfileDesc* items;   /* core-allocated array or NULL */
} MblcProfileList;

/* One library book (or one part of a multipart book). For mblc_book_at the STRUCT is
 * caller memory (out-param) but its four string fields are core-allocated — free each
 * with mblc_string_free. For mblc_book_components use mblc_book_list_free for the whole
 * array. sizeBytes/runtimeSeconds: -1 when unknown; deleted: 1/0/-1 (unknown). */
typedef struct MblcBookDesc {
  int32_t dbId;             /* Book.Id */
  int32_t conversionId;     /* Conversion.Id (-1 when absent) */
  char*   asin;             /* core-allocated UTF-8 */
  char*   title;            /* core-allocated UTF-8 */
  char*   author;           /* core-allocated UTF-8 (MultiAuthors) or NULL */
  char*   narrator;         /* core-allocated UTF-8 (MultiNarrators) or NULL */
  int32_t state;            /* EConversionState ordinal (unknown when no conversion) */
  int64_t sizeBytes;        /* FileSizeBytes; -1 when unknown */
  int32_t runtimeSeconds;   /* RunTimeLengthSeconds; -1 when unknown */
  int32_t partNumber;       /* 0 for book-level rows; Component.PartNumber otherwise */
  int32_t isComponent;      /* 1 = component (part) row, 0 = book-level row */
  int32_t deleted;          /* 1 deleted / 0 not / -1 unknown */
} MblcBookDesc;

/* Core-allocated array of MblcBookDesc (mblc_book_components). Release with
 * mblc_book_list_free; `items` is NULL when count = 0. */
typedef struct MblcBookList {
  int32_t      count;
  MblcBookDesc* items;      /* core-allocated array or NULL */
} MblcBookList;

/* Compile-time ABI verification against the C# sequential layouts (MblcTypes.cs).
 * If a C# field is added/reordered without updating this header, these fail. */
_Static_assert (sizeof (MblcEvent)       == 48, "MblcEvent ABI mismatch vs MblcTypes.cs");
_Static_assert (sizeof (MblcProfileDesc) == 32, "MblcProfileDesc ABI mismatch vs MblcTypes.cs");
_Static_assert (sizeof (MblcBookDesc)    == 72, "MblcBookDesc ABI mismatch vs MblcTypes.cs");
_Static_assert (sizeof (MblcProfileList) == 16, "MblcProfileList ABI mismatch vs MblcTypes.cs");
_Static_assert (sizeof (MblcBookList)    == 16, "MblcBookList ABI mismatch vs MblcTypes.cs");

/* ------------------------------------------------------------------ */
/* Event callback                                                      */
/* ------------------------------------------------------------------ */

/* Registration form for the event callback: a plain C function pointer, invoked
 * SYNCHRONOUSLY on core worker threads (serialized). MUST NOT block; MUST NOT retain the
 * MblcEvent pointer; MUST free evt->message via mblc_string_free. NULL unregisters. */
typedef void (*MblcEventCallback) (const MblcEvent* evt, void* userData);

/* ------------------------------------------------------------------ */
/* Exports (MblcApi.cs — [UnmanagedCallersOnly], CallConvCdecl)        */
/* ------------------------------------------------------------------ */

/* One-time core setup (log level, DB schema startup, settings load, AudibleClient
 * construction, log-line event wiring). dataDir: UTF-8 directory for the BOOK DATABASE
 * (redirects the SQLite file location only — other directories stay at the ApplEnv
 * defaults under ~/Library/Application Support/audiamus/MacBookLibConnect); NULL = core
 * default. logLevel: core logging level (0..4+, higher = more; negative = disabled).
 * Idempotent (first call wins). Blocks briefly (DB startup). */
int32_t mblc_init (const char* dataDir, int32_t logLevel);

/* Core version string (e.g. "MacBookLibConnect.Core 0.14.1") — core-allocated, release
 * with mblc_string_free. For smoke tests. */
char* mblc_version (void);

/* Settings access (keys: MblcSettingsKey). get_string: MBLC_OK with *outValue = NULL
 * means "not set" (core-allocated string otherwise — mblc_string_free). set_* persist
 * automatically (mirrors the original UI's edit-then-save flow). save: explicit save
 * (usually unnecessary). All return MblcStatus; wrong-kind key / bad value =
 * MBLC_ERR_INVALID_ARG (settings unchanged). */
int32_t mblc_settings_get_int    (MblcSettingsKey key, int32_t* outValue);
int32_t mblc_settings_set_int    (MblcSettingsKey key, int32_t value);
int32_t mblc_settings_get_string (MblcSettingsKey key, char** outValue);
int32_t mblc_settings_set_string (MblcSettingsKey key, const char* value);
int32_t mblc_settings_save      (void);

/* Login flow (mirrors the original NewProfileForm):
 * 1. mblc_login_begin(region, withPreAmazonUsername) -> authorization URL (core-allocated;
 *    open it in a browser; the caller pastes the URL the browser lands on).
 *    withPreAmazonUsername is only valid for de/uk/us (else MBLC_ERR_INVALID_ARG via
 *    mblc_last_error). MUST precede mblc_login_complete (PKCE state lives in the client).
 * 2. mblc_login_complete(pastedUrl) -> MblcStatus. BLOCKING (live HTTP device
 *    registration; up to 120 s) — call from a background queue. MBLC_OK includes the
 *    core's deregistrationFailed outcome (a previous device profile existed — the original
 *    UI treats it as informational success). The pasted URL is borrowed.
 * Returns MBLC_ERR_INVALID_ARG (unparseable URL / begin not called first), MBLC_ERR_AUTH,
 * MBLC_ERR_TIMEOUT, ...; details via mblc_last_error. */
char* mblc_login_begin (int32_t region, int32_t withPreAmazonUsername);
int32_t mblc_login_complete (const char* pastedUrl);

/* Profiles. mblc_profiles_list: BLOCKING (local config read); fills *outList (caller
 * memory) with a core-allocated descriptor array — release with mblc_profile_list_free.
 * mblc_profile_select: BLOCKING; selects by (configId, region); on MBLC_OK *outHandle
 * receives the NEW positive profile handle (previous handles go stale). A non-OK
 * mblc_last_error alongside MBLC_OK means the selection succeeded but persisting it
 * failed. mblc_profile_remove: BLOCKING; removes by (configId, region) identity — on
 * success the core clears the current profile (any selected handle goes stale) and the
 * persisted selection is cleared (original MainForm flow). */
int32_t mblc_profiles_list (MblcProfileList* outList);
void    mblc_profile_list_free (MblcProfileList* list);
int32_t mblc_profile_select (int32_t configId, int32_t region, int32_t* outHandle);
int32_t mblc_profile_remove (int32_t configId, int32_t region);

/* Library (needs a valid profile handle from mblc_profile_select; stale/unknown handle =
 * MBLC_ERR_NOT_FOUND — re-select). mblc_library_sync: STARTS a background sync
 * (GetLibraryAsync(resync) + cover images — the original BookLibForm resync flow);
 * returns a POSITIVE op handle or a negative MblcStatus. Completion: OPERATION_COMPLETED
 * event + mblc_op_status. Cancellation is BEST-EFFORT (the core's GetLibraryAsync has no
 * cancellation seam — mblc_convert_cancel lets it run to completion). mblc_books_count /
 * mblc_book_at are synchronous (read the already-synced library; GetBooks order — the
 * facade does not sort). mblc_book_at index out of range = MBLC_ERR_NOT_FOUND. */
int32_t mblc_library_sync (int32_t profileHandle, int32_t resync);
int32_t mblc_books_count  (int32_t profileHandle, int32_t* outCount);
int32_t mblc_book_at      (int32_t profileHandle, int32_t index, MblcBookDesc* outBook);
int32_t mblc_book_components (int32_t profileHandle, int32_t bookIndex, MblcBookList* outList);
void    mblc_book_list_free   (MblcBookList* list);

/* Library-state maintenance (needs a valid profile handle). mblc_state_rescan re-derives
 * every conversion's download state from the files actually present on disk: states that
 * claim local files which are gone are demoted (decrypted-file claims -> local_locked or
 * remote; a stuck transient `downloading` is re-derived), so deleting files behind the
 * app's back no longer leaves the library claiming downloads. States claiming no local
 * file (remote, license_denied, ...) are untouched. Returns the number of conversions
 * reset via outResets. Synchronous (one pass over the conversions table + File.Exists). */
int32_t mblc_state_rescan (int32_t profileHandle, int32_t* outResets);

/* Convert (needs a valid profile handle). mblc_convert_start: STARTS a background
 * download/decrypt/convert operation for the given ASINs (the original MainForm convert
 * flow; exports to AAX only when the EXPORT_TO_AAX setting is enabled). Returns a
 * POSITIVE op handle or a negative MblcStatus (unknown ASINs = MBLC_ERR_NOT_FOUND with
 * the list in mblc_last_error). asins: borrowed array of NUL-terminated UTF-8 strings
 * (asinCount entries; never retained). quality: 0 = Normal, 1 = High (reduced choices,
 * mapped to the full quality enum internally). multiPart / keepEncrypted: int bools —
 * multiPart applies the multipart selection rule (component parts instead of the whole
 * book) AND the per-op export behavior; keepEncrypted keeps the encrypted source after
 * decryption. Per-item progress: MBLC_EVENT_PROGRESS (aggregate counters) +
 * MBLC_EVENT_STATE_CHANGED per conversion state transition (itemId = conversion DB Id,
 * state = EConversionState ordinal, message = ASIN). */
int32_t mblc_convert_start (int32_t profileHandle, const char* const* asins,
                            int32_t asinCount, int32_t quality,
                            int32_t multiPart, int32_t keepEncrypted);

/* Cancels a running operation (convert ops honour it via the job's cancellation token;
 * library syncs are best-effort — see mblc_library_sync). Cancelling a terminal op is a
 * no-op MBLC_OK; unknown handle = MBLC_ERR_NOT_FOUND. */
int32_t mblc_convert_cancel (int32_t opHandle);

/* Polls an op's status: MBLC_OK when *outStatus was written (the call succeeded), or a
 * negative MblcStatus; *outStatus receives MBLC_RUNNING / MBLC_OK / MBLC_ERR_CANCELLED /
 * MBLC_ERR_* (terminal). Unknown/stale handle (retention expired) = MBLC_ERR_NOT_FOUND. */
int32_t mblc_op_status (int32_t opHandle, int32_t* outStatus);

/* Event callback registration. NULL callback unregisters. Re-registration replaces the
 * previous callback; a callback unregistered mid-flight may still receive one more event.
 * See MblcEventCallback docs (worker threads; must not block). */
void mblc_set_event_callback (MblcEventCallback callback, void* userData);

/* Releases a core-allocated string (mblc_version / mblc_last_error / descriptor and event
 * string fields). NULL-safe. NEVER pass a pointer you allocated; never free() a
 * core-allocated pointer (see STRING OWNERSHIP above). */
void mblc_string_free (char* s);

/* The last error detail (NULL when none) — core-allocated, release with mblc_string_free.
 * Every failing export sets it; every entry point clears it first. */
char* mblc_last_error (void);

#ifdef __cplusplus
} /* extern "C" */
#endif

#endif /* MBLC_H */