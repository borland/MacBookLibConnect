// CoreBridge.swift — plan.md Task 13 (2026-12-12): the thin Swift wrapper around the MBLC
// C-ABI surface (macos/Interop/include/mblc.h, module MBLC). New file — no original
// counterpart; the flows it will mirror in Task 14 are the original WinForms UI's
// (NewProfileForm login, ManageProfilesForm select/remove, BookLibForm resync, MainForm
// convert — read-only reference repo).
//
// DESIGN (correctness points carried over from the Task 11 contract):
// - EVENT CALLBACK: mblc_set_event_callback takes a plain C function pointer that fires
//   SYNCHRONOUSLY on core WORKER THREADS (serialized; must not block). The trampoline
//   below is a NON-CAPTURING closure so Swift converts it to a raw Cdecl function pointer —
//   there is NO managed delegate and NO @convention(block) anywhere near the boundary (the
//   core is Native AOT; a managed delegate would be UB). The trampoline copies the event
//   into an immutable MblcEventSnapshot (the MblcEvent struct + its message string are only
//   valid DURING the callback), frees the core-allocated message via mblc_string_free, and
//   hops to the main actor (Task { @MainActor in ... }) before touching SwiftUI state.
// - STRING OWNERSHIP: core-allocated UTF-8 strings (NativeMemory.Alloc — NOT libc malloc)
//   are wrapped in MblcString, an RAII owner that releases the EXACT returned pointer via
//   mblc_string_free on deinit. NEVER call free() on them (mixing allocators is UB).
//   List results (profiles/books) are the exception: mblc_profile_list_free /
//   mblc_book_list_free free the array AND every string inside it wholesale — list-item
//   strings are COPIED to Swift values first and never wrapped (that would double-free).
//   Caller-side strings (dataDir, pastedUrl, asins) are BORROWED for the call duration.
// - BOOLS are int32 on both sides (0/non-zero) — mapped with != 0 / ? 1 : 0.
// - STATUS: every call returns int32 (0 = MBLC_OK, negative = error); non-OK throws
//   MblcCallError surfacing mblc_last_error(). "Start" functions return a POSITIVE op
//   handle on success or a negative status — wrapped as async with waitForOperation
//   polling (mblc_op_status; MBLC_RUNNING = -1000 while live).
// - THREADING: the BLOCKING exports (mblc_init, mblc_login_complete, mblc_profiles_list,
//   mblc_profile_select, mblc_profile_remove — up to 120 s bridges) run inside
//   Task.detached so they never execute on the main actor (mblc.h: "CALL THEM FROM A
//   BACKGROUND QUEUE, never from a UI/main thread"). Light synchronous exports
//   (mblc_op_status, mblc_books_count, mblc_book_at) also run detached for uniformity.
//
// TASK 14 NOTE: the API surface below (profiles/login/library/convert/settings + the event
// stream via recentEvents) is what the feature screens build on. Add screens by calling
// these async methods from @MainActor views; drive per-item progress from
// MblcEventSnapshot (kind = progress/stateChanged/operationCompleted).

import Foundation
import MBLC

// MARK: - Error surfacing

/// Thrown when an mblc_* call returns a non-OK status (or fails its NULL-result contract),
/// carrying the operation name, the raw status code, and mblc_last_error() detail.
struct MblcCallError: Error, CustomStringConvertible {
  let operation: String
  let status: Int32
  let detail: String

  var description: String {
    "\(operation): \(MblcCallError.describeStatus(status)) — \(detail)"
  }

  /// Builds an error for a call whose failure mode is "NULL result + mblc_last_error detail"
  /// (mblc_version / mblc_login_begin). Reads the detail NOW (the next export clears it).
  static func nullResult(_ operation: String) -> MblcCallError {
    MblcCallError(operation: operation,
                  status: MBLC_ERR_INTERNAL.rawValue,
                  detail: mblcLastErrorDetail())
  }

  /// Human-readable name for a status code (mirrors mblc.h enum MblcStatus; the imported
  /// C enum cases are globals of type MblcStatus — compared via .rawValue, Int32).
  static func describeStatus(_ status: Int32) -> String {
    switch status {
    case MBLC_OK.rawValue:                 return "MBLC_OK"
    case MBLC_ERR_NOT_INITIALIZED.rawValue: return "MBLC_ERR_NOT_INITIALIZED"
    case MBLC_ERR_INVALID_ARG.rawValue:    return "MBLC_ERR_INVALID_ARG"
    case MBLC_ERR_NOT_FOUND.rawValue:      return "MBLC_ERR_NOT_FOUND"
    case MBLC_ERR_IO.rawValue:             return "MBLC_ERR_IO"
    case MBLC_ERR_NETWORK.rawValue:        return "MBLC_ERR_NETWORK"
    case MBLC_ERR_AUTH.rawValue:           return "MBLC_ERR_AUTH"
    case MBLC_ERR_OPERATION.rawValue:      return "MBLC_ERR_OPERATION"
    case MBLC_ERR_BUSY.rawValue:           return "MBLC_ERR_BUSY"
    case MBLC_ERR_TIMEOUT.rawValue:        return "MBLC_ERR_TIMEOUT"
    case MBLC_ERR_CANCELLED.rawValue:      return "MBLC_ERR_CANCELLED"
    case MBLC_ERR_INTERNAL.rawValue:       return "MBLC_ERR_INTERNAL"
    case MBLC_RUNNING.rawValue:            return "MBLC_RUNNING"
    default:                               return "status \(status)"
    }
  }
}

/// Reads mblc_last_error() (core-allocated → MblcString RAII → mblc_string_free) for an
/// error detail. NULL when the core set none.
func mblcLastErrorDetail() -> String {
  guard let raw = mblc_last_error() else { return "no detail from mblc_last_error()" }
  return MblcString(taking: raw).value ?? "<unprintable>"
}

/// Throws MblcCallError unless `status == MBLC_OK`. (Void-returning: every call site
/// discards the status on success and reads the out-params instead.)
func mblcCheck(_ status: Int32, _ operation: String) throws {
  guard status == MBLC_OK.rawValue else {
    throw MblcCallError(operation: operation, status: status, detail: mblcLastErrorDetail())
  }
}

// MARK: - String ownership (RAII)

/// RAII owner of a core-allocated UTF-8 string returned by the mblc_* C API:
/// mblc_version, mblc_last_error, mblc_login_begin, mblc_settings_get_string, the
/// standalone string fields of an MblcBookDesc from mblc_book_at, and MblcEvent.message.
///
/// OWNERSHIP CONTRACT (mblc.h "STRING OWNERSHIP"): these pointers come from the .NET
/// runtime native allocator (NativeMemory.Alloc) — deliberately NOT libc malloc. This
/// wrapper releases the pointer EXCLUSIVELY via mblc_string_free, passing the exact pointer
/// the core returned, when it is deallocated. NEVER call free() (or any libc allocator) on
/// such a pointer — mixing allocators is UB.
///
/// NOT for list-item strings: MblcProfileList / MblcBookList items are freed wholesale by
/// mblc_profile_list_free / mblc_book_list_free (which free every string inside); wrapping
/// those in MblcString would double-free. Copy their values and let the list-free release
/// them (see profiles() / bookComponents() below).
final class MblcString {
  private let pointer: UnsafeMutablePointer<CChar>?

  /// Takes ownership of a core-allocated string pointer (NULL = no value — e.g. an unset
  /// settings string). Freed via mblc_string_free on deinit.
  init(taking pointer: UnsafeMutablePointer<CChar>?) {
    self.pointer = pointer
  }

  deinit {
    if let pointer {
      mblc_string_free(pointer)
    }
  }

  /// The UTF-8 contents as a Swift String, or nil when the core returned NULL.
  var value: String? {
    pointer.map { String(cString: $0) }
  }
}

// MARK: - Events

/// MblcEventKind values as Int32. NOTE: the imported C enums' rawValue types differ —
/// clang picks an UNSIGNED underlying type for enums whose values are all non-negative
/// (MblcEventKind 0..3, MblcSettingsKey 0..12 → UInt32 rawValue) but a SIGNED one for
/// enums with negative values (MblcStatus → Int32 rawValue). The MblcEvent.kind FIELD is
/// int32_t (Int32), so event kinds are compared through these Int32 constants — which stay
/// in sync with the header via the imported globals.
/// INTERNAL (was private at Task 13): Task 14's screens filter `recentEvents` with these
/// constants (Library/Convert apply stateChanged + progress events). Swift-side-only change.
enum EventKind {
  static let stateChanged: Int32 = Int32(MBLC_EVENT_STATE_CHANGED.rawValue)
  static let progress: Int32 = Int32(MBLC_EVENT_PROGRESS.rawValue)
  static let log: Int32 = Int32(MBLC_EVENT_LOG.rawValue)
  static let operationCompleted: Int32 = Int32(MBLC_EVENT_OPERATION_COMPLETED.rawValue)
}

/// Immutable snapshot of one MblcEvent, copied on the core's worker thread inside the C
/// callback. The MblcEvent struct pointer and its `message` string are valid ONLY during
/// the callback (mblc.h), so the snapshot copies every field; the core-allocated message is
/// then released via mblc_string_free (never free()).
struct MblcEventSnapshot: Identifiable {
  let id = UUID()
  let kind: Int32          // MblcEventKind
  let status: Int32        // MblcStatus (meaningful for operationCompleted only)
  let opHandle: Int32
  let profileHandle: Int32
  let itemId: Int32        // conversion DB Id (stateChanged)
  let state: Int32         // EConversionState ordinal (stateChanged); -1 otherwise
  let progressTotal: Int32
  let progressDone: Int32
  let progressPermille: Int32
  let message: String?

  init(_ evt: UnsafePointer<MblcEvent>) {
    kind = evt.pointee.kind
    status = evt.pointee.status
    opHandle = evt.pointee.opHandle
    profileHandle = evt.pointee.profileHandle
    itemId = evt.pointee.itemId
    state = evt.pointee.state
    progressTotal = evt.pointee.progressTotal
    progressDone = evt.pointee.progressDone
    progressPermille = evt.pointee.progressPermille
    if let message = evt.pointee.message {
      self.message = String(cString: message)
      // Core-allocated — mblc_string_free ONLY (never free()).
      mblc_string_free(evt.pointee.message)
    } else {
      self.message = nil
    }
  }

  var kindName: String {
    switch kind {
    case EventKind.stateChanged:       return "stateChanged"
    case EventKind.progress:            return "progress"
    case EventKind.log:                 return "log"
    case EventKind.operationCompleted:  return "operationCompleted"
    default:                           return "event(\(kind))"
    }
  }

  /// One-line UI rendering of the event.
  var summary: String {
    switch kind {
    case EventKind.stateChanged:
      return "state #\(itemId) -> \(state)\(message.map { " (\($0))" } ?? "")"
    case EventKind.progress:
      return "progress \(progressDone)/\(progressTotal) (\(progressPermille/10).%)"
    case EventKind.operationCompleted:
      return "op \(opHandle): \(MblcCallError.describeStatus(status))\(message.map { " — \($0)" } ?? "")"
    default:
      return message ?? kindName
    }
  }
}

// MARK: - Descriptors

/// One registered Audible profile (mirrors MblcProfileDesc; the raw AccountId is
/// deliberately not exposed by the core — selection works on (id, region) alone).
struct MblcProfile: Identifiable, Hashable {
  let id: UInt32        // configuration profile Id
  let region: Int32     // ERegion ordinal (0 = de, 1 = us, 2 = uk, ...)
  let accountName: String?
  let deviceName: String?
  let isCurrent: Bool   // int32 bool from the core (0/1)
}

/// One library book row (mirrors MblcBookDesc). deleted stays tri-state (1/0/-1 =
/// deleted/not/unknown); sizeBytes/runtimeSeconds are -1 when unknown.
struct MblcBook: Identifiable, Hashable {
  var id: Int32 { dbId }
  let dbId: Int32
  let conversionId: Int32   // -1 when absent
  let asin: String?
  let title: String?
  let author: String?
  let narrator: String?
  let state: Int32          // EConversionState ordinal (unknown when no conversion)
  let sizeBytes: Int64
  let runtimeSeconds: Int32
  let partNumber: Int32     // 0 for book-level rows
  let isComponent: Bool
  let deleted: Int32        // tri-state
}

// MARK: - CoreBridge

/// The app's bridge to the MBLC core: a @MainActor ObservableObject wrapping the
/// synchronous C-ABI surface in async/throws Swift APIs. SwiftUI state is only ever
/// touched on the main actor; blocking C calls run detached (see file header).
@MainActor
final class CoreBridge: ObservableObject {

  /// Process-wide singleton (the C event callback holds an unretained pointer to it).
  static let shared = CoreBridge()

  // MARK: published state (Task 14 screens build on these)

  @Published private(set) var isInitialized = false
  @Published private(set) var coreVersion: String?
  @Published private(set) var smokeResult: String?
  /// Bounded log (most recent 200) of core events — the worker-thread callback marshaled
  /// to the main actor. Task 14 drives per-item progress / state changes from this stream.
  @Published private(set) var recentEvents: [MblcEventSnapshot] = []
  /// The currently selected profile handle (0 = none). Handles go stale when another
  /// profile is selected or the current one is removed (mblc.h) — stale use returns
  /// MBLC_ERR_NOT_FOUND (re-select).
  @Published private(set) var currentProfileHandle: Int32 = 0

  // MARK: live operation state (bridge-level, NOT view-local)
  //
  // The sidebar's `switch selection` RECREATES each detail view on every tab switch, so any
  // op progress held in a screen's @State is destroyed when the user switches away and back
  // (an in-flight download would silently reset to "Idle" even though the core keeps working).
  // These @Published properties live on the singleton bridge — which outlives every view — so
  // progress survives tab switches. appendEvent updates them live from the core's event stream;
  // the screens just observe.

  /// Active convert (download/decrypt/convert) op handle, 0 = none. Drives the Convert screen's
  /// progress pane + the Run/Abort gate.
  @Published private(set) var activeConvertOpHandle: Int32 = 0
  /// How many items (ASINs) the active op was STARTED with. The progress display reads THIS — not
  /// the live table selection, which is view-local and lost when the screen is recreated (tab
  /// switch), so the count can never read "0 items" mid-run.
  @Published private(set) var convertItemCount: Int = 0
  @Published private(set) var convertProgressDone: Int32 = 0
  @Published private(set) var convertProgressTotal: Int32 = 0
  @Published private(set) var convertProgressPermille: Int32 = 0
  /// ASIN -> live EConversionState ordinal for the active op's items (stateChanged events).
  @Published private(set) var convertItemStates: [String: Int32] = [:]
  @Published private(set) var convertStatusMessage: String?
  @Published private(set) var convertErrorMessage: String?

  /// Active library-sync op handle, 0 = none (the Library screen's Resync). Same rationale as
  /// the convert state above — a sync in flight must survive tab switches.
  @Published private(set) var activeSyncOpHandle: Int32 = 0
  @Published private(set) var syncStatusMessage: String?

  private var eventCallbackRegistered = false

  // MARK: - Event callback plumbing

  /// Registers the core event callback (idempotent; re-registration replaces the previous
  /// callback — mblc.h). The core holds the userData pointer for the process lifetime, so
  /// `self` (the singleton) is passed unretained.
  func startReceivingEvents() {
    guard !eventCallbackRegistered else { return }
    mblc_set_event_callback(
      CoreBridge.eventTrampoline,
      Unmanaged.passUnretained(self).toOpaque())
    eventCallbackRegistered = true
  }

  /// The C-convention trampoline handed to mblc_set_event_callback. MUST be non-capturing
  /// so Swift converts it to a plain Cdecl function pointer (the core expects a raw
  /// `delegate* unmanaged[Cdecl]`; a managed delegate / @convention(block) would be UB
  /// across the AOT boundary). Runs synchronously on a core worker thread and MUST NOT
  /// block (mblc.h): it only copies the event and dispatches to the main actor.
  private nonisolated static let eventTrampoline: MblcEventCallback = { evt, userData in
    guard let evt, let userData else { return }
    let bridge = Unmanaged<CoreBridge>.fromOpaque(userData).takeUnretainedValue()
    bridge.handleEventOnWorkerThread(evt)
  }

  /// Worker-thread side of the trampoline: copy the (callback-scoped) event into an
  /// immutable snapshot — releasing the core-allocated message via mblc_string_free —
  /// then hop to the main actor.
  nonisolated private func handleEventOnWorkerThread(_ evt: UnsafePointer<MblcEvent>) {
    let snapshot = MblcEventSnapshot(evt)
    Task { @MainActor in
      self.appendEvent(snapshot)
    }
  }

  private func appendEvent(_ snapshot: MblcEventSnapshot) {
    recentEvents.append(snapshot)
    if recentEvents.count > 200 {
      recentEvents.removeFirst(recentEvents.count - 200)
    }
    applyOpEvent(snapshot)
  }

  /// Folds an event into the live convert-op state (aggregate progress + per-ASIN state icons),
  /// filtered to the ACTIVE op handle. Runs on the main actor (appendEvent is reached only via
  /// the main-actor hop in handleEventOnWorkerThread), so the @Published writes are safe and the
  /// Convert screen re-renders whether or not it is the visible tab.
  private func applyOpEvent(_ event: MblcEventSnapshot) {
    guard activeConvertOpHandle != 0, event.opHandle == activeConvertOpHandle else { return }
    switch event.kind {
    case EventKind.progress:
      convertProgressDone = event.progressDone
      convertProgressTotal = event.progressTotal
      convertProgressPermille = event.progressPermille
    case EventKind.stateChanged:
      if let asin = event.message, !asin.isEmpty {
        convertItemStates[asin] = event.state
      }
    default:
      break
    }
  }

  // MARK: - init / version

  /// One-time core setup (idempotent in the core — first call wins). dataDir redirects the
  /// BOOK DATABASE location only; the other directories stay at the ApplEnv defaults under
  /// ~/Library/Application Support/audiamus/MacBookLibConnect (plan Q3 as corrected in
  /// Task 3). BLOCKING (DB startup) → runs detached, never on the main actor.
  func initialize(dataDir: String, logLevel: Int32 = 1) async throws {
    try await Task.detached(priority: .utility) {
      try dataDir.withCString { ptr in
        try mblcCheck(mblc_init(ptr, logLevel), "mblc_init")
      }
    }.value
    isInitialized = true
  }

  /// Core version string (e.g. "MacBookLibConnect.Core 0.14.1"). Core-allocated →
  /// MblcString RAII (mblc_string_free).
  func version() async throws -> String {
    try await Task.detached {
      let owned = MblcString(taking: mblc_version())
      guard let value = owned.value else {
        throw MblcCallError.nullResult("mblc_version")
      }
      return value
    }.value
  }

  // MARK: - Settings

  /// Reads an int-valued setting (bool toggles, INITIAL_SORTING, DOWNLOAD_QUALITY,
  /// EXPORT_TO_AAX tri-state). Keys: the imported MblcSettingsKey globals
  /// (MBLC_SETTING_DOWNLOAD_DIR, ...).
  func getSettingInt(_ key: MblcSettingsKey) async throws -> Int32 {
    try await Task.detached {
      var out: Int32 = 0
      try mblcCheck(mblc_settings_get_int(key, &out), "mblc_settings_get_int")
      return out
    }.value
  }

  /// Writes an int-valued setting (persists automatically — mirrors the original UI's
  /// edit-then-save flow). Bool toggles are int32 0/1.
  func setSettingInt(_ key: MblcSettingsKey, _ value: Int32) async throws {
    try await Task.detached {
      try mblcCheck(mblc_settings_set_int(key, value), "mblc_settings_set_int")
    }.value
  }

  /// Reads a string-valued setting (DOWNLOAD_DIR / EXPORT_DIR). nil = "not set"
  /// (MBLC_OK with a NULL out-value, per mblc.h). Core-allocated → MblcString RAII.
  func getSettingString(_ key: MblcSettingsKey) async throws -> String? {
    try await Task.detached {
      var out: UnsafeMutablePointer<CChar>? = nil
      try mblcCheck(mblc_settings_get_string(key, &out), "mblc_settings_get_string")
      return MblcString(taking: out).value
    }.value
  }

  /// Writes a string-valued setting (the value is BORROWED for the call duration).
  func setSettingString(_ key: MblcSettingsKey, _ value: String) async throws {
    try await Task.detached {
      try value.withCString {
        try mblcCheck(mblc_settings_set_string(key, $0), "mblc_settings_set_string")
      }
    }.value
  }

  /// Explicit settings save (usually unnecessary — set_* persist automatically).
  func saveSettings() async throws {
    try await Task.detached {
      try mblcCheck(mblc_settings_save(), "mblc_settings_save")
    }.value
  }

  // MARK: - Login

  /// Login step 1 (mirrors the original NewProfileForm): build the authorization URL —
  /// open it in a browser (NSWorkspace), then paste the landed URL into completeLogin.
  /// withPreAmazonUsername is only valid for de/uk/us (else INVALID_ARG via last_error).
  /// MUST precede completeLogin (PKCE state lives in the client). Core-allocated URL →
  /// MblcString RAII.
  func beginLogin(region: Int32, withPreAmazonUsername: Bool) async throws -> String {
    try await Task.detached {
      let owned = MblcString(taking: mblc_login_begin(region, withPreAmazonUsername ? 1 : 0))
      guard let url = owned.value else {
        throw MblcCallError.nullResult("mblc_login_begin")
      }
      return url
    }.value
  }

  /// Login step 2: complete device registration from the pasted browser URL (the URL is
  /// BORROWED). BLOCKING (live HTTP device registration, up to 120 s) → runs detached;
  /// never on the main actor. MBLC_OK includes the core's deregistrationFailed outcome
  /// (informational success — the original UI treats it the same way).
  func completeLogin(pastedUrl: String) async throws {
    try await Task.detached(priority: .utility) {
      try pastedUrl.withCString {
        try mblcCheck(mblc_login_complete($0), "mblc_login_complete")
      }
    }.value
    await refreshStartupStatus()
  }

  // MARK: - Profiles

  /// Lists registered profiles. BLOCKING (local config read) → detached. The descriptor
  /// array + every string inside it are core-allocated and released WHOLESALE by
  /// mblc_profile_list_free (deferred) — item strings are COPIED to Swift values first;
  /// wrapping them in MblcString would double-free.
  func profiles() async throws -> [MblcProfile] {
    try await Task.detached {
      var list = MblcProfileList() // zero-initialized caller-memory struct
      try mblcCheck(mblc_profiles_list(&list), "mblc_profiles_list")
      defer { mblc_profile_list_free(&list) } // frees array + every string; zeroes the struct
      guard let items = list.items else { return [] }
      return (0..<Int(list.count)).map { index in
        let item = items[index]
        return MblcProfile(
          id: item.id,
          region: item.region,
          accountName: item.accountName.map { String(cString: $0) },
          deviceName: item.deviceName.map { String(cString: $0) },
          isCurrent: item.current != 0)
      }
    }.value
  }

  // MARK: - Last-used profile persistence (UserDefaults)
  //
  // The core persists the selected profile too (mblc_profile_select writes
  // DownloadSettings.Profile), but as a (region, accountAlias) key the facade does not expose
  // as (configId, region) — so bootstrap cannot restore it from the core alone. The app is the
  // only selector, so remembering the last (configId, region) it selected here faithfully
  // mirrors "the profile the user used last". bootstrap() restores it on launch (verifying it
  // still exists, else falling back to the first); selectProfile records it; removeProfile
  // clears it when the removed profile is the remembered one.

  private static let lastProfileDefaultsKey = "mblc.lastSelectedProfile"

  private func rememberLastProfile(configId: Int32, region: Int32) {
    UserDefaults.standard.set([configId, region], forKey: Self.lastProfileDefaultsKey)
  }

  /// The last (configId, region) the app selected, or nil when never selected / cleared.
  private func rememberedLastProfile() -> (configId: Int32, region: Int32)? {
    guard let pair = UserDefaults.standard.array(forKey: Self.lastProfileDefaultsKey) as? [Int],
          pair.count == 2 else { return nil }
    return (configId: Int32(clamping: pair[0]), region: Int32(clamping: pair[1]))
  }

  private func clearRememberedProfileIfMatches(configId: Int32, region: Int32) {
    guard let last = rememberedLastProfile(),
          last.configId == configId, last.region == region else { return }
    UserDefaults.standard.removeObject(forKey: Self.lastProfileDefaultsKey)
  }

  /// Selects a profile by (configId, region) identity (mirrors ManageProfilesForm).
  /// BLOCKING → detached. Returns the NEW profile handle; previous handles go stale
  /// (mblc.h). Note: a non-OK mblc_last_error alongside MBLC_OK means the selection
  /// succeeded but persisting it failed — informational, not an error (mblc.h).
  @discardableResult
  func selectProfile(configId: Int32, region: Int32) async throws -> Int32 {
    let handle = try await Task.detached {
      var outHandle: Int32 = 0
      try mblcCheck(mblc_profile_select(configId, region, &outHandle), "mblc_profile_select")
      return outHandle
    }.value
    currentProfileHandle = handle
    rememberLastProfile(configId: configId, region: region)
    await refreshStartupStatus()
    return handle
  }

  /// Removes a profile by (configId, region) identity (mirrors ManageProfilesForm).
  /// BLOCKING → detached. On success the core clears the current profile — any selected
  /// handle goes stale and the persisted selection is cleared (original MainForm flow).
  func removeProfile(configId: Int32, region: Int32) async throws {
    try await Task.detached {
      try mblcCheck(mblc_profile_remove(configId, region), "mblc_profile_remove")
    }.value
    currentProfileHandle = 0
    clearRememberedProfileIfMatches(configId: configId, region: region)
    await refreshStartupStatus()
  }

  /// Rebuilds the bootstrap status line's profile-state suffix from live profile state, so the
  /// sidebar line never goes stale after sign-in / profile selection / removal. bootstrap()
  /// captures a one-time snapshot ("... no profiles registered"); without this the line would
  /// keep that text after the user signs in. Only refreshes while the line still shows the
  /// bootstrap "core … initialized" form, so an in-flight or finished library-sync status
  /// ("Initializing library …", "Library sync …") and "initialization failed" are preserved.
  func refreshStartupStatus() async {
    guard let version = coreVersion,
          let current = startupStatus, current.hasPrefix ("core ") else { return }
    var suffix: String
    do {
      let profiles = try await profiles()
      if currentProfileHandle != 0 {
        suffix = "; profile handle \(currentProfileHandle) active"
      } else if profiles.isEmpty {
        suffix = "; no profiles registered"
      } else {
        suffix = "; \(profiles.count) profile\(profiles.count == 1 ? "" : "s") registered"
      }
    } catch {
      suffix = "; profile list unavailable — \(error)"
    }
    startupStatus = "core \(version) initialized\(suffix)"
  }

  // MARK: - Library

  /// Starts a background library sync (GetLibraryAsync + cover images — the original
  /// BookLibForm resync flow); returns the op handle. Completion: an
  /// MBLC_EVENT_OPERATION_COMPLETED event (via recentEvents) or waitForOperation polling.
  /// Cancellation is BEST-EFFORT (mblc.h — the core's GetLibraryAsync has no cancellation
  /// seam). Handle contract: positive handle on success, negative MblcStatus on failure.
  func startLibrarySync(profileHandle: Int32, resync: Bool) async throws -> Int32 {
    try await Task.detached {
      let status = mblc_library_sync(profileHandle, resync ? 1 : 0)
      if status > 0 { return status }
      throw MblcCallError(operation: "mblc_library_sync", status: status,
                          detail: mblcLastErrorDetail())
    }.value
  }

  /// Starts a library sync AND tracks it at the bridge level (activeSyncOpHandle +
  /// syncStatusMessage) so the Library screen's progress survives tab switches. The completion
  /// task settles the terminal status + clears the handle; the screen reloads on the change.
  @discardableResult
  func startSyncTracked(profileHandle: Int32, resync: Bool) async throws -> Int32 {
    let handle = try await startLibrarySync(profileHandle: profileHandle, resync: resync)
    activeSyncOpHandle = handle
    syncStatusMessage = resync ? "Full library resynchronization ..." : "Adding new books ..."
    Task { @MainActor in
      do {
        let status = try await waitForOperation(handle)
        if activeSyncOpHandle == handle {
          activeSyncOpHandle = 0
          syncStatusMessage = "Library sync finished: \(MblcCallError.describeStatus(status))"
        }
      } catch {
        if activeSyncOpHandle == handle {
          activeSyncOpHandle = 0
          syncStatusMessage = "Library sync failed — \(error)"
        }
      }
    }
    return handle
  }

  /// Number of books in the already-synced library (synchronous in the core).
  func booksCount(profileHandle: Int32) async throws -> Int32 {
    try await Task.detached {
      var count: Int32 = 0
      try mblcCheck(mblc_books_count(profileHandle, &count), "mblc_books_count")
      return count
    }.value
  }

  /// Re-derives each conversion's download state from the files on disk (mblc_state_rescan):
  /// conversions whose state claims files that were deleted behind the app's back are demoted
  /// (local_locked / remote), so the library stops claiming downloads that no longer exist.
  /// Returns the number of conversions reset. Synchronous in the core (one DB pass +
  /// File.Exists checks) — no op handle, no progress events.
  func rescanFileStates(profileHandle: Int32) async throws -> Int32 {
    try await Task.detached {
      var resets: Int32 = 0
      try mblcCheck(mblc_state_rescan(profileHandle, &resets), "mblc_state_rescan")
      return resets
    }.value
  }

  /// Fetches one book row by index. The MblcBookDesc STRUCT is caller memory, but its four
  /// string fields are core-allocated STANDALONE strings (mblc.h: "free each of its four
  /// string fields with mblc_string_free") → each is wrapped in MblcString (RAII) and
  /// copied; they are NOT list items, so no list-free applies.
  func book(at index: Int32, profileHandle: Int32) async throws -> MblcBook {
    try await Task.detached {
      var desc = MblcBookDesc() // zero-initialized caller-memory struct
      try mblcCheck(mblc_book_at(profileHandle, index, &desc), "mblc_book_at")
      let asin = MblcString(taking: desc.asin)
      let title = MblcString(taking: desc.title)
      let author = MblcString(taking: desc.author)
      let narrator = MblcString(taking: desc.narrator)
      return MblcBook(
        dbId: desc.dbId,
        conversionId: desc.conversionId,
        asin: asin.value,
        title: title.value,
        author: author.value,
        narrator: narrator.value,
        state: desc.state,
        sizeBytes: desc.sizeBytes,
        runtimeSeconds: desc.runtimeSeconds,
        partNumber: desc.partNumber,
        isComponent: desc.isComponent != 0,
        deleted: desc.deleted)
    }.value
  }

  /// Fetches a book's component (multipart part) rows. Whole array released by
  /// mblc_book_list_free (deferred); item strings COPIED first (never MblcString-wrapped —
  /// that would double-free against the list-free).
  func bookComponents(bookIndex: Int32, profileHandle: Int32) async throws -> [MblcBook] {
    try await Task.detached {
      var list = MblcBookList() // zero-initialized caller-memory struct
      try mblcCheck(mblc_book_components(profileHandle, bookIndex, &list), "mblc_book_components")
      defer { mblc_book_list_free(&list) }
      guard let items = list.items else { return [] }
      return (0..<Int(list.count)).map { index in
        let item = items[index]
        return MblcBook(
          dbId: item.dbId,
          conversionId: item.conversionId,
          asin: item.asin.map { String(cString: $0) },
          title: item.title.map { String(cString: $0) },
          author: item.author.map { String(cString: $0) },
          narrator: item.narrator.map { String(cString: $0) },
          state: item.state,
          sizeBytes: item.sizeBytes,
          runtimeSeconds: item.runtimeSeconds,
          partNumber: item.partNumber,
          isComponent: item.isComponent != 0,
          deleted: item.deleted)
      }
    }.value
  }

  // MARK: - Convert operations

  /// Starts a download/decrypt/convert operation for the given ASINs (the original
  /// MainForm convert flow; exports to AAX only when the EXPORT_TO_AAX setting is
  /// enabled); returns the op handle. quality: 0 = Normal, 1 = High (reduced choices).
  /// The ASINs are BORROWED for the call duration (the core never retains them) — passed
  /// as strdup'd C strings in a temporary pointer array; libc allocation is safe HERE
  /// because the never-free() rule applies to CORE-allocated pointers only.
  func startConvert(profileHandle: Int32, asins: [String], quality: Int32,
                    multiPart: Bool, keepEncrypted: Bool) async throws -> Int32 {
    guard !asins.isEmpty else {
      throw MblcCallError(operation: "mblc_convert_start",
                          status: MBLC_ERR_INVALID_ARG.rawValue,
                          detail: "no ASINs given")
    }
    return try await Task.detached {
      let cAsins = asins.map { strdup($0)! } // borrowed strings; freed below
      defer { cAsins.forEach { free($0) } }
      return try cAsins.withUnsafeBufferPointer { buf -> Int32 in
        let ptrs = UnsafeMutablePointer<UnsafePointer<CChar>?>.allocate(capacity: cAsins.count)
        defer { ptrs.deallocate() }
        for (i, cAsin) in buf.enumerated() { ptrs[i] = UnsafePointer(cAsin) }
        let status = mblc_convert_start(profileHandle, ptrs, Int32(cAsins.count),
                                        quality, multiPart ? 1 : 0, keepEncrypted ? 1 : 0)
        if status > 0 { return status }
        throw MblcCallError(operation: "mblc_convert_start", status: status,
                            detail: mblcLastErrorDetail())
      }
    }.value
  }

  /// Cancels a running operation (convert ops honour it via the job's cancellation token;
  /// library syncs are best-effort). Cancelling a terminal op is a no-op MBLC_OK.
  func cancelConvert(opHandle: Int32) async throws {
    try await Task.detached {
      try mblcCheck(mblc_convert_cancel(opHandle), "mblc_convert_cancel")
    }.value
  }

  /// Starts a conversion AND tracks it at the bridge level (activeConvertOpHandle + progress +
  /// per-item states + status) so the Convert screen's progress survives tab switches. The
  /// completion task settles the terminal status + clears the handle. This is what the Run
  /// button calls; the raw startConvert above stays the low-level primitive.
  @discardableResult
  func startConvertTracked(profileHandle: Int32, asins: [String], quality: Int32,
                           multiPart: Bool, keepEncrypted: Bool) async throws -> Int32 {
    let handle = try await startConvert(profileHandle: profileHandle, asins: asins,
                                        quality: quality, multiPart: multiPart,
                                        keepEncrypted: keepEncrypted)
    activeConvertOpHandle = handle
    convertItemCount = asins.count
    convertProgressDone = 0
    convertProgressTotal = 0
    convertProgressPermille = 0
    convertItemStates = [:]
    convertStatusMessage = "Running ..."
    convertErrorMessage = nil
    Task { @MainActor in
      do {
        let status = try await waitForOperation(handle)
        if activeConvertOpHandle == handle {
          activeConvertOpHandle = 0
          convertStatusMessage = "Finished: \(MblcCallError.describeStatus(status))"
        }
      } catch {
        if activeConvertOpHandle == handle {
          activeConvertOpHandle = 0
          convertStatusMessage = nil
          convertErrorMessage = "Conversion failed — \(error)"
        }
      }
    }
    return handle
  }

  /// Aborts the active convert op (the Convert screen's Abort button). The cancellation settles
  /// via the completion task in startConvertTracked (terminal status MBLC_ERR_CANCELLED).
  func abortConvert() async {
    guard activeConvertOpHandle != 0 else { return }
    do {
      try await cancelConvert(opHandle: activeConvertOpHandle)
      convertStatusMessage = "Abort requested ..."
    } catch {
      convertErrorMessage = "Abort failed — \(error)"
    }
  }

  /// Polls an op's status: returns MBLC_RUNNING (-1000) while live, or the terminal
  /// status (MBLC_OK / MBLC_ERR_CANCELLED / MBLC_ERR_*). Unknown/stale handle (retention
  /// expired — 256 ops) = MBLC_ERR_NOT_FOUND.
  func operationStatus(_ opHandle: Int32) async throws -> Int32 {
    try await Task.detached {
      var status: Int32 = 0
      try mblcCheck(mblc_op_status(opHandle, &status), "mblc_op_status")
      return status
    }.value
  }

  /// Waits (by polling mblc_op_status) until the op reaches a terminal state; returns the
  /// terminal status. Callback-driven alternative: watch recentEvents for an
  /// operationCompleted snapshot with the matching opHandle.
  func waitForOperation(_ opHandle: Int32,
                        pollIntervalNanoseconds: UInt64 = 150_000_000) async throws -> Int32 {
    while true {
      let status = try await operationStatus(opHandle)
      if status != MBLC_RUNNING.rawValue { return status }
      try await Task.sleep(nanoseconds: pollIntervalNanoseconds)
    }
  }

  // MARK: - Smoke test (Task 13)

  /// The app data directory (plan Q3 as corrected in Task 3):
  /// ~/Library/Application Support/audiamus/MacBookLibConnect
  /// nonisolated (Task 14): pure path computation — FormSupport's cover-image lookup reads
  /// it from non-main-actor helper functions.
  nonisolated static var dataDirectory: String {
    FileManager.default.homeDirectoryForCurrentUser
      .appendingPathComponent("Library/Application Support/audiamus/MacBookLibConnect",
                              isDirectory: true)
      .path
  }

  /// The Task 13 interop smoke test: initialize the core with the app data dir (log level
  /// 1), then fetch the version string. Returns (and publishes) a display string for the
  /// UI. Exercises mblc_init + mblc_version + the string-ownership path end to end.
  func runSmokeTest() async -> String {
    do {
      try FileManager.default.createDirectory(atPath: Self.dataDirectory,
                                              withIntermediateDirectories: true)
      try await initialize(dataDir: Self.dataDirectory, logLevel: 1)
      let version = try await version()
      coreVersion = version
      smokeResult = "OK — core \(version) initialized (dataDir: \(Self.dataDirectory))"
    } catch {
      smokeResult = "FAILED — \(error)"
    }
    return smokeResult ?? "FAILED — unknown"
  }

  // MARK: - Task 14 bootstrap / screen smoke (Swift-side additions; no Core change)

  /// Progress text for the wait-form-equivalent startup overlay + sidebar footer
  /// (original WaitForm labels: MsgInitDB / MsgInitLib).
  @Published private(set) var startupStatus: String?

  /// App-startup bootstrap (mirrors the original MainForm OnShown → init() sequence):
  /// mblc_init (settings load + DB schema startup + AudibleClient construction happen
  /// inside the core), mblc_version, event-callback registration, then profile selection.
  ///
  /// DOCUMENTED DEVIATION: the original restores the PERSISTED profile selection
  /// (ConfigFromFileAsync(UserSettings.DownloadSettings.Profile)). The facade does not expose
  /// DownloadSettings.Profile as (configId, region) and mblc_init does not auto-select
  /// (profiles_list's `current` flag is runtime-only), so we restore the LAST-USED profile the
  /// app selected — remembered in UserDefaults by selectProfile (see "Last-used profile
  /// persistence") — falling back to the first registered profile on a fresh install or when
  /// the remembered one was removed. This mirrors the original's restore-last-selection on the
  /// exposed surface. Explicitly selecting on the Profiles screen still persists the choice in
  /// the core too (mblc_profile_select writes DownloadSettings.Profile).
  ///
  /// Then mirrors MainForm.initLibraryAsync: with AUTO_UPDATE_LIBRARY on (the core's
  /// default), kick a background library sync (GetLibraryAsync(false) + cover images —
  /// mblc_library_sync) once a profile handle exists. Error-tolerant by design: with no
  /// Audible credentials the op completes with an error status, which is SURFACED in
  /// startupStatus, never thrown into the UI.
  @discardableResult
  func bootstrap() async -> String {
    do {
      try FileManager.default.createDirectory(atPath: Self.dataDirectory,
                                              withIntermediateDirectories: true)
      try await initialize(dataDir: Self.dataDirectory, logLevel: 1)
      let version = try await version()
      coreVersion = version
      startReceivingEvents()

      var line = "core \(version) initialized"
      // Profile listing is best-effort here: a genuine read failure (config present but
      // unreadable -> MBLC_ERR_OPERATION) must NOT mark initialization failed; a fresh install
      // (no Configuration.json) now returns an empty list (MBLC_OK) and renders as "no profiles".
      // The Profiles screen surfaces its own error banner for a genuine failure.
      do {
        let profiles = try await profiles()
        if currentProfileHandle == 0, !profiles.isEmpty {
          // Auto-select the LAST-USED profile (remembered across launches via UserDefaults);
          // fall back to the first registered profile when nothing was remembered or the
          // remembered one no longer exists (e.g. it was removed). selectProfile re-records the
          // choice, so a first-run "auto-select first" becomes the restored profile next launch.
          let last = rememberedLastProfile()
          let target: MblcProfile
          if let last,
             let match = profiles.first(where: {
               Int32($0.id) == last.configId && $0.region == last.region
             }) {
            target = match
          } else {
            target = profiles[0]
          }
          _ = try await selectProfile(configId: Int32(clamping: target.id), region: target.region)
          line += "; profile \"\(target.accountName ?? "?")\" (\(RegionCatalog.shortName(target.region))) auto-selected"
        } else {
          line += profiles.isEmpty
            ? "; no profiles registered"
            : "; profile handle \(currentProfileHandle) active"
        }
      } catch {
        // Surface WHICH call failed (profiles_list vs profile_select) + the core's
        // mblc_last_error detail. The bare status code can't distinguish "config unreadable"
        // (OPERATION from a null profile list) from "select threw X" — an unclassified
        // exception (e.g. a token-refresh failure, or a null Profile NRE) also classifies to
        // MBLC_ERR_OPERATION, and the two need different fixes.
        line += "; profile auto-select failed — \(error)"
      }
      startupStatus = line

      Task { @MainActor in
        do {
          let autoUpdate = try await getSettingInt(MBLC_SETTING_AUTO_UPDATE_LIBRARY)
          guard autoUpdate != 0, currentProfileHandle != 0 else { return }
          startupStatus = "Initializing library ..."
          let handle = try await startLibrarySync(profileHandle: currentProfileHandle,
                                                  resync: false)
          let status = try await waitForOperation(handle)
          startupStatus = "Library sync finished: \(MblcCallError.describeStatus(status))"
        } catch {
          startupStatus = "Library sync failed — \(error)"
        }
      }
      return line
    } catch {
      startupStatus = "initialization failed — \(error)"
      return startupStatus ?? "initialization failed"
    }
  }

  /// Headless empty-state exercise of the four Task 14 screens' data paths — the
  /// MBLC_SMOKE=1 launch hook (MacBookLibConnectApp) prints one line per screen. Every
  /// core call's ERROR path is part of what is verified (no credentials => empty core),
  /// so nothing throws: each line states what the screen renders for that outcome.
  func runScreenSmokeTest() async -> [String] {
    var lines: [String] = []
    if !isInitialized {
      _ = await bootstrap()
    }

    // (a) Profiles screen — profiles() + login gates.
    do {
      let profiles = try await profiles()
      if profiles.isEmpty {
        lines.append("profiles screen: empty — placeholder + login form (region picker, Sign in, paste-URL Complete)")
      } else {
        let names = profiles.map {
          "\($0.accountName ?? "?")/\(RegionCatalog.shortName($0.region))\($0.isCurrent ? "*" : "")"
        }.joined(separator: ", ")
        lines.append("profiles screen: \(profiles.count) profile(s) — \(names)")
      }
    } catch {
      lines.append("profiles screen: profiles() failed (\(error)) — error banner, no crash")
    }

    // (b) Library screen — booksCount with the active (or absent) profile handle.
    do {
      let count = try await booksCount(profileHandle: currentProfileHandle)
      lines.append(count == 0
        ? "library screen: 0 books — empty-table placeholder + Resync button"
        : "library screen: \(count) book(s) — table rows with EConversionState icons")
    } catch {
      lines.append("library screen: booksCount -> \(error) — placeholder + hint, no crash "
        + "(expected with no profile handle / stale handle)")
    }

    // (c) Settings screen — every key the screen binds to.
    do {
      let intKeys: [(MblcSettingsKey, String)] = [
        (MBLC_SETTING_AUTO_REFRESH, "autoRefresh"),
        (MBLC_SETTING_AUTO_UPDATE_LIBRARY, "autoUpdateLibrary"),
        (MBLC_SETTING_AUTO_OPEN_DOWNLOAD_DIALOG, "autoOpenDownload"),
        (MBLC_SETTING_MULTI_PART_DOWNLOAD, "multiPart"),
        (MBLC_SETTING_KEEP_ENCRYPTED_FILES, "keepEncrypted"),
        (MBLC_SETTING_INCLUDE_ADULT_PRODUCTS, "adult"),
        (MBLC_SETTING_HIDE_UNAVAILABLE_PRODUCTS, "hideUnavailable"),
        (MBLC_SETTING_INITIAL_SORTING, "initialSorting"),
        (MBLC_SETTING_DOWNLOAD_QUALITY, "quality"),
        (MBLC_SETTING_EXPORT_TO_AAX, "exportToAax"),
      ]
      var values: [String] = []
      for (key, name) in intKeys {
        values.append("\(name)=\(try await getSettingInt(key))")
      }
      let downloadDir = try await getSettingString(MBLC_SETTING_DOWNLOAD_DIR)
      let exportDir = try await getSettingString(MBLC_SETTING_EXPORT_DIR)
      lines.append("settings screen: loaded \(intKeys.count) int + 2 string keys "
        + "(downloadDir=\(downloadDir ?? "not set"), exportDir=\(exportDir ?? "not set")); "
        + values.joined(separator: " "))
    } catch {
      lines.append("settings screen: settings read failed (\(error)) — placeholder, no crash")
    }

    // (d) Convert screen — the Run gate inputs + idle op state.
    do {
      let downloadDir = try await getSettingString(MBLC_SETTING_DOWNLOAD_DIR)
      let exportToAax = try await getSettingInt(MBLC_SETTING_EXPORT_TO_AAX)
      lines.append("convert screen: idle — Run gated on selection + profile handle "
        + "(\(currentProfileHandle)) + downloadDir (\(downloadDir ?? "not set")) "
        + "+ exportToAax=\(exportToAax); no op handle active")
    } catch {
      lines.append("convert screen: gate read failed (\(error)) — disabled Run, no crash")
    }

    return lines
  }
}