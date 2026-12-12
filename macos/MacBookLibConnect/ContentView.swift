// ContentView.swift — plan.md Task 13: placeholder window for the SwiftUI scaffold. The
// "Core version / init" button is the interop smoke test (mblc_init + mblc_version via
// CoreBridge); the event list previews the worker-thread-callback → main-actor marshaling
// that Task 14's feature screens will build on. New file — no original counterpart (the
// original UI is WinForms; see plan Section 1.2/2.2).

import SwiftUI

struct ContentView: View {
  @ObservedObject private var bridge = CoreBridge.shared
  @State private var smokeRunning = false

  var body: some View {
    VStack(alignment: .leading, spacing: 16) {
      Text("MacBookLibConnect")
        .font(.largeTitle.bold())
      Text("SwiftUI scaffold — MBLC core interop smoke test (Task 13)")
        .foregroundStyle(.secondary)

      HStack(spacing: 12) {
        Button("Core version / init") {
          smokeRunning = true
          Task { @MainActor in
            _ = await bridge.runSmokeTest()
            smokeRunning = false
          }
        }
        .keyboardShortcut(.defaultAction)
        .disabled(smokeRunning)
        if smokeRunning {
          ProgressView()
            .controlSize(.small)
        }
      }

      if let result = bridge.smokeResult {
        Text(result)
          .textSelection(.enabled)
          .padding(10)
          .frame(maxWidth: .infinity, alignment: .leading)
          .background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
      }

      GroupBox("Core events (worker-thread callback → main actor)") {
        if bridge.recentEvents.isEmpty {
          Text("No events yet — events appear once the core emits them (init, sync, convert, log).")
            .font(.callout)
            .foregroundStyle(.tertiary)
        } else {
          ScrollView {
            LazyVStack(alignment: .leading, spacing: 2) {
              ForEach(bridge.recentEvents.reversed()) { event in
                Text("\(event.kindName): \(event.summary)")
                  .font(.caption.monospaced())
                  .frame(maxWidth: .infinity, alignment: .leading)
              }
            }
          }
          .frame(maxHeight: 220)
        }
      }

      Spacer(minLength: 0)
    }
    .padding(24)
    .frame(minWidth: 560, minHeight: 440)
    .onAppear {
      bridge.startReceivingEvents()
    }
  }
}

#Preview {
  ContentView()
}