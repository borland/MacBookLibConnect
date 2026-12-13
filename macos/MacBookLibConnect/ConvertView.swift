// ConvertView.swift — plan.md Task 14 (2026-12-13): the convert (download/decrypt/export)
// screen.
//
// MIRRORS (read-only reference repo):
// - Connect.ui.lib.core/MainForm.cs convert area + Connect.ui.lib.core/ConvertDGVControl.cs
//   — the selection list, the Run button gate
//   (`selection.Any() && Directory.Exists(downloadDir) && (!exportToAax || Directory.Exists(exportDir))`
//   — btnConvert's Enabled binding), Abort -> CancellationTokenSource.Cancel, the
//   ProgressProcessor-driven progress display (aggregate progress + per-state item rows),
//   and the option pickers defaulting from the persisted settings (DownloadQuality,
//   MultiPartDownload, KeepEncryptedFiles — the original reads them from the config on
//   start; the ConvertView re-reads them on Run).
// - The op lifecycle runs through the facade: mblc_convert_start -> op handle, events
//   (progress / stateChanged / operationCompleted, filtered by opHandle) drive the UI,
//   mblc_convert_cancel aborts, and operationCompleted reports the terminal status.
//
// DOCUMENTED DEVIATIONS:
// - The original showed THREE stage progress bars (download / decrypt / convert, per
//   ProgressProcessor stages) plus a per-item grid with row-level progress. The facade
//   exposes ONE aggregate progress counter (progressTotal/Done/Permille) per op — so this
//   screen shows a single aggregate bar + item count; the per-item STATE icons are driven
//   by stateChanged events (message = ASIN), which is the closest equivalent on the
//   exposed surface.
// - Per-item row selection here replaces the original's two-window flow (BookLibForm
//   selection -> "Add selected" -> ConvertDGVControl list); same semantics, one screen.

import SwiftUI
import MBLC

struct ConvertView: View {
  @ObservedObject private var bridge = CoreBridge.shared

  @State private var rows: [LibraryRow] = []
  @State private var selectedRowIDs = Set<Int32>()

  // Options (defaults re-read from the persisted settings on appear / Run — original
  // ConvertDGVControl read them from the config).
  @State private var quality: Int32 = 0
  @State private var multiPart = false
  @State private var keepEncrypted = false

  // View-level error (settings-load / library-load / validation / start failures). Op errors
  // (conversion failed / abort failed) live on the bridge as convertErrorMessage — see below.
  @State private var errorMessage: String?

  // Settings snapshot for the Run gate.
  @State private var downloadDir: String?
  @State private var exportDir: String?
  @State private var exportToAax = false

  // MARK: live op state — bridged from CoreBridge so it SURVIVES sidebar tab switches.
  //
  // The sidebar's `switch selection` recreates this view on every tab switch, so op progress held
  // in view-local @State was destroyed when the user switched away mid-download and back (the
  // conversion keeps running in the core, but the screen reset to "Idle"). The bridge owns the op
  // state now (updated live from the event stream); these read-only aliases keep the body reading
  // as before. run()/abort() drive the bridge's tracked start/cancel.
  private var activeOpHandle: Int32 { bridge.activeConvertOpHandle }
  private var progressDone: Int32 { bridge.convertProgressDone }
  private var progressTotal: Int32 { bridge.convertProgressTotal }
  private var progressPermille: Int32 { bridge.convertProgressPermille }
  private var itemStates: [String: Int32] { bridge.convertItemStates }
  private var statusMessage: String? { bridge.convertStatusMessage }

  var body: some View {
    VStack(alignment: .leading, spacing: 12) {
      HStack {
        Text("Convert").font(.largeTitle.bold())
        Spacer()
        Button("Reload library") { Task { @MainActor in await reload() } }
          .disabled(activeOpHandle != 0)
      }

      if let error = errorMessage {
        Text(error)
          .font(.callout)
          .foregroundStyle(.red)
          .textSelection(.enabled)
      }
      // Op errors (conversion failed / abort failed) are owned by the bridge so they survive tab
      // switches too — surfaced here alongside view-level errors.
      if let opError = bridge.convertErrorMessage {
        Text(opError)
          .font(.callout)
          .foregroundStyle(.red)
          .textSelection(.enabled)
      }

      selectionTable
        .frame(minHeight: 240)

      optionsAndRun
      progressPane

      // Bounded, scrollable diagnostic pane. The body VStack does not scroll, so an unbounded
      // event list here would push the table / Run button out of view when expanded ("takes up the
      // entire screen"). A fixed height + internal ScrollView keeps it a small, inspectable log.
      DisclosureGroup("Core events (last \(min(bridge.recentEvents.count, 20)))") {
        if bridge.recentEvents.isEmpty {
          Text("No events yet.").foregroundStyle(.tertiary)
        } else {
          ScrollView {
            VStack(alignment: .leading, spacing: 2) {
              ForEach(bridge.recentEvents.suffix(20).reversed()) { event in
                Text(event.summary)
                  .font(.system(.caption, design: .monospaced))
                  .foregroundStyle(.secondary)
              }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
          }
          .frame(height: 140)
          .padding(.top, 4)
        }
      }
      Spacer(minLength: 0)
    }
    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
    .padding(16)
    .onAppear { Task { @MainActor in await loadOptions(); await reload() } }
    .onChange(of: bridge.currentProfileHandle) { _, _ in
      Task { @MainActor in await reload() }
    }
    // No recentEvents.count -> applyEvents trigger needed: the bridge folds op events into its
    // @Published state live (applyOpEvent), and this view re-renders off @ObservedObject bridge.
  }

  // MARK: - Selection table (ConvertDGVControl mirror)

  private var selectionTable: some View {
    GroupBox("Books (select rows to convert)") {
      if rows.isEmpty {
        VStack(alignment: .leading, spacing: 6) {
          Text(emptyTitle).font(.title3)
          Text(emptyDetail).font(.callout).foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .center)
      } else {
        Table(rows, selection: $selectedRowIDs) {
          TableColumn("State") { row in
            if let asin = row.book.asin, let live = itemStates[asin] {
              StateIconView(state: live, multiState: row.multiState)
            } else {
              StateIconView(state: row.state, multiState: row.multiState)
            }
          }
          .width(48)
          TableColumn("Title") { row in Text(row.book.title ?? "—").lineLimit(1) }
          TableColumn("Author") { row in Text(row.book.author ?? "—").lineLimit(1) }
          TableColumn("Narrator") { row in Text(row.book.narrator ?? "—").lineLimit(1) }
          TableColumn("Duration") { row in
            Text(formatDurationHMS(row.book.runtimeSeconds) ?? "—")
          }
            .width(90)
        }
      }
    }
  }

  private var emptyTitle: String {
    if !bridge.isInitialized { return "Core not initialized" }
    if bridge.currentProfileHandle == 0 { return "No profile selected" }
    return "Library is empty"
  }

  private var emptyDetail: String {
    if !bridge.isInitialized {
      return "Nothing to convert until the core initializes."
    }
    if bridge.currentProfileHandle == 0 {
      return "Open the Profiles screen to sign in or select a profile."
    }
    return "Use the Library screen's Resync button to fetch books first."
  }

  // MARK: - Options + Run/Abort (MainForm convert controls mirror)

  private var optionsAndRun: some View {
    GroupBox("Conversion options") {
      VStack(alignment: .leading, spacing: 10) {
        HStack(spacing: 18) {
          Picker("Audio download quality", selection: $quality) {
            ForEach(Array(QualityCatalog.displayNames.enumerated()), id: \.offset) { ordinal, name in
              Text(name).tag(Int32(ordinal))
            }
          }
          .frame(width: 200)
          .disabled(activeOpHandle != 0)

          Toggle("Multi-part download", isOn: $multiPart)
            .disabled(activeOpHandle != 0)
          Toggle("Keep encrypted files", isOn: $keepEncrypted)
            .disabled(activeOpHandle != 0)
          Spacer()
        }

        HStack(spacing: 12) {
          Button {
            Task { @MainActor in await run() }
          } label: {
            Label("Run", systemImage: "play.fill")
          }
          .disabled(!runGateOpen)

          Button("Abort") {
            Task { @MainActor in await abort() }
          }
          .disabled(activeOpHandle == 0)

          if let status = statusMessage {
            Text(status)
              .font(.callout)
              .foregroundStyle(.secondary)
          }
          Spacer()
        }

        if !runGateOpen && bridge.isInitialized && bridge.currentProfileHandle != 0 {
          Text(runGateHint)
            .font(.caption)
            .foregroundStyle(.orange)
        }
      }
      .frame(maxWidth: .infinity, alignment: .leading)
      .padding(6)
    }
  }

  /// btnConvert's Enabled binding: selection.Any() && Directory.Exists(downloadDir) &&
  /// (!exportToAax || Directory.Exists(exportDir)) — plus the profile handle (the facade
  /// needs one to start an op; the original always had one by this point).
  private var runGateOpen: Bool {
    guard activeOpHandle == 0,
          !selectedRowIDs.isEmpty,
          bridge.currentProfileHandle != 0,
          let dir = downloadDir,
          FileManager.default.fileExists(atPath: dir)
    else { return false }
    if exportToAax {
      guard let export = exportDir,
            FileManager.default.fileExists(atPath: export)
      else { return false }
    }
    return true
  }

  private var runGateHint: String {
    if selectedRowIDs.isEmpty {
      return "Select at least one book above to enable Run."
    }
    if downloadDir == nil || !FileManager.default.fileExists(atPath: downloadDir ?? "") {
      return "Download folder is not set (or missing) — configure it on the Settings screen."
    }
    if exportToAax && (exportDir == nil || !FileManager.default.fileExists(atPath: exportDir ?? "")) {
      return "Export folder is not set (or missing) — required for Export as .aax (Settings screen)."
    }
    return ""
  }

  // MARK: - Progress (ProgressProcessor mirror, aggregate)

  private var progressPane: some View {
    GroupBox("Progress") {
      if activeOpHandle != 0 {
        VStack(alignment: .leading, spacing: 6) {
          ProgressView(value: min(Double(progressPermille), 1000) / 1000.0) {
            // convertItemCount is captured at Run time (bridge) — NOT selectedRowIDs.count, which
            // is view-local selection lost on tab switches (would read "0 items" mid-run).
            // progressPermille is BATCH work progress (download + decrypt + convert steps summed
            // against the estimated total) — monotonic, moves while any item is in flight.
            // Per-item position is the "items started" line below.
            Text("Converting \(bridge.convertItemCount) item(s) — \(progressPermille / 10).% of total work")
          }
          Text("op handle \(activeOpHandle): \(progressDone)/\(progressTotal) items started")
            .font(.caption)
            .foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(6)
      } else {
        Text("Idle — no conversion running.")
          .foregroundStyle(.tertiary)
          .frame(maxWidth: .infinity, alignment: .leading)
          .padding(6)
      }
    }
  }

  // MARK: - Actions

  private func loadOptions() async {
    do {
      quality = try await bridge.getSettingInt(MBLC_SETTING_DOWNLOAD_QUALITY)
      multiPart = try await bridge.getSettingInt(MBLC_SETTING_MULTI_PART_DOWNLOAD) != 0
      keepEncrypted = try await bridge.getSettingInt(MBLC_SETTING_KEEP_ENCRYPTED_FILES) != 0
      exportToAax = try await bridge.getSettingInt(MBLC_SETTING_EXPORT_TO_AAX) == 1
      downloadDir = try await bridge.getSettingString(MBLC_SETTING_DOWNLOAD_DIR)
      exportDir = try await bridge.getSettingString(MBLC_SETTING_EXPORT_DIR)
      errorMessage = nil
    } catch {
      errorMessage = "Could not read settings — \(error)"
    }
  }

  private func reload() async {
    guard bridge.isInitialized else { return }
    guard bridge.currentProfileHandle != 0 else {
      rows = []
      return
    }
    do {
      rows = try await loadLibraryRows(profileHandle: bridge.currentProfileHandle,
                                       multiPart: multiPart)
      errorMessage = nil
    } catch let error as MblcCallError where error.status == MBLC_ERR_NOT_FOUND.rawValue {
      rows = []
    } catch {
      errorMessage = "Could not load library — \(error)"
    }
  }

  private func run() async {
    await loadOptions() // re-read the options + gate inputs, as the original did on start
    guard runGateOpen else { return }
    let asins = rows.filter { selectedRowIDs.contains($0.id) }.compactMap { $0.book.asin }
    guard !asins.isEmpty else {
      errorMessage = "Selected books have no ASIN — cannot convert."
      return
    }
    errorMessage = nil
    do {
      // The bridge tracks the op (activeConvertOpHandle + aggregate progress + per-ASIN states +
      // status) and runs the completion task itself, so progress survives tab switches. The core's
      // events update the bridge state live (appendEvent -> applyOpEvent); this view only observes
      // via the aliases above. No view-local reload on completion — the live itemStates overlay the
      // table's State column, and the screen reloads on appear / profile change anyway.
      try await bridge.startConvertTracked(profileHandle: bridge.currentProfileHandle,
                                           asins: asins, quality: quality,
                                           multiPart: multiPart, keepEncrypted: keepEncrypted)
    } catch {
      errorMessage = "Could not start conversion — \(error)"
    }
  }

  private func abort() async {
    guard activeOpHandle != 0 else { return }
    // The bridge cancels + sets convertStatusMessage ("Abort requested ...") / convertErrorMessage;
    // the cancellation settles through the completion task in startConvertTracked.
    await bridge.abortConvert()
  }
}

#Preview {
  ConvertView()
}