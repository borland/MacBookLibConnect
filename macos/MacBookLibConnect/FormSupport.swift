// FormSupport.swift — plan.md Task 14 (2026-12-13): shared UI constants + helpers for the
// four feature screens (region/quality/sorting pickers, duration/size formatting, the
// NSOpenPanel directory picker, cover-image lookup).
//
// FIDELITY SOURCES (read-only reference repo):
// - Region display names: Connect.ui.lib.core/NewProfileForm.cs `__regions` dictionary
//   (ERegion -> Properties.Resources strings) — Germany / United States / United Kingdom /
//   France / Canada / Italy / Australia / India / Japan / Spain / Brazil, in ERegion
//   declaration order (CommonTypes.lib.core/Enums.cs: de,us,uk,fr,ca,it,au,in,jp,es,br).
// - Initial-sorting choices: MainForm.cs comBoxSort — Enum.GetValues<EInitialSorting>()
//   with "_" replaced by ", " (ConnectLib/enums.cs order: state_date, date, author_title,
//   author_date, title_author).
// - Quality choices: MainForm.cs comBoxDnldQual — Enum.GetValues<EDownloadQualityReducedChoices>()
//   (ConnectLib/ReducedChoicesDownloadQuality.cs: Normal, High).
// - Duration format: AuxLib.core/ExtensionsVarious.cs ExTimeSpan.ToStringHMS -> "HH:MM:SS"
//   (hours fold in days, zero-padded). Size format: Connect.ui.lib.core/DataSourceBase.cs
//   fileSize -> "{bytes / (1024*1024)} MB".
// - Directory picker: MainForm.cs setDirDialog — FolderBrowserDialog with the default
//   <MyMusic>/Audible\Download (or \Export); macOS equivalents: NSOpenPanel (choose
//   directory) and ~/Music/Audible/Download with the original's fallback chain
//   (MyMusic -> UserProfile/Audio -> app data dir). Windows path separators are "/" here.
// - Cover images: the original BookLibForm shows book.CoverImageFile (Image.FromFile);
//   the facade's MblcBookDesc does NOT expose a cover path, so the screen reconstructs it
//   the way the core writes it — ConnectLib/BookLibrary.cs AddCoverImagesAsync names files
//   "{asin}{ext}" (ext from magic-byte sniffing: .jpg/.png/.gif/.bmp/.tif) inside
//   ApplEnv.LocalApplDirectory/img = ~/Library/Application Support/audiamus/MacBookLibConnect/img
//   (AuxLib/ApplEnv.cs header, Q3 as corrected in Task 3). Probing the five extensions from
//   Swift is a read-only filesystem lookup — no Core change needed (documented deviation:
//   the cover file name is reconstructed, not read back from the DB).

import AppKit
import Foundation

// MARK: - Picker choice tables

/// ERegion display names, indexed by ERegion ordinal (NewProfileForm.__regions).
enum RegionCatalog {
  static let displayNames = ["Germany", "United States", "United Kingdom", "France",
                             "Canada", "Italy", "Australia", "India", "Japan", "Spain",
                             "Brazil"]

  static func name(_ ordinal: Int32) -> String {
    guard ordinal >= 0, ordinal < displayNames.count else { return "region #\(ordinal)" }
    return displayNames[Int(ordinal)]
  }

  /// ERegion enum short name used by the original message format strings ("region/domain
  /// \"{0}\"" formats the enum value, not the display name).
  static func shortName(_ ordinal: Int32) -> String {
    guard ordinal >= 0, ordinal < ConversionStateCatalog.regionShortNames.count else {
      return "#\(ordinal)"
    }
    return ConversionStateCatalog.regionShortNames[Int(ordinal)]
  }

  /// NewProfileForm.allowPreAmazonAccount: pre-Amazon user name only for de/uk/us.
  static func allowsPreAmazonUsername(_ ordinal: Int32) -> Bool {
    ordinal == 0 /* de */ || ordinal == 1 /* us */ || ordinal == 2 /* uk */
  }
}

/// EInitialSorting display names, indexed by ordinal (MainForm.cs comBoxSort formatting).
enum InitialSortingCatalog {
  static let displayNames = ["state, date", "date", "author, title", "author, date",
                             "title, author"]

  static func name(_ ordinal: Int32) -> String {
    guard ordinal >= 0, ordinal < displayNames.count else { return "sorting #\(ordinal)" }
    return displayNames[Int(ordinal)]
  }
}

/// EDownloadQualityReducedChoices display names (Normal, High).
enum QualityCatalog {
  static let displayNames = ["Normal", "High"]
}

// MARK: - Formatting

/// ExTimeSpan.ToStringHMS equivalent: "HH:MM:SS" (hours fold in days). nil for unknown (-1).
func formatDurationHMS(_ seconds: Int32) -> String? {
  guard seconds >= 0 else { return nil }
  let hours = seconds / 3600
  let minutes = (seconds % 3600) / 60
  let secs = seconds % 60
  return String(format: "%02d:%02d:%02d", hours, minutes, secs)
}

/// DataSourceBase.fileSize equivalent: "{n} MB" (integer megabytes). nil for unknown (-1).
func formatSizeMB(_ bytes: Int64) -> String? {
  guard bytes >= 0 else { return nil }
  return "\(bytes / (1024 * 1024)) MB"
}

// MARK: - Directory picker (MainForm.setDirDialog mirror)

/// The app data directory's sibling layout the core uses for covers/config (ApplEnv).
var coreImageDirectory: URL {
  URL(fileURLWithPath: CoreBridge.dataDirectory, isDirectory: true)
    .appendingPathComponent("img", isDirectory: true)
}

/// First existing cover file for an ASIN in the core's img dir, or nil (placeholder case).
/// Mirrors BookLibrary's "{asin}{ext}" naming; ext order = ExImage.FindImageFormat's set.
func coverImageURL(for asin: String?) -> URL? {
  guard let asin, !asin.isEmpty else { return nil }
  let fm = FileManager.default
  for ext in ["jpg", "png", "gif", "bmp", "tif"] {
    let url = coreImageDirectory.appendingPathComponent("\(asin).\(ext)")
    if fm.fileExists(atPath: url.path) { return url }
  }
  return nil
}

/// NSOpenPanel directory chooser mirroring MainForm.setDirDialog's default-directory logic:
/// old/empty/missing -> default = <MyMusic>/<subPath> (created, as the original did),
/// falling back to ~/Audio/<subPath> then the app data dir. Returns the chosen directory
/// or nil when the user cancels.
@MainActor
func chooseDirectory(prompt: String, message: String, subPath: String,
                     currentDirectory: String?) async -> String? {
  var start = currentDirectory ?? ""
  if start.isEmpty || !FileManager.default.fileExists(atPath: start) {
    var defDir = FileManager.default.urls(for: .musicDirectory, in: .userDomainMask).first?.path
    if defDir == nil || !FileManager.default.fileExists(atPath: defDir ?? "") {
      defDir = NSHomeDirectory().appending("/Audio")
    }
    start = (defDir! as String) + "/" + subPath
    try? FileManager.default.createDirectory(atPath: start, withIntermediateDirectories: true)
  }

  let panel = NSOpenPanel()
  panel.canChooseFiles = false
  panel.canChooseDirectories = true
  panel.allowsMultipleSelection = false
  panel.prompt = prompt
  panel.message = message
  panel.directoryURL = URL(fileURLWithPath: start, isDirectory: true)

  return await withCheckedContinuation { continuation in
    panel.begin { response in
      guard response == .OK, let url = panel.url else {
        continuation.resume(returning: nil)
        return
      }
      continuation.resume(returning: url.path)
    }
  }
}