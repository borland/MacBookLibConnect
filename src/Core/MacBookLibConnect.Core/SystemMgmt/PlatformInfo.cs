// Helper for the macOS SystemMgmt reimplementation (plan.md Task 4 / Q2). No original
// counterpart: the original SystemMgmt.core queried WMI directly via System.Management.
//
// Platform UUID: read IN-PROCESS via libc gethostuuid(2) — the same value `ioreg` reports as
// IOPlatformUUID (verified identical on this machine, uppercase canonical form), so tokens and
// existing encrypted Configuration.json files are unaffected.
//
// macOS port fix (2026-12-14): this used to spawn `ioreg` and parse its output. Under a
// debugger (Xcode Run / lldb → debugserver parent) the .NET runtime never observes the child's
// exit — the ioreg child stays a <defunct> zombie and Process.WaitForExit() blocks forever.
// That call sits inside Authorize.readConfigurationAsync while it holds the config-read lock,
// so mblc_profiles_list / mblc_profile_select hung indefinitely: the Profiles screen stayed
// empty and no profile ever got selected. No subprocess → no hang, and no cold-start flakiness.
//
// Boot-volume UUID (GetDiskId — test-only, not on the token path) still uses `diskutil`, now
// with a bounded wait so it can never hang.
//
// Like the original WMI getters, every method here swallows failures and returns null —
// the public HardwareId/MotherboardInfo getters turn that into string.Empty, which the
// caller's "weak token" logic (AudibleClient.getConfigurationToken) relies on.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace core.audiamus.sysmgmt {
  /// <summary>Internal macOS platform-identifier queries shared by HardwareId and MotherboardInfo.</summary>
  internal static class PlatformInfo {
    private const int SUBPROCESS_TIMEOUT_MS = 5000;

    private static string? _platformUuid;

    [StructLayout (LayoutKind.Sequential)]
    private struct Timespec {
      public nint tv_sec;
      public nint tv_nsec;
    }

    // int gethostuuid(uuid_t id, const struct timespec *wait);  — libSystem
    [DllImport ("libc", EntryPoint = "gethostuuid")]
    private static extern unsafe int gethostuuid (byte* id, Timespec* wait);

    /// <summary>
    /// The machine's platform UUID (identical to ioreg's IOPlatformUUID, uppercase
    /// 8-4-4-4-12 form), or null when unavailable. Cached after the first success.
    /// </summary>
    internal static unsafe string? GetPlatformUuid () {
      if (_platformUuid is not null)
        return _platformUuid;
      try {
        byte* id = stackalloc byte[16];
        var wait = new Timespec { tv_sec = 5, tv_nsec = 0 };
        if (gethostuuid (id, &wait) != 0)
          return null;
        var sb = new StringBuilder (36);
        for (int i = 0; i < 16; i++) {
          if (i is 4 or 6 or 8 or 10)
            sb.Append ('-');
          sb.Append (id[i].ToString ("X2"));
        }
        return _platformUuid = sb.ToString ();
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
        string? output = RunAndCapture ("/usr/sbin/diskutil", "info", "-plist", "/");
        if (output is null)
          return null;
        Match m = Regex.Match (output, "<key>VolumeUUID</key>\\s*<string>([^<]+)</string>");
        return m.Success ? m.Groups[1].Value : null;
      } catch (Exception) {
        return null;
      }
    }

    /// <summary>
    /// Runs <paramref name="fileName"/> and returns its stdout on exit code 0, else null.
    /// The wait is BOUNDED (see file header: under a debugger the exit may never be observed).
    /// Never throws.
    /// </summary>
    private static string? RunAndCapture (string fileName, params string[] args) {
      try {
        var startInfo = new ProcessStartInfo (fileName) {
          RedirectStandardOutput = true,
          RedirectStandardError = true,
          UseShellExecute = false,
          CreateNoWindow = true,
        };
        foreach (string arg in args)
          startInfo.ArgumentList.Add (arg);

        using Process? process = Process.Start (startInfo);
        if (process is null)
          return null;
        var stdoutTask = process.StandardOutput.ReadToEndAsync ();
        _ = process.StandardError.ReadToEndAsync ();
        if (!stdoutTask.Wait (SUBPROCESS_TIMEOUT_MS))
          return null;
        // Output is complete once stdout hits EOF; the exit code is best-effort.
        if (process.WaitForExit (SUBPROCESS_TIMEOUT_MS) && process.ExitCode != 0)
          return null;
        string stdout = stdoutTask.Result;
        return string.IsNullOrWhiteSpace (stdout) ? null : stdout;
      } catch (Exception) {
        return null;
      }
    }
  }
}
