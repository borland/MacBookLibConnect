// ConversionStateIcon.swift — plan.md Task 14 (2026-12-13): EConversionState → icon/label
// mapping shared by the Library and Convert screens.
//
// FIDELITY SOURCE (read-only reference repo):
// - Icon per state: Connect.ui.lib.core/DataSourceBase.cs `__icons` dictionary
//   (EConversionState -> Properties.Resources image) + the icon comments in
//   BooksDatabase.core/enums.cs ("strikethru globe", "key over lock", "checkmark mauve", …).
// - Tooltip label per state: Connect.ui.lib.core/Properties/Resources.resx entries keyed by
//   the enum member name (BookLibDGVControl.cs:384 / ConvertDGVControl.cs:476 render
//   RM.GetStringEx(state.ToString()) as the state-cell tooltip). The resx defines strings
//   for 9 of the 16 states; for the other 7 the original rendered an EMPTY tooltip — here
//   those fall back to the enum member name (documented deviation; a blank label would be
//   useless in SwiftUI).
// - Colors sampled from the original 22x22 PNGs (pixel-decoded): base glyphs are BLACK;
//   the "mauve" accent (globeDown arrow, exported check) is (147,123,232); converted check
//   green (76,255,0); converted_unknown check gray (184,191,180); error strikethrough RED
//   (255,0,0); the MultiState plus badge (DataSourceBase.imagePlus / Resources plus.png) is
//   amber (255,182,0).
// SF Symbols are the macOS equivalents of the WinForms bitmaps (plan Section 1.6/2.2).

import SwiftUI

/// One EConversionState's display metadata: tooltip label, base SF Symbol + color, an
/// optional badge glyph (globeDown's arrow / unlocking's key-over-lock), and the red
/// strikethrough the original "*Failed"/"*Denied"/"*Broken" bitmaps carry.
struct ConversionStateInfo {
  let ordinal: Int32
  let label: String
  let symbol: String
  let color: Color
  let badge: String?
  let badgeColor: Color?
  let strikethrough: Bool
}

enum ConversionStateCatalog {
  /// (147,123,232) — the original "mauve" accent (checkMauve.png / globeDown arrow).
  static let mauve = Color(red: 147.0 / 255.0, green: 123.0 / 255.0, blue: 232.0 / 255.0)
  /// (76,255,0) — check.png green.
  static let checkGreen = Color(red: 76.0 / 255.0, green: 1.0, blue: 0.0)
  /// (184,191,180) — checkGrey.png gray.
  static let checkGrey = Color(red: 184.0 / 255.0, green: 191.0 / 255.0, blue: 180.0 / 255.0)
  /// (255,182,0) — plus.png amber (MultiState badge).
  static let plusAmber = Color(red: 1.0, green: 182.0 / 255.0, blue: 0.0)
  /// The original error strikethrough red (255,0,0).
  static let strikeRed = Color.red

  /// ERegion enum short names (CommonTypes.lib.core/Enums.cs order) — used in the
  /// profile/login messages ("region/domain \"{0}\"" mirrors the original format strings).
  static let regionShortNames = ["de", "us", "uk", "fr", "ca", "it", "au", "in", "jp", "es", "br"]

  /// EConversionState ordinal (BooksDatabase.core/enums.cs order) → display metadata.
  /// Ordinals outside 0...15 (the core sends -1 for non-state events) fall back to a
  /// neutral placeholder — never a crash.
  static func info(for state: Int32) -> ConversionStateInfo {
    switch state {
    case 0:  return ConversionStateInfo(ordinal: state, label: "unknown",           // resx: (none) -> enum name
                                        symbol: "globe", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: true)   // globeFailed.png
    case 1:  return ConversionStateInfo(ordinal: state, label: "not downloaded",    // resx "remote"
                                        symbol: "globe", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // globe.png
    case 2:  return ConversionStateInfo(ordinal: state, label: "download",          // resx: (none) -> enum name
                                        symbol: "globe", color: .primary,
                                        badge: "arrow.down", badgeColor: mauve, strikethrough: false) // globeDown.png
    case 3:  return ConversionStateInfo(ordinal: state, label: "License obtained",  // resx "license_granted"
                                        symbol: "key", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // license.png
    case 4:  return ConversionStateInfo(ordinal: state, label: "License denied",    // resx "license_denied"
                                        symbol: "key", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: true)   // licenseDenied.png
    case 5:  return ConversionStateInfo(ordinal: state, label: "downloading",       // resx: (none) -> enum name
                                        symbol: "arrow.down", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // down.png
    case 6:  return ConversionStateInfo(ordinal: state, label: "download error",    // resx "download_error"
                                        symbol: "arrow.down", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: true)   // downBroken.png
    case 7:  return ConversionStateInfo(ordinal: state, label: "local, locked",     // resx "local_locked"
                                        symbol: "lock.fill", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // locked.png
    case 8:  return ConversionStateInfo(ordinal: state, label: "unlocking",         // resx "unlocking"
                                        symbol: "lock.fill", color: .primary,
                                        badge: "key.fill", badgeColor: .primary, strikethrough: false) // unlocking.png (key over lock)
    case 9:  return ConversionStateInfo(ordinal: state, label: "unlocking failed",  // resx: (none) -> enum name
                                        symbol: "lock.fill", color: .primary,
                                        badge: "key.fill", badgeColor: .primary, strikethrough: true)  // unlockingFailed.png
    case 10: return ConversionStateInfo(ordinal: state, label: "local, unlocked",   // resx "local_unlocked"
                                        symbol: "lock.open.fill", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // unlocked.png
    case 11: return ConversionStateInfo(ordinal: state, label: "exported",          // resx: (none) -> enum name
                                        symbol: "checkmark", color: mauve,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // checkMauve.png
    case 12: return ConversionStateInfo(ordinal: state, label: "converting",        // resx: (none) -> enum name
                                        symbol: "arrow.right", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // right.png
    case 13: return ConversionStateInfo(ordinal: state, label: "converted",         // resx: (none) -> enum name
                                        symbol: "checkmark", color: checkGreen,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // check.png
    case 14: return ConversionStateInfo(ordinal: state, label: "converted, not found", // resx "converted_unknown"
                                        symbol: "checkmark", color: checkGrey,
                                        badge: nil, badgeColor: nil, strikethrough: false)  // checkGrey.png
    case 15: return ConversionStateInfo(ordinal: state, label: "conversion error",  // resx "conversion_error"
                                        symbol: "arrow.right", color: .primary,
                                        badge: nil, badgeColor: nil, strikethrough: true)   // rightFailed.png
    default: return ConversionStateInfo(ordinal: state, label: "state #\(state)",
                                        symbol: "questionmark.circle", color: .secondary,
                                        badge: nil, badgeColor: nil, strikethrough: false)
    }
  }
}

/// The state cell icon (DataGridView column 0 in the original grids): base glyph +
/// optional badge + red strikethrough + the amber MultiState plus badge
/// (DataSourceBase.imagePlus overlay for books whose component states differ).
struct StateIconView: View {
  let state: Int32
  var multiState: Bool = false

  var body: some View {
    let info = ConversionStateCatalog.info(for: state)
    ZStack(alignment: .bottomTrailing) {
      ZStack {
        Image(systemName: info.symbol)
          .foregroundStyle(info.color)
        if let badge = info.badge {
          Image(systemName: badge)
            .font(.system(size: 7))
            .foregroundStyle(info.badgeColor ?? .primary)
            .offset(x: 5, y: 5)
        }
        if info.strikethrough {
          // The original "*Failed"/"*Denied"/"*Broken" bitmaps draw a red diagonal slash
          // across the base glyph (pixel-decoded: (255,0,0) "/" stroke).
          Image(systemName: "slash")
            .font(.system(size: 13, weight: .black))
            .foregroundStyle(ConversionStateCatalog.strikeRed)
        }
      }
      if multiState {
        Image(systemName: "plus.circle.fill")
          .font(.system(size: 8))
          .foregroundStyle(ConversionStateCatalog.plusAmber)
          .offset(x: 2, y: 2)
      }
    }
    .frame(width: 20, height: 16)
    .accessibilityLabel(info.label)
    .help(info.label) // mirrors the original state-cell tooltip
  }
}