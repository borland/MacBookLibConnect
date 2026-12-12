// Helper for the macOS SystemMgmt reimplementation (plan.md Task 4 / Q2). No original
// counterpart: the original SystemMgmt.core queried WMI directly via System.Management;
// macOS has no managed WMI client, so the hardware identifiers are read by running the
// standard system tools — `ioreg` (IOPlatformExpertDevice properties) and `diskutil`
// (boot-volume UUID) — and parsing their output.
// Route choice rationale (documented per plan.md Task 4): Process + text parsing is pure
// BCL and Native-AOT-safe — no hand-written P/Invoke signatures into IOKit/
// CoreFoundation to get wrong, no reflection. The IOKit P/Invoke alternative would avoid
// spawning a process, but these getters are called rarely (the config-encryption token is
// built at startup / on configuration change), so the simpler AOT-safer route wins.
// Like the original WMI getters, every method here swallows failures and returns null —
// the public HardwareId/MotherboardInfo getters turn that into string.Empty, which the
// caller's "weak token" logic (AudibleClient.getConfigurationToken) relies on.

using System;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace core.audiamus.sysmgmt {
  /// <summary>Internal macOS platform-identifier queries shared by HardwareId and MotherboardInfo.</summary>
  internal static class PlatformInfo {
    // The IOPlatformExpertDevice dump is stable for the life of the machine, so it is
    // cached and the process is spawned at most once per app run. A failed run yields
    // null and is NOT cached, so a transient failure doesn't poison later calls.
    private static string? _expertDeviceDump;

    /// <summary>
    /// Returns the quoted string value of <paramref name="key"/> from
    /// `ioreg -rd1 -c IOPlatformExpertDevice`, or null when unavailable.
    /// </summary>
    internal static string? GetExpertProperty (string key) {
      try {
        string? dump = _expertDeviceDump ??= RunAndCapture ("ioreg", "-rd1", "-c", "IOPlatformExpertDevice");
        if (dump is null)
          return null;
        Match m = Regex.Match (dump, "\"" + Regex.Escape (key) + "\"\\s*=\\s*\"([^\"]+)\"");
        return m.Success ? m.Groups[1].Value : null;
      } catch (Exception) {
        return null;
      }
    }

    /// <summary>
    /// Returns the boot volume's UUID from `diskutil info -plist /` — the macOS
    /// counterpart of the Windows VolumeSerialNumber the original GetDiskId()
    /// returned — or null when unavailable.
    /// </summary>
    internal static string? GetBootVolumeUuid () {
      try {
        string? output = RunAndCapture ("diskutil", "info", "-plist", "/");
        if (output is null)
          return null;
        Match m = Regex.Match (output, "<key>VolumeUUID</key>\\s*<string>([^<]+)</string>");
        return m.Success ? m.Groups[1].Value : null;
      } catch (Exception) {
        return null;
      }
    }

    /// <summary>
    /// Runs <paramref name="fileName"/> with <paramref name="args"/> (resolved via
    /// PATH — both tools live in /usr/sbin, which every macOS launch context has)
    /// and returns its standard output when it exits 0, else null. Never throws.
    /// </summary>
    private static string? RunAndCapture (string fileName, params string[] args) {
      try {
        var startInfo = new ProcessStartInfo (fileName) {
          RedirectStandardOutput = true,
          // stderr is redirected so tool error text doesn't leak into the host
          // console; it is discarded (these tools emit at most a short message).
          RedirectStandardError = true,
          // Required for output redirection; UseShellExecute=false resolves the
          // file name via PATH.
          UseShellExecute = false,
          CreateNoWindow = true,
        };
        foreach (string arg in args)
          startInfo.ArgumentList.Add (arg);

        using Process? process = Process.Start (startInfo);
        if (process is null)
          return null;
        string stdout = process.StandardOutput.ReadToEnd ();
        process.WaitForExit ();
        return process.ExitCode == 0 ? stdout : null;
      } catch (Exception) {
        return null;
      }
    }
  }
}