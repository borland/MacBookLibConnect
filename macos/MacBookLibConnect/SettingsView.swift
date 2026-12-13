// SettingsView.swift — plan.md Task 14 (2026-12-13): the settings screen.
//
// MIRRORS (read-only reference repo):
// - Connect.ui.lib.core/MainForm.cs — the settings UI the original built inside its
//   Settings tab: the checkboxes (Auto connect / Auto update book lib / Auto open download /
//   Multi-part download / Adult products / Hide unavailable / Keep encrypted files), the
//   Export as .aax tri-state button (get EXPORT_TO_AAX == 1 / set 1|0), the two combo
//   boxes (Audio download quality = EDownloadQualityReducedChoices, Initial sorting =
//   EInitialSorting with "_ -> \", \""), and the Download/Export folder buttons calling
//   setDirDialog (FolderBrowserDialog + persisted DOWNLOAD_DIR / EXPORT_DIR string
//   settings). Persisted via mblc_settings_set_int / set_string, which auto-persist
//   (the original's SaveSettings-on-change behavior).
//
// DOCUMENTED DEVIATIONS:
// - The original also had "Encrypt configuration" (ENCRYPT_CONFIGURATION) in the wizard/
//   profile area — that lives on the Profiles screen here (it is profile-management
//   adjacent); it is intentionally NOT duplicated in this screen.
// - Auto connect (AUTO_REFRESH) has no visible consumer in the ported core yet; the
//   toggle is still exposed and persisted for fidelity.
// - The original grouped settings with other MainForm chrome; here they are a plain
//   settings list under the app's NavigationSplitView.

import SwiftUI
import MBLC

struct SettingsView: View {
  @ObservedObject private var bridge = CoreBridge.shared

  @State private var autoRefresh = true
  @State private var autoUpdateLibrary = true
  @State private var autoOpenDownload = true
  @State private var multiPart = false
  @State private var adult = false
  @State private var hideUnavailable = false
  @State private var keepEncrypted = false
  @State private var exportToAax = false
  @State private var initialSorting: Int32 = 0
  @State private var quality: Int32 = 0
  @State private var downloadDir: String?
  @State private var exportDir: String?

  @State private var loaded = false
  @State private var errorMessage: String?
  @State private var savedStatus: String?

  var body: some View {
    ScrollView {
      VStack(alignment: .leading, spacing: 14) {
        HStack {
          Text("Settings").font(.largeTitle.bold())
          Spacer()
          if let saved = savedStatus {
            Text(saved).font(.callout).foregroundStyle(.secondary)
          }
        }

        if let error = errorMessage {
          Text(error)
            .font(.callout)
            .foregroundStyle(.red)
            .textSelection(.enabled)
        }

        if !bridge.isInitialized {
          Label("Core not initialized — settings appear once mblc_init succeeds.",
                systemImage: "exclamationmark.triangle")
            .foregroundStyle(.secondary)
        } else if !loaded {
          ProgressView("Loading settings ...")
        } else {
          togglesGroup
          pickersGroup
          foldersGroup
        }
        Spacer(minLength: 0)
      }
      .frame(maxWidth: .infinity, alignment: .leading)
      .padding(20)
    }
    .frame(maxWidth: .infinity, maxHeight: .infinity)
    .onAppear { Task { @MainActor in await load() } }
  }

  // MARK: - Groups

  private var togglesGroup: some View {
    GroupBox("Behaviour") {
      VStack(alignment: .leading, spacing: 8) {
        Toggle("Auto connect", isOn: bindingInt(MBLC_SETTING_AUTO_REFRESH, $autoRefresh))
          .help("AUTO_REFRESH — connect automatically at startup (original MainForm label)")
        // Hidden: auto-update book lib is not implemented yet.
        // Toggle("Auto update book lib", isOn: bindingInt(MBLC_SETTING_AUTO_UPDATE_LIBRARY, $autoUpdateLibrary))
        Toggle("Auto open download", isOn: bindingInt(MBLC_SETTING_AUTO_OPEN_DOWNLOAD_DIALOG, $autoOpenDownload))
        Toggle("Multi-part download", isOn: bindingInt(MBLC_SETTING_MULTI_PART_DOWNLOAD, $multiPart))
        Toggle("Adult products", isOn: bindingInt(MBLC_SETTING_INCLUDE_ADULT_PRODUCTS, $adult))
        Toggle("Hide unavailable", isOn: bindingInt(MBLC_SETTING_HIDE_UNAVAILABLE_PRODUCTS, $hideUnavailable))
        Toggle("Keep encrypted files", isOn: bindingInt(MBLC_SETTING_KEEP_ENCRYPTED_FILES, $keepEncrypted))
      }
      .frame(maxWidth: .infinity, alignment: .leading)
      .padding(6)
    }
  }

  private var pickersGroup: some View {
    GroupBox("Conversion") {
      VStack(alignment: .leading, spacing: 10) {
        Picker("Audio download quality", selection: bindingInt(MBLC_SETTING_DOWNLOAD_QUALITY, $quality)) {
          ForEach(Array(QualityCatalog.displayNames.enumerated()), id: \.offset) { ordinal, name in
            Text(name).tag(Int32(ordinal))
          }
        }
        .frame(width: 320)

        Picker("Initial sorting", selection: bindingInt(MBLC_SETTING_INITIAL_SORTING, $initialSorting)) {
          ForEach(Array(InitialSortingCatalog.displayNames.enumerated()), id: \.offset) { ordinal, name in
            Text(name).tag(Int32(ordinal))
          }
        }
        .frame(width: 320)

        // Original: tri-state button — get v==1 (checked), set 1|0 (unchecked).
        Button {
          let next: Int32 = exportToAax ? 0 : 1
          Task { @MainActor in await persist(.int(MBLC_SETTING_EXPORT_TO_AAX, next)) { exportToAax = next != 0 } }
        } label: {
          Label("Export as .aax",
                systemImage: exportToAax ? "checkmark.circle.fill" : "circle")
        }
        .buttonStyle(.plain)
      }
      .frame(maxWidth: .infinity, alignment: .leading)
      .padding(6)
    }
  }

  private var foldersGroup: some View {
    GroupBox("Folders") {
      VStack(alignment: .leading, spacing: 8) {
        dirRow(label: "Download Folder", value: downloadDir, key: MBLC_SETTING_DOWNLOAD_DIR,
               subPath: "Audible/Download") { downloadDir = $0 }
        dirRow(label: "Export Folder", value: exportDir, key: MBLC_SETTING_EXPORT_DIR,
               subPath: "Audible/Export") { exportDir = $0 }
      }
      .frame(maxWidth: .infinity, alignment: .leading)
      .padding(6)
    }
  }

  private func dirRow(label: String, value: String?, key: MblcSettingsKey, subPath: String,
                      apply: @escaping (String) -> Void) -> some View {
    HStack(alignment: .firstTextBaseline, spacing: 8) {
      Button(label) {
        Task {
          if let chosen = await chooseDirectory(prompt: "Choose",
                                                message: "Select the \(label.lowercased())",
                                                subPath: subPath,
                                                currentDirectory: value) {
            await persist(.string(key, chosen)) { apply(chosen) }
          }
        }
      }
      Text(value ?? "not set")
        .font(.callout)
        .foregroundStyle(value == nil ? .tertiary : .secondary)
        .textSelection(.enabled)
        .lineLimit(1)
        .truncationMode(.middle)
      Spacer(minLength: 0)
    }
  }

  // MARK: - Load / persist

  private enum SettingWrite {
    case int(MblcSettingsKey, Int32)
    case string(MblcSettingsKey, String)
  }

  private func load() async {
    do {
      autoRefresh = try await bridge.getSettingInt(MBLC_SETTING_AUTO_REFRESH) != 0
      autoUpdateLibrary = try await bridge.getSettingInt(MBLC_SETTING_AUTO_UPDATE_LIBRARY) != 0
      autoOpenDownload = try await bridge.getSettingInt(MBLC_SETTING_AUTO_OPEN_DOWNLOAD_DIALOG) != 0
      multiPart = try await bridge.getSettingInt(MBLC_SETTING_MULTI_PART_DOWNLOAD) != 0
      adult = try await bridge.getSettingInt(MBLC_SETTING_INCLUDE_ADULT_PRODUCTS) != 0
      hideUnavailable = try await bridge.getSettingInt(MBLC_SETTING_HIDE_UNAVAILABLE_PRODUCTS) != 0
      keepEncrypted = try await bridge.getSettingInt(MBLC_SETTING_KEEP_ENCRYPTED_FILES) != 0
      exportToAax = try await bridge.getSettingInt(MBLC_SETTING_EXPORT_TO_AAX) == 1
      initialSorting = try await bridge.getSettingInt(MBLC_SETTING_INITIAL_SORTING)
      quality = try await bridge.getSettingInt(MBLC_SETTING_DOWNLOAD_QUALITY)
      downloadDir = try await bridge.getSettingString(MBLC_SETTING_DOWNLOAD_DIR)
      exportDir = try await bridge.getSettingString(MBLC_SETTING_EXPORT_DIR)
      errorMessage = nil
      loaded = true
    } catch {
      errorMessage = "Could not load settings — \(error)"
      loaded = true
    }
  }

  /// Toggle bindings that write through the bridge on change (edit-then-save like the
  /// original's Changed settings handlers).
  private func bindingInt(_ key: MblcSettingsKey, _ value: Binding<Bool>) -> Binding<Bool> {
    Binding(
      get: { value.wrappedValue },
      set: { newValue in
        value.wrappedValue = newValue
        Task { @MainActor in await persist(.int(key, newValue ? 1 : 0)) { } }
      })
  }

  private func bindingInt(_ key: MblcSettingsKey, _ value: Binding<Int32>) -> Binding<Int32> {
    Binding(
      get: { value.wrappedValue },
      set: { newValue in
        value.wrappedValue = newValue
        Task { @MainActor in await persist(.int(key, newValue)) { } }
      })
  }

  @discardableResult
  private func persist(_ write: SettingWrite, _ applied: () -> Void) async -> Bool {
    do {
      switch write {
      case let .int(key, value): try await bridge.setSettingInt(key, value)
      case let .string(key, value): try await bridge.setSettingString(key, value)
      }
      applied()
      errorMessage = nil
      savedStatus = "Saved"
      return true
    } catch {
      errorMessage = "Setting could not be saved — \(error)"
      savedStatus = nil
      return false
    }
  }
}

#Preview {
  SettingsView()
}