// Reimplements src/SystemMgmt.core/HardwareId.cs for macOS — the original read
// Win32_processor / Win32_logicaldisk / Win32_BaseBoard via WMI (System.Management),
// which does not exist on macOS; no System.Management dependency is added.
// Implementation (plan.md Q2, default approved): the machine identifier is the
// IOPlatformUUID — GetCpuId() and GetMotherboardId() both return it. (The Windows
// build returned a distinct processor ID and board serial; the config-encryption
// token is machine-bound either way — Q2 notes configs encrypted on Windows can
// never be decrypted here.) GetDiskId() returns the boot volume's UUID, the macOS
// counterpart of the Windows VolumeSerialNumber. The values are read by running
// `ioreg`/`diskutil` and parsing their output — see PlatformInfo.cs for the
// route rationale (pure BCL, Native-AOT-safe).
// The static API surface consumed by AudibleClient.getConfigurationToken
// (src/Connect.lib.core/AudibleClient.cs:230-254) is unchanged, and — like the
// original — every getter swallows failures and returns string.Empty, which the
// caller's "weak token" logic depends on.

using System;

namespace core.audiamus.sysmgmt {
  /// <summary>
  /// Hardware identifiers of this machine, used to derive the configuration-
  /// encryption token. On macOS these are the platform UUID and boot-volume UUID.
  /// </summary>
  public static class HardwareId {
    /// <summary>The machine's IOPlatformUUID (36-char UUID string), or empty if unavailable.</summary>
    public static string GetCpuId () {
      try {
        return PlatformInfo.GetExpertProperty ("IOPlatformUUID") ?? string.Empty;
      } catch (Exception) {
        return string.Empty;
      }
    }

    /// <summary>The boot volume's UUID, or empty if unavailable.</summary>
    public static string GetDiskId () {
      try {
        return PlatformInfo.GetBootVolumeUuid () ?? string.Empty;
      } catch (Exception) {
        return string.Empty;
      }
    }

    /// <summary>The motherboard identifier — on macOS the platform UUID (Q2 default).</summary>
    public static string GetMotherboardId () {
      return MotherboardInfo.SerialNumber;
    }
  }
}