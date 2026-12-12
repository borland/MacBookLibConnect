// MacBookLibConnectApp.swift — plan.md Task 13: SwiftUI app entry. New file — no original
// counterpart (the original entry is WinForms Program.cs / MainForm; see plan Section 2.2).

import SwiftUI
import AppKit

/// App-level delegate. The SwiftUI `WindowGroup` scene otherwise follows the default macOS
/// behavior of keeping the process alive after the last window closes (the app-icon stays in the
/// Dock with no window). This is a single-window utility app, so closing the window should quit —
/// `applicationShouldTerminateAfterLastWindowClosed` returning true restores that expectation.
final class AppDelegate: NSObject, NSApplicationDelegate {
  func applicationShouldTerminateAfterLastWindowClosed (_ sender: NSApplication) -> Bool {
    true
  }
}

@main
struct MacBookLibConnectApp: App {

  @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate

  init() {
    // Headless verification hook (Task 13): with MBLC_SMOKE=1 in the environment, run the
    // core init/version smoke test at launch and print the result to stdout — allows
    // verifying the interop without GUI interaction (best-effort; the REQUIRED headless
    // verification is the dlopen harness in macos/Tools/mblc_smoke.c).
    if ProcessInfo.processInfo.environment["MBLC_SMOKE"] != nil {
      Task { @MainActor in
        let result = await CoreBridge.shared.runSmokeTest()
        print("MBLC_SMOKE: \(result)")
        // Task 14: headless per-screen empty-state smoke (what each of the four feature
        // screens renders / calls with the credential-free core). Printed BEFORE the
        // window is interacted with; no GUI input required.
        for line in await CoreBridge.shared.runScreenSmokeTest() {
          print("MBLC_SMOKE_SCREEN: \(line)")
        }
        fflush(stdout) // stdout is fully buffered when redirected — flush for the log hook
      }
    }
  }

  var body: some Scene {
    WindowGroup {
      ContentView()
    }
  }
}