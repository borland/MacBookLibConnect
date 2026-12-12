// ContentView.swift — plan.md Task 14 (2026-12-13): the app's navigation shell. Replaces
// the Task 13 placeholder window with a NavigationSplitView over the four feature screens
// (Profiles / Library / Settings / Convert) plus the startup bootstrap.
//
// FIDELITY NOTE: the original WinForms app is ONE MainForm (settings groups + convert grid
// + "Profiles …" button) with BookLibForm as a child window and the setup wizard
// (WizStepProfile/WizStepDownload/WizStepExport) on first run. The SwiftUI shell splits
// those into four sidebar screens (plan Task 14); the wizard's steps fold into the
// Profiles screen (sign-in) and the Settings screen (download/export folders) — the
// wizard steps were thin wrappers opening exactly those two flows (WizStepProfile.cs
// opens NewProfileForm; WizStepDownload/Export call MainForm.setDirDialog).
//
// The startup overlay mirrors the original WaitForm ("Initializing database ...",
// MsgInitDB) while CoreBridge.bootstrap() runs mblc_init + version + profile selection.

import SwiftUI

/// The four Task 14 feature areas (sidebar entries).
enum AppScreen: String, CaseIterable, Identifiable {
  case profiles = "Profiles"
  case library = "Library"
  case settings = "Settings"
  case convert = "Convert"

  var id: String { rawValue }

  var symbol: String {
    switch self {
    case .profiles: return "person.crop.circle"
    case .library:  return "books.vertical"
    case .settings: return "gearshape"
    case .convert:  return "arrow.down.circle"
  }
  }
}

struct ContentView: View {
  @ObservedObject private var bridge = CoreBridge.shared
  // OPTIONAL selection + ForEach/.tag() — the canonical NavigationSplitView sidebar pattern.
  // (The data-driven `List(allCases, selection: $nonOptional)` overload is @_disfavoredOverload
  // and does not wire selection state in a split view: no row shows selected, clicks do nothing.)
  @State private var selection: AppScreen? = .profiles

  var body: some View {
    NavigationSplitView {
      List(selection: $selection) {
        ForEach(AppScreen.allCases) { screen in
          Label(screen.rawValue, systemImage: screen.symbol)
            .tag(screen)
        }
      }
      .navigationSplitViewColumnWidth(min: 170, ideal: 190)
      .safeAreaInset(edge: .bottom) {
        VStack(alignment: .leading, spacing: 2) {
          if let version = bridge.coreVersion {
            Text("Core \(version)")
              .font(.caption)
              .foregroundStyle(.secondary)
          }
          if let status = bridge.startupStatus {
            Text(status)
              .font(.caption2)
              .foregroundStyle(.tertiary)
              .lineLimit(3)
              .textSelection(.enabled)
          }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(8)
      }
    } detail: {
      detailScreen
        .overlay { startupOverlay }
    }
    .frame(minWidth: 960, minHeight: 620)
    .task {
      // One-time startup bootstrap (mblc_init + version + events + profile selection +
      // the AutoUpdateLibrary initial sync). Idempotent in the core; safe on re-appear.
      if !bridge.isInitialized {
        _ = await bridge.bootstrap()
      } else {
        bridge.startReceivingEvents()
      }
    }
  }

  @ViewBuilder
  private var detailScreen: some View {
    switch selection ?? .profiles {
    case .profiles: ProfilesView()
    case .library:  LibraryView()
    case .settings: SettingsView()
    case .convert:  ConvertView()
    }
  }

  /// WaitForm-equivalent: blocks the detail pane until the core is up; on failure offers
  /// a retry (the original showed a modal WaitForm and had no retry path).
  @ViewBuilder
  private var startupOverlay: some View {
    if !bridge.isInitialized {
      VStack(spacing: 12) {
        if let status = bridge.startupStatus, status.hasPrefix("initialization failed") {
          Label("Initialization failed", systemImage: "exclamationmark.triangle")
            .foregroundStyle(.red)
          Text(status)
            .font(.callout)
            .multilineTextAlignment(.center)
            .textSelection(.enabled)
          Button("Retry") {
            Task { @MainActor in _ = await bridge.bootstrap() }
          }
        } else {
          ProgressView()
            .controlSize(.small)
          // Original WaitForm label (MsgInitDB).
          Text("Initializing database ...")
            .font(.callout)
            .foregroundStyle(.secondary)
        }
      }
      .padding(24)
      .frame(maxWidth: .infinity, maxHeight: .infinity)
      .background(.regularMaterial)
    }
  }
}

#Preview {
  ContentView()
}