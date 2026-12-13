// LibraryView.swift — plan.md Task 14 (2026-12-13): the library screen.
//
// MIRRORS (read-only reference repo):
// - Connect.ui.lib.core/BookLibForm.cs + BookLibDGVControl.cs — the book grid (state icon
//   column 0 with the resx state tooltip, title/author/narrator/duration columns), the
//   "Resync" button with its confirmation dialogs (MsgFullResync when AutoUpdateLibrary is
//   on; MsgFullResyncOrElse Yes/No/Cancel otherwise -> GetLibraryAsync(resync) +
//   DownloadCoverImagesAsync, which the facade bundles into mblc_library_sync), the
//   selection-driven detail pane (property grid + cover pictureBox + summary box here),
//   the IncludeAdultProducts / HideUnavailableProducts filters and the InitialSorting
//   ordering (resetDataSource), and the live conversion-state updates
//   (UpdateConversionStateFromOther).
// - Connect.ui.lib.core/DataSourceBase.cs — the state icon dictionary (via
//   ConversionStateIcon.swift) and the "{n} MB" / "HH:MM:SS" formats (via FormSupport).
//
// DOCUMENTED DEVIATIONS:
// - The original grid's Year / Series / Adult / Genre / Parts columns and the detail pane's
//   PublisherSummary are NOT in the facade's MblcBookDesc (asin/title/author/narrator/
//   state/size/runtime/partNumber/isComponent/deleted only) — omitted here; adding them
//   would be a Core (mblc.h) change, out of Task 14's scope.
// - IncludeAdultProducts cannot filter (no adult flag on MblcBookDesc); HideUnavailableProducts
//   filters on the applicable state != unknown, as the original does.
// - The original holds the whole Book graph in memory; the facade is per-item
//   (books_count + book_at + book_components), so loading is N(+M) async calls and the
//   component parts are fetched only when MultiPartDownload is on (needed for the
//   applicable/min state + the MultiState plus badge).
// - The date-based InitialSorting orderings fall back to title order (no purchase dates on
//   the descriptor).
// - The original's two-window download-selection dance (BookLibForm "Add selected" feeding
//   ConvertDGVControl) lives in the Convert screen's selection list here.

import SwiftUI
import MBLC

// MARK: - Shared library row model (BookDataSource / BookDataSourceBase mirror)

/// One library row plus its component parts and the derived display state.
/// `state` is BookDataSourceBase.getState() (min component state under MultiPartDownload,
/// else the book conversion state); `multiState` is BookDataSourceBase.MultiState (more
/// than one distinct component state -> the amber plus badge).
struct LibraryRow: Identifiable, Hashable {
  var book: MblcBook
  var components: [MblcBook]
  var state: Int32
  var multiState: Bool

  var id: Int32 { book.dbId }
}

/// Loads the synced library through the facade: books_count + book_at per index, plus
/// book_components per book when multiPart is on (the applicable-state inputs).
/// @MainActor because it touches `CoreBridge.shared` (a @MainActor static) — same pattern
/// as FormSupport.chooseDirectory; the bridge's blocking exports still run in Task.detached,
/// so the UI thread is never blocked.
@MainActor
func loadLibraryRows(profileHandle: Int32, multiPart: Bool) async throws -> [LibraryRow] {
  let bridge = CoreBridge.shared
  let count = try await bridge.booksCount(profileHandle: profileHandle)
  var rows: [LibraryRow] = []
  rows.reserveCapacity(Int(count))
  for index in 0..<count {
    let book = try await bridge.book(at: index, profileHandle: profileHandle)
    let components: [MblcBook] = multiPart
      ? ((try? await bridge.bookComponents(bookIndex: index, profileHandle: profileHandle))
        ?? [])
      : []
    rows.append(LibraryRow(book: book, components: components,
                           state: applicableState(book: book, components: components,
                                                  multiPart: multiPart),
                           multiState: multiComponentState(components: components,
                                                           multiPart: multiPart)))
  }
  return rows
}

func applicableState(book: MblcBook, components: [MblcBook], multiPart: Bool) -> Int32 {
  if multiPart, !components.isEmpty {
    return components.map { $0.state }.min() ?? book.state
  }
  return book.state
}

func multiComponentState(components: [MblcBook], multiPart: Bool) -> Bool {
  guard multiPart, !components.isEmpty else { return false }
  return Set(components.map { $0.state }).count > 1
}

// MARK: - Screen

struct LibraryView: View {
  @ObservedObject private var bridge = CoreBridge.shared

  @State private var rows: [LibraryRow] = []
  @State private var selectedRowIDs = Set<Int32>()
  @State private var loadNote: String?
  @State private var errorMessage: String?
  @State private var resyncPrompt = false
  @State private var rescanPrompt = false
  @State private var rescanning = false
  @State private var coverImage: NSImage?

  // Settings snapshot (resetDataSource inputs; refreshed on appear / profile change /
  // after syncs — the original reacts to ChangedSettings events).
  @State private var multiPart = false
  @State private var hideUnavailable = false
  @State private var autoUpdateLibrary = true
  @State private var initialSorting: Int32 = 0

  // Live sync state — bridged from CoreBridge so a sync in flight SURVIVES sidebar tab switches
  // (view-local @State would be destroyed when the user switches away and back). The bridge owns
  // activeSyncOpHandle + syncStatusMessage; these read-only aliases keep the body reading as before.
  private var syncing: Bool { bridge.activeSyncOpHandle != 0 }
  private var statusMessage: String? { bridge.syncStatusMessage }

  var body: some View {
    HSplitView {
      gridPane
        .frame(minWidth: 420)
      detailPane
        .frame(minWidth: 280, maxWidth: 380)
    }
    .frame(maxWidth: .infinity, maxHeight: .infinity)
    .padding(16)
    .onAppear {
      Task { @MainActor in
        await loadSettingsSnapshot()
        await reload()
      }
    }
    .onChange(of: bridge.currentProfileHandle) { _, _ in
      Task { @MainActor in await reload() }
    }
    .onChange(of: bridge.activeSyncOpHandle) { oldValue, newValue in
      // A tracked library sync just finished (its handle cleared) — refresh the settings snapshot
      // + rows so the grid reflects whatever the sync added/removed.
      if oldValue != 0, newValue == 0 {
        Task { @MainActor in
          await loadSettingsSnapshot()
          await reload()
        }
      }
    }
    .onChange(of: bridge.recentEvents.count) { _, _ in
      applyStateEvents()
    }
    .onChange(of: selectedRowIDs) { _, _ in
      loadCover()
    }
    .confirmationDialog("Resync", isPresented: $resyncPrompt) {
      // AutoUpdateLibrary on  -> MsgFullResync (full resync / cancel); otherwise
      // MsgFullResyncOrElse (Yes = full, No = add new only, Cancel = do nothing).
      Button("Full resync") { Task { @MainActor in await startSync(resync: true) } }
      if !autoUpdateLibrary {
        Button("Add new books only") { Task { @MainActor in await startSync(resync: false) } }
      }
      Button("Cancel", role: .cancel) {}
    } message: {
      Text(autoUpdateLibrary
        ? "Full library resynchronization, add and remove books."
        : "Full library resynchronization:\n\n"
          + "[ Yes ] : Full library resynchronization, add and remove books\n"
          + "[ No ] : Only add new books since last purchase\n"
          + "[ Cancel ] : Do nothing") // MsgFullResyncOrElse
    }
    .confirmationDialog("Reset file state", isPresented: $rescanPrompt) {
      // Round-5 addition (no original counterpart): reconcile the library's download states
      // with the files actually on disk — deleting files behind the app's back otherwise
      // leaves the grid claiming downloads that no longer exist.
      Button("Reset states", role: .destructive) { Task { @MainActor in await resetFileState() } }
      Button("Cancel", role: .cancel) {}
    } message: {
      Text("Checks the download files on disk for every book. Books whose files were deleted "
        + "are marked as not downloaded again — the next convert re-downloads them.")
    }
  }

  // MARK: - Grid (BookLibDGVControl mirror)

  private var gridPane: some View {
    VStack(alignment: .leading, spacing: 10) {
      HStack {
        Text("Library")
          .font(.largeTitle.bold())
        if let profile = currentProfileDescription {
          Text(profile)
            .font(.callout)
            .foregroundStyle(.secondary)
        }
        Spacer()
        Button("Reset file state") { rescanPrompt = true }
          .disabled(syncing || rescanning || bridge.currentProfileHandle == 0)
        Button("Resync") { resyncPrompt = true }
          .disabled(syncing || rescanning || bridge.currentProfileHandle == 0)
        if syncing {
          ProgressView().controlSize(.small)
          Text(statusMessage ?? "Syncing ...")
            .font(.callout)
            .foregroundStyle(.secondary)
        } else if let status = statusMessage {
          Text(status)
            .font(.callout)
            .foregroundStyle(.secondary)
        }
      }

      if let error = errorMessage {
        Text(error)
          .font(.callout)
          .foregroundStyle(.red)
          .textSelection(.enabled)
      }

      if visibleRows.isEmpty {
        VStack(alignment: .leading, spacing: 6) {
          Label(emptyStateTitle, systemImage: "books.vertical")
            .font(.title3)
          Text(emptyStateDetail)
            .font(.callout)
            .foregroundStyle(.secondary)
          if bridge.currentProfileHandle == 0 {
            Text("Open the Profiles screen to sign in or select a profile.")
              .font(.callout)
              .foregroundStyle(.tertiary)
          }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .center)
      } else {
        Table(visibleRows, selection: $selectedRowIDs) {
          TableColumn("State") { row in
            StateIconView(state: row.state, multiState: row.multiState)
          }
          .width(48)
          TableColumn("Title") { row in
            Text(row.book.title ?? "—").lineLimit(1)
          }
          TableColumn("Author") { row in
            Text(row.book.author ?? "—").lineLimit(1)
          }
          TableColumn("Narrator") { row in
            Text(row.book.narrator ?? "—").lineLimit(1)
          }
          TableColumn("Duration") { row in
            Text(formatDurationHMS(row.book.runtimeSeconds) ?? "—")
          }
          .width(90)
        }
        if let note = loadNote {
          Text(note)
            .font(.callout)
            .foregroundStyle(.secondary)
        }
      }
    }
  }

  private var currentProfileDescription: String? {
    guard bridge.currentProfileHandle != 0 else { return nil }
    // The descriptor list carries the account/region of the selected profile.
    return "profile handle \(bridge.currentProfileHandle)"
  }

  // MARK: - Detail pane (BookLibForm property grid + pictureBox mirror)

  private var detailPane: some View {
    VStack(alignment: .leading, spacing: 10) {
      if let row = selectedRow {
        if let cover = coverImage {
          Image(nsImage: cover)
            .resizable()
            .aspectRatio(contentMode: .fit)
            .frame(maxHeight: 260)
            .clipShape(RoundedRectangle(cornerRadius: 8))
        } else {
          // Original: pictureBox1.Image = null when the cover file is absent.
          RoundedRectangle(cornerRadius: 8)
            .fill(.quaternary)
            .frame(height: 180)
            .overlay {
              VStack(spacing: 6) {
                Image(systemName: "photo")
                  .font(.title)
                Text("no cover image")
                  .font(.caption)
              }
              .foregroundStyle(.secondary)
            }
        }

        GroupBox {
          VStack(alignment: .leading, spacing: 6) {
            Text(row.book.title ?? "—").font(.headline)
            detailLine("Author", row.book.author)
            detailLine("Narrator", row.book.narrator)
            HStack {
              Text("State").foregroundStyle(.secondary)
              StateIconView(state: row.state, multiState: row.multiState)
              Text(ConversionStateCatalog.info(for: row.state).label)
            }
            detailLine("Duration", formatDurationHMS(row.book.runtimeSeconds))
            detailLine("Size", formatSizeMB(row.book.sizeBytes))
            detailLine("ASIN", row.book.asin)
            if !row.components.isEmpty {
              detailLine("Parts", "\(row.components.count)")
            }
          }
          .frame(maxWidth: .infinity, alignment: .leading)
          .padding(6)
        }
      } else {
        Text("Select a book to see its details.")
          .font(.callout)
          .foregroundStyle(.tertiary)
          .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .center)
      }
      Spacer(minLength: 0)
    }
  }

  private func detailLine(_ label: String, _ value: String?) -> some View {
    HStack(alignment: .top) {
      Text(label).foregroundStyle(.secondary)
      Text(value ?? "—")
        .textSelection(.enabled)
      Spacer(minLength: 0)
    }
  }

  private var selectedRow: LibraryRow? {
    guard selectedRowIDs.count == 1 else { return nil }
    return rows.first { selectedRowIDs.contains($0.id) }
  }

  // MARK: - Filtering / sorting (resetDataSource mirror)

  private var visibleRows: [LibraryRow] {
    var filtered = rows
    // BookLibDGVControl.resetDataSource: HideUnavailableProducts drops rows whose
    // applicable state is `unknown`. IncludeAdultProducts is not filterable here (no adult
    // flag on MblcBookDesc — documented deviation).
    if hideUnavailable {
      filtered = filtered.filter { $0.state != 0 }
    }
    // InitialSorting ordering (date-based orders fall back to title order — documented).
    switch initialSorting {
    case 1:
      return filtered.sorted { ($0.book.title ?? "") < ($1.book.title ?? "") }
    case 2, 3:
      return filtered.sorted {
        ($0.book.author ?? "", $0.book.title ?? "") < ($1.book.author ?? "", $1.book.title ?? "")
      }
    case 4:
      return filtered.sorted {
        ($0.book.title ?? "", $0.book.author ?? "") < ($1.book.title ?? "", $1.book.author ?? "")
      }
    default: // state_date (and any unknown ordinal) -> state order, then title
      return filtered.sorted {
        ($0.state, $0.book.title ?? "") < ($1.state, $1.book.title ?? "")
      }
    }
  }

  private var emptyStateTitle: String {
    if !bridge.isInitialized { return "Core not initialized" }
    if bridge.currentProfileHandle == 0 { return "No profile selected" }
    return "Library is empty"
  }

  private var emptyStateDetail: String {
    if !bridge.isInitialized {
      return "The core is initializing — this screen fills in once mblc_init succeeds."
    }
    if bridge.currentProfileHandle == 0 {
      return "No Audible profile is selected, so there is nothing to show."
    }
    if let note = loadNote { return note }
    return "No books synced yet — use Resync to fetch the library."
  }

  // MARK: - Actions

  private func loadSettingsSnapshot() async {
    do {
      multiPart = try await bridge.getSettingInt(MBLC_SETTING_MULTI_PART_DOWNLOAD) != 0
      hideUnavailable = try await bridge.getSettingInt(
        MBLC_SETTING_HIDE_UNAVAILABLE_PRODUCTS) != 0
      autoUpdateLibrary = try await bridge.getSettingInt(MBLC_SETTING_AUTO_UPDATE_LIBRARY) != 0
      initialSorting = try await bridge.getSettingInt(MBLC_SETTING_INITIAL_SORTING)
      errorMessage = nil
    } catch {
      // Keep defaults; the screen still renders.
      loadNote = nil
    }
  }

  private func reload() async {
    guard bridge.isInitialized else { return }
    guard bridge.currentProfileHandle != 0 else {
      rows = []
      loadNote = nil
      return
    }
    do {
      rows = try await loadLibraryRows(profileHandle: bridge.currentProfileHandle,
                                       multiPart: multiPart)
      loadNote = nil
      errorMessage = nil
    } catch let error as MblcCallError where error.status == MBLC_ERR_NOT_FOUND.rawValue {
      rows = []
      loadNote = "No library loaded yet (\(MblcCallError.describeStatus(error.status)))."
    } catch {
      errorMessage = "Could not load library — \(error)"
    }
  }

  // Round-5 addition (no original counterpart): reconcile download states with the files on
  // disk (mblc_state_rescan), then reload so the grid reflects the reset. loadNote is set
  // AFTER reload() because a successful reload clears it.
  private func resetFileState() async {
    guard bridge.currentProfileHandle != 0 else {
      errorMessage = "No profile selected — open the Profiles screen first."
      return
    }
    rescanning = true
    defer { rescanning = false }
    do {
      let resets = try await bridge.rescanFileStates(profileHandle: bridge.currentProfileHandle)
      await reload()
      loadNote = resets > 0
        ? "Reset \(resets) conversion state\(resets == 1 ? "" : "s") to match the files on disk."
        : "All download states match the files on disk — nothing to reset."
      errorMessage = nil
    } catch {
      errorMessage = "File-state reset failed — \(error)"
    }
  }

  private func startSync(resync: Bool) async {
    guard bridge.currentProfileHandle != 0 else {
      errorMessage = "No profile selected — open the Profiles screen first."
      return
    }
    // The bridge tracks the sync (activeSyncOpHandle + syncStatusMessage) so progress survives tab
    // switches; its completion task settles the terminal status. The screen reloads when the op
    // handle clears (the onChange below). The original sets the AppStarting cursor for
    // GetLibraryAsync + DownloadCoverImagesAsync; the facade bundles both into mblc_library_sync.
    do {
      try await bridge.startSyncTracked(profileHandle: bridge.currentProfileHandle, resync: resync)
    } catch {
      errorMessage = "Library sync failed — \(error)"
    }
  }

  /// BookLibDGVControl.UpdateConversionStateFromOther mirror: apply live stateChanged
  /// events (itemId = conversion DB Id) to the loaded rows.
  private func applyStateEvents() {
    guard !rows.isEmpty else { return }
    for event in bridge.recentEvents where event.kind == EventKind.stateChanged {
      guard event.itemId != 0,
            let index = rows.firstIndex(where: { $0.book.conversionId == event.itemId })
      else { continue }
      rows[index].state = event.state
    }
  }

  private func loadCover() {
    coverImage = nil
    guard let row = selectedRow, let url = coverImageURL(for: row.book.asin) else { return }
    coverImage = NSImage(contentsOf: url)
  }
}

#Preview {
  LibraryView()
}