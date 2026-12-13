// New file (plan Task 11, 2026-12-12) — no original counterpart: the blittable C-ABI types
// exchanged across the mblc_* facade boundary (plan Section 2.3). Every type here has a
// mirrored declaration in macos/Interop/include/mblc.h — KEEP THE TWO IN SYNC (field order,
// types, enum values). Both sides use natural alignment for sequential layouts, so matching
// declaration order + types is sufficient for ABI compatibility.
//
// STRING OWNERSHIP (also documented in mblc.h): every core->C string (byte*/char*) is UTF-8,
// NUL-terminated, and allocated by the CORE with the .NET runtime native allocator
// (NativeMemory.Alloc) — deliberately NOT libc malloc (the plan's literal wording said
// "malloc'd"; the ownership contract is what matters: core allocates, the caller releases it
// EXCLUSIVELY via mblc_string_free / mblc_profile_list_free / mblc_book_list_free, and the
// header forbids passing core-allocated pointers to free() — mixing allocators is UB).
// Strings the CALLER passes in (e.g. mblc_login_complete's pastedUrl, mblc_convert_start's
// asins[]) are borrowed for the duration of the call only — the core never retains them.
//
// STATUS CONVENTION: MblcStatus values are negative for errors (MBLC_OK = 0). Functions whose
// contract is "returns an op handle" (mblc_library_sync, mblc_convert_start) return a POSITIVE
// handle on success or a negative MblcStatus error code on failure (details via
// mblc_last_error). All other functions return MblcStatus.
#nullable disable
using System.Runtime.InteropServices;

namespace MacBookLibConnect.Interop {

  /// <summary>
  /// Status codes returned by every mblc_* export. Negative = error; 0 = success.
  /// Mirrored in mblc.h (enum MblcStatus).
  /// </summary>
  public enum MblcStatus : int {
    /// <summary>Success.</summary>
    MBLC_OK = 0,
    /// <summary>mblc_init has not run (or failed).</summary>
    MBLC_ERR_NOT_INITIALIZED = -1,
    /// <summary>A parameter was null, out of range, or of the wrong kind for the key.</summary>
    MBLC_ERR_INVALID_ARG = -2,
    /// <summary>No such profile/book/index/op handle (or a stale handle — re-select).</summary>
    MBLC_ERR_NOT_FOUND = -3,
    /// <summary>File or settings persistence failed.</summary>
    MBLC_ERR_IO = -4,
    /// <summary>A network operation failed (or the HTTP client was unavailable).</summary>
    MBLC_ERR_NETWORK = -5,
    /// <summary>An authorization/registration step failed.</summary>
    MBLC_ERR_AUTH = -6,
    /// <summary>The background operation failed.</summary>
    MBLC_ERR_OPERATION = -7,
    /// <summary>The call conflicted with core state (e.g. re-entrant use).</summary>
    MBLC_ERR_BUSY = -8,
    /// <summary>A synchronous bridge call exceeded its timeout (the work keeps running).</summary>
    MBLC_ERR_TIMEOUT = -9,
    /// <summary>The operation was cancelled (mblc_convert_cancel).</summary>
    MBLC_ERR_CANCELLED = -10,
    /// <summary>Unexpected internal error (see mblc_last_error).</summary>
    MBLC_ERR_INTERNAL = -99,
    /// <summary>Reported by mblc_op_status while the operation is still running.</summary>
    MBLC_RUNNING = -1000,
  }

  /// <summary>
  /// MblcEvent.kind values. Mirrored in mblc.h (enum MblcEventKind).
  /// </summary>
  public enum MblcEventKind : int {
    /// <summary>
    /// A conversion changed state. itemId = conversion DB Id, state = EConversionState ordinal,
    /// message = the book/component ASIN (the row key; core-allocated — free via
    /// mblc_string_free, NOT libc malloc; see the STRING OWNERSHIP header above).
    /// </summary>
    STATE_CHANGED = 0,
    /// <summary>
    /// Progress during a convert operation. progressTotal = batch item count,
    /// progressDone = items started so far, progressPermille = BATCH work progress 0..1000 —
    /// all step types (download, decrypt, convert-copy) summed against the estimated total
    /// work (items × 3000 steps, capped). The core's ProgressMessage carries only DELTAS
    /// with no item identity, and decrypt/convert run in background tasks overlapping later
    /// items, so a per-item figure cannot be tracked across the boundary; the facade
    /// accumulates (see MblcProgressReporter for the full rationale).
    /// </summary>
    PROGRESS = 1,
    /// <summary>
    /// A formatted log line (Logging level filter already applied). message = the line
    /// (core-allocated — free via mblc_string_free, NOT libc malloc). Invoked from whichever
    /// thread logged.
    /// </summary>
    LOG = 2,
    /// <summary>
    /// A background operation (library sync / convert) reached a terminal state.
    /// opHandle = the operation, status = MBLC_OK / MBLC_ERR_CANCELLED / MBLC_ERR_* ,
    /// message = optional detail (core-allocated — free via mblc_string_free, NOT libc malloc).
    /// </summary>
    OPERATION_COMPLETED = 3,
  }

  /// <summary>
  /// mblc_settings_* key values. Mirrored in mblc.h (enum MblcSettingsKey).
  /// Int-valued keys: boolean toggles (0/1), INITIAL_SORTING (EInitialSorting ordinal),
  /// DOWNLOAD_QUALITY (reduced choices: 0 = Normal, 1 = High — the UI-level choice set,
  /// mapped to full EDownloadQuality internally), EXPORT_TO_AAX (tri-state: -1 = unset,
  /// 0 = false, 1 = true). String-valued keys: DOWNLOAD_DIR, EXPORT_DIR.
  /// </summary>
  public enum MblcSettingsKey : int {
    DOWNLOAD_DIR = 0,
    EXPORT_DIR = 1,
    AUTO_REFRESH = 2,
    AUTO_UPDATE_LIBRARY = 3,
    AUTO_OPEN_DOWNLOAD_DIALOG = 4,
    INCLUDE_ADULT_PRODUCTS = 5,
    HIDE_UNAVAILABLE_PRODUCTS = 6,
    MULTI_PART_DOWNLOAD = 7,
    KEEP_ENCRYPTED_FILES = 8,
    ENCRYPT_CONFIGURATION = 9,
    INITIAL_SORTING = 10,
    DOWNLOAD_QUALITY = 11,
    EXPORT_TO_AAX = 12,
  }

  /// <summary>
  /// The event struct passed to the registered event callback. Blittable; the pointer is only
  /// valid DURING the callback invocation (the callback must copy anything it retains;
  /// event.message is heap-allocated and must be released with mblc_string_free).
  /// Mirrored in mblc.h (struct MblcEvent) — keep field order in sync.
  /// </summary>
  [StructLayout (LayoutKind.Sequential)]
  public unsafe struct MblcEvent {
    public int kind;              // MblcEventKind
    public int status;            // MblcStatus (meaningful for OPERATION_COMPLETED only)
    public int opHandle;          // operation handle (0 = not operation-related)
    public int profileHandle;     // profile handle (0 = not profile-related)
    public int itemId;            // conversion DB Id (STATE_CHANGED); 0 otherwise
    public int state;             // EConversionState ordinal (STATE_CHANGED); -1 otherwise
    public int progressTotal;     // PROGRESS: batch item count; 0 otherwise
    public int progressDone;      // PROGRESS: cumulative completed items; 0 otherwise
    public int progressPermille;  // PROGRESS: cumulative step progress 0..1000; 0 otherwise
    public byte* message;         // UTF-8, core-allocated (mblc_string_free) or NULL
  }

  /// <summary>
  /// One registered Audible profile (from AudibleClient.GetProfilesAsync — IProfileKeyEx).
  /// The raw AccountId is deliberately NOT exposed (the original UI masked it); profile
  /// selection works on the (id, region) pair alone. Mirrored in mblc.h.
  /// </summary>
  [StructLayout (LayoutKind.Sequential)]
  public unsafe struct MblcProfileDesc {
    public uint id;               // configuration profile Id (IProfileKey.Id)
    public int region;            // ERegion ordinal (0 = de, 1 = us, 2 = uk, ...)
    public byte* accountName;     // UTF-8, core-allocated or NULL
    public byte* deviceName;      // UTF-8, core-allocated or NULL
    public int current;           // 1 = the currently selected profile, 0 otherwise
  }

  /// <summary>
  /// A core-allocated array of MblcProfileDesc (mblc_profiles_list). Release the whole thing
  /// with mblc_profile_list_free (frees each string + the array; the list struct itself lives
  /// in caller memory and is NOT freed). Mirrored in mblc.h.
  /// </summary>
  [StructLayout (LayoutKind.Sequential)]
  public unsafe struct MblcProfileList {
    public int count;
    public MblcProfileDesc* items; // NULL when count = 0
  }

  /// <summary>
  /// One library book (or one part of a multipart book) as shown in the original grid.
  /// Mirrored in mblc.h. For mblc_book_at the STRUCT is caller memory (out-param) but the
  /// string fields are core-allocated — free each with mblc_string_free. For list results
  /// (mblc_book_components) use mblc_book_list_free for the whole array.
  /// </summary>
  [StructLayout (LayoutKind.Sequential)]
  public unsafe struct MblcBookDesc {
    public int dbId;              // Book.Id
    public int conversionId;      // Conversion.Id (-1 when absent)
    public byte* asin;            // UTF-8, core-allocated
    public byte* title;           // UTF-8, core-allocated
    public byte* author;          // UTF-8 (MultiAuthors), core-allocated or NULL
    public byte* narrator;        // UTF-8 (MultiNarrators), core-allocated or NULL
    public int state;             // EConversionState ordinal (unknown when no conversion)
    public long sizeBytes;        // FileSizeBytes; -1 when unknown
    public int runtimeSeconds;    // RunTimeLengthSeconds; -1 when unknown
    public int partNumber;        // 0 for book-level rows; Component.PartNumber otherwise
    public int isComponent;       // 1 for component (part) rows, 0 for book-level rows
    public int deleted;           // 1 deleted / 0 not / -1 unknown
  }

  /// <summary>
  /// A core-allocated array of MblcBookDesc (mblc_book_components). Release with
  /// mblc_book_list_free. Mirrored in mblc.h.
  /// </summary>
  [StructLayout (LayoutKind.Sequential)]
  public unsafe struct MblcBookList {
    public int count;
    public MblcBookDesc* items; // NULL when count = 0
  }
}