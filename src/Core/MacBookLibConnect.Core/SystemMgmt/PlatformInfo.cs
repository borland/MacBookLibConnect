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
using System.Threading;

namespace core.audiamus.sysmgmt {
  /// <summary>Internal macOS platform-identifier queries shared by HardwareId and MotherboardInfo.</summary>
  internal static class PlatformInfo {
    // The IOPlatformExpertDevice dump is stable for the life of the machine, so it is
    // cached once a run succeeds. A failed run yields null and is NOT cached, so a
    // transient failure doesn't poison later calls (RunAndCapture retries internally
    // before giving up — see its macOS-port-deviation note).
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
    /// Runs <paramref name="fileName"/> with <paramref name="args"/>, retrying transient
    /// failures, and returns its standard output — or null when every attempt fails.
    /// Never throws.
    ///
    /// macOS port deviation (2026-12-13): the original single-attempt spawn could fail on a
    /// cold-started, open-launched GUI app (the first Process.Start racing runtime/PATH
    /// warm-up); the resulting null turned both hardware-id getters into empty strings, so
    /// the config-encryption token was UserName-only and the decrypt silently failed — the
    /// bootstrap "could not read registered profiles" failure. Each attempt now tries the
    /// bare name (PATH-resolved; both tools live in /usr/sbin, which every macOS launch
    /// context has) and then the absolute /usr/sbin path, up to three attempts with a short
    /// backoff, and empty output counts as failure (ioreg/diskutil always emit output for
    /// these queries). Callers run on background threads (MblcMarshal.RunSync), so the
    /// bounded sleep cannot stall the UI.
    /// </summary>
    private static string? RunAndCapture (string fileName, params string[] args) {
      string[] candidates = { fileName, "/usr/sbin/" + fileName };
      for (int attempt = 0; attempt < 3; attempt++) {
        foreach (string candidate in candidates) {
          string? stdout = TryRunOnce (candidate, args);
          if (!string.IsNullOrWhiteSpace (stdout))
            return stdout;
        }
        if (attempt < 2)
          Thread.Sleep (200);
      }
      return null;
    }

    /// <summary>
    /// One spawn attempt: <paramref name="fileName"/> is resolved via PATH (UseShellExecute=
    /// false) or used directly when absolute; returns stdout on exit code 0, else null.
    /// stderr is redirected so tool error text doesn't leak into the host console (it is
    /// discarded — these tools emit at most a short message). Never throws.
    /// </summary>
    private static string? TryRunOnce (string fileName, params string[] args) {
      try {
        var startInfo = new ProcessStartInfo (fileName) {
          RedirectStandardOutput = true,
          RedirectStandardError = true,
          // Required for output redirection; UseShellExecute=false resolves the
          // file name via PATH (or uses an absolute path directly).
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