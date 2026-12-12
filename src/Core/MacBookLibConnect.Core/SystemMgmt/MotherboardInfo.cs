// Reimplements src/SystemMgmt.core/MotherboardInfo.cs for macOS — WMI (Win32_BaseBoard /
// Win32_MotherboardDevice via System.Management) has no macOS equivalent, so this is a
// minimal stand-in, not a port of the original's WMI-backed properties. Deviations:
//  * Namespace: the original class sat in the GLOBAL namespace (a quirk of the original
//    file); per plan.md Task 4 it is declared here in core.audiamus.sysmgmt. The only
//    consumer (AudibleClient.getConfigurationToken, src/Connect.lib.core/
//    AudibleClient.cs:245-247) already imports core.audiamus.sysmgmt, so its call sites
//    are unchanged.
//  * Only the two properties any ported code references are kept: SerialNumber (used by
//    HardwareId.GetMotherboardId) and PNPDeviceID (the fallback in
//    getConfigurationToken). The original's other properties (Availability, HostingBoard,
//    InstallDate, Manufacturer, Model, PartNumber, PrimaryBusType, Product, Removable,
//    Replaceable, RevisionNumber, SecondaryBusType, Status, SystemName, Version) have no
//    callers in the port and no macOS data source — dropped.
//  * SerialNumber returns the machine's IOPlatformUUID (plan.md Q2 default: IOPlatformUUID
//    for both hardware components). PNPDeviceID returns the empty string — the fallback
//    plan.md Task 4 permits; IOPlatformExpertDevice exposes no "platform-uid" property on
//    current macOS (verified 2026-12-12 via ioreg), and the fallback is unreachable in
//    practice because GetMotherboardId() is non-empty on any real Mac.
//  * Like the original, getters never throw and return string.Empty on failure.

using System;

namespace core.audiamus.sysmgmt {
  /// <summary>
  /// https://ourcodeworld.com/articles/read/314/how-to-retrieve-the-motherboard-information-with-c-sharp-in-winforms
  /// </summary>
  static public class MotherboardInfo {
    /// <summary>The board identifier — on macOS the platform UUID (Q2 default), or empty if unavailable.</summary>
    static public string SerialNumber {
      get {
        try {
          return PlatformInfo.GetExpertProperty ("IOPlatformUUID") ?? string.Empty;
        } catch (Exception) {
          return string.Empty;
        }
      }
    }

    /// <summary>Always the empty string — WMI's Win32_MotherboardDevice has no macOS equivalent.</summary>
    static public string PNPDeviceID {
      get {
        return string.Empty;
      }
    }
  }
}