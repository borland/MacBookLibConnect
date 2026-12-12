// Ported from src/AuxLib.core/ApplEnv.cs — deviations (plan Task 3):
// 1. Entry-assembly reflection dropped: ApplName/AssemblyVersion/AssemblyTitle/AssemblyProduct/
//    AssemblyCopyright/AssemblyCompany/NeutralCultureName/AssemblyGuid were derived from
//    Assembly.GetEntryAssembly() + assembly attributes, which are null under Native AOT (plan
//    Sections 1.6/5); they are hardcoded instead — ApplName="MacBookLibConnect", company "audiamus",
//    version 0.14.1 (the original BookLibConnect version; its only consumer, CommonUtil
//    OnlineUpdate.cs, is dropped in Task 5 per Q5). AssemblyTitle/AssemblyProduct=
//    "MacBookLibConnect" (original value came from the WinForms app's AssemblyTitle "Book Lib
//    Connect"; consumed only by the un-ported UI). AssemblyCopyright mirrors the original csproj's
//    generated copyright string. NeutralCultureName/AssemblyGuid stay null — the original app had no
//    NeutralResourcesLanguageAttribute/GuidAttribute, so they were null there too. The EntryAssembly
//    property and the private getAttribute<T>() helper are dropped (no consumers outside ApplEnv).
// 2. Everything else verbatim: LocalApplDirectory keeps the original
//    Environment.SpecialFolder.LocalApplicationData mapping (Q3 default — zero code change).
//    Verified on macOS/.NET 11 (2026-12-12): LocalApplicationData maps to
//    ~/Library/Application Support there (the plan's Q3 note describing a ~/.config mapping
//    describes Linux), so the data dir becomes
//    ~/Library/Application Support/audiamus/MacBookLibConnect/... — Q3's Apple-convention
//    concern is satisfied automatically; no change needed either way.
// Plus "#nullable disable" (solution builds with Nullable=enable); original BOM not carried over.
#nullable disable
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace core.audiamus.aux {
  public static class ApplEnv {

    static readonly char[] INVALID_CHARS = Path.GetInvalidFileNameChars ();

    public static Version OSVersion { get; } = getOSVersion();
    public static bool Is64BitOperatingSystem => Environment.Is64BitOperatingSystem;
    public static bool Is64BitProcess => Environment.Is64BitProcess;
    public static int ProcessorCount => Environment.ProcessorCount;

    // Original: public static Assembly EntryAssembly { get; } = Assembly.GetEntryAssembly ();
    // Dropped — null under Native AOT (see file header); nothing outside ApplEnv consumed it.
    public static Assembly ExecutingAssembly { get; } = Assembly.GetExecutingAssembly ();

    // Original: derived from EntryAssembly + assembly attributes (getAttribute<T> below).
    // Hardcoded per plan Task 3 — see file header for the value rationale.
    public static Version AssemblyVersion { get; } = new Version (0, 14, 1);
    public static string AssemblyTitle { get; } = "MacBookLibConnect";
    public static string AssemblyProduct { get; } = "MacBookLibConnect";
    public static string AssemblyCopyright { get; } = "Copyright © 2021 - 2026 audiamus";
    public static string AssemblyCompany { get; } = "audiamus";
    public static string NeutralCultureName { get; } = null;

    public static string AssemblyGuid { get; } = null;

    public static string ApplName { get; } = "MacBookLibConnect";
    public static string ApplDirectory { get; } = AppContext.BaseDirectory;
    public static string LocalDirectoryRoot { get; } = Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData);
    public static string LocalCompanyDirectory { get; } = Path.Combine (LocalDirectoryRoot, getCompanyFileName());
    public static string LocalApplDirectory { get; } = Path.Combine (LocalCompanyDirectory, ApplName);
    public static string SettingsDirectory { get; } = Path.Combine (LocalApplDirectory, "settings");
    public static string TempDirectory { get; } = Path.Combine (LocalApplDirectory, "tmp");
    public static string LogDirectory { get; } = Path.Combine (LocalApplDirectory, "log");
    public static string UserName { get; } = Environment.UserName;
    public static string UserDirectoryRoot { get; } = Environment.GetFolderPath (Environment.SpecialFolder.UserProfile);

    // Original private getAttribute<T>() helper dropped with the entry-assembly reflection
    // (see file header); values above are hardcoded constants instead.

    private static string getCompanyFileName () {
      string company = AssemblyCompany;
      if (string.IsNullOrEmpty (company))
        company = "misc";
      if (company.IndexOfAny (INVALID_CHARS) >= 0)
        foreach (char c in INVALID_CHARS)
          company.Replace (c, ' ');
      company = company.Replace (' ', '_');
      return company;
    }


    private static Version getOSVersion () {
      const string REGEX = @"\s([0-9.]+)";
      string os = RuntimeInformation.OSDescription;
      var regex = new Regex (REGEX);
      var match = regex.Match (os);
      if (!match.Success)
        return new Version ();
      string osvers = match.Groups[1].Value;
      try {
        return new Version (osvers);
      } catch (Exception) {
        return new Version ();
      }
    }
  }
}
