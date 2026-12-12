// New file (plan Task 11, 2026-12-12) — no original counterpart: the facade's user-settings
// aggregate + its AOT-safe JSON context + the mblc_settings_* key mapping.
//
// Fidelity: mirrors the ORIGINAL Connect.app.gui.core UserSettings (NOT ported — GUI layer,
// plan Section 2.2) minus UpdateSettings (dropped per plan Q5 — OnlineUpdate dropped). Like
// the original, Init() wires every sub-settings ChangedSettings event to an auto-save, and
// the file lives at ApplEnv.SettingsDirectory/usersettings.json via AuxLib SettingsManager.
// The original's UpdateSettings property is deliberately absent, so the persisted file shape
// differs from a Windows usersettings.json (no "UpdateSettings" key) — documented deviation.
//
// AOT: MblcUserSettings is registered in the JsonSerialization dispatch registry through a
// source-generated JsonSerializerContext (the Task 7a pattern — see ConnectLib/
// ConnectJsonContext.cs); reflection-based System.Text.Json must NOT be introduced (hard
// requirement). The context is INTERNAL because it exposes the internal MblcUserSettings
// (a public context over an internal type is CS0053 — probe-verified in Task 8).
//
// NOTE on auto-save: DownloadSettings' bool/directory properties are auto-properties that do
// NOT raise ChangedSettings by themselves — the original UI called DownloadSettings.OnChange()
// after every edit (MainForm.onChangedSettings). MblcSettingsMap mirrors that: it calls
// OnChange() after setting DownloadSettings members. ConfigSettings/ExportSettings property
// setters raise OnChange internally — the map must NOT double-fire for those.
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using core.audiamus.aux;
using core.audiamus.booksdb;
using core.audiamus.connect;

namespace MacBookLibConnect.Interop {

  /// <summary>
  /// The facade's user-settings aggregate (original UserSettings minus UpdateSettings, Q5).
  /// Loaded/saved through AuxLib SettingsManager (usersettings.json in ApplEnv.SettingsDirectory).
  /// </summary>
  internal class MblcUserSettings : IUserSettings, IInitSettings {

    public DownloadSettings DownloadSettings { get; set; } = new ();
    public ConfigSettings ConfigSettings { get; set; } = new ();
    public ExportSettings ExportSettings { get; set; } = new ();

    /// <summary>
    /// SettingsManager calls this after load/creation: wire auto-save on any change
    /// (the original UserSettings.Init did exactly this for its three sub-settings).
    /// </summary>
    public void Init () {
      DownloadSettings.ChangedSettings += OnChanged;
      ConfigSettings.ChangedSettings += OnChanged;
      ExportSettings.ChangedSettings += OnChanged;
    }

    private void OnChanged (object sender, EventArgs e) => this.Save ();
  }

  /// <summary>
  /// Source-generated JSON metadata for MblcUserSettings (Task 7a pattern). Options mirror
  /// the original AuxLib JsonSerialization path used by SettingsManager persistence:
  /// WriteIndented, comment/trailing-comma tolerant reads, string enums — and deliberately NO
  /// DefaultIgnoreCondition (that path's original options wrote nulls).
  /// </summary>
  [JsonSourceGenerationOptions (
      WriteIndented = true,
      ReadCommentHandling = JsonCommentHandling.Skip,
      AllowTrailingCommas = true,
      UseStringEnumConverter = true)]
  [JsonSerializable (typeof (MblcUserSettings))]
  internal partial class MblcJsonContext : JsonSerializerContext {

    /// <summary>Registers MblcUserSettings in the JsonSerialization dispatch registry.</summary>
    internal static void Register () =>
      JsonSerialization.RegisterJsonTypeInfo (typeof (MblcUserSettings), Default.MblcUserSettings);

    [System.Diagnostics.CodeAnalysis.SuppressMessage (
        "Microsoft.Performance", "CA2255",
        Justification = "Task 7a dispatch bootstrap (same pattern as ConnectJsonContext): this library-internal module initializer registers the source-generated JSON type dispatch; verified to run under Native AOT.")]
    [ModuleInitializer]
    internal static void RegisterOnAssemblyLoad () => Register ();
  }

  /// <summary>
  /// The mblc_settings_* key mapping — pure functions over a MblcUserSettings instance, so
  /// the test project can exercise them without touching the filesystem (InternalsVisibleTo).
  /// Try* returns false for keys of the wrong kind (the caller maps that to
  /// MBLC_ERR_INVALID_ARG) or invalid values.
  /// </summary>
  internal static class MblcSettingsMap {

    internal static bool TryGetInt (MblcUserSettings s, MblcSettingsKey key, out int value) {
      value = 0;
      switch (key) {
        case MblcSettingsKey.AUTO_REFRESH:
          value = s.DownloadSettings.AutoRefresh ? 1 : 0;
          return true;
        case MblcSettingsKey.AUTO_UPDATE_LIBRARY:
          value = s.DownloadSettings.AutoUpdateLibrary ? 1 : 0;
          return true;
        case MblcSettingsKey.AUTO_OPEN_DOWNLOAD_DIALOG:
          value = s.DownloadSettings.AutoOpenDownloadDialog ? 1 : 0;
          return true;
        case MblcSettingsKey.INCLUDE_ADULT_PRODUCTS:
          value = s.DownloadSettings.IncludeAdultProducts ? 1 : 0;
          return true;
        case MblcSettingsKey.HIDE_UNAVAILABLE_PRODUCTS:
          value = s.DownloadSettings.HideUnavailableProducts ? 1 : 0;
          return true;
        case MblcSettingsKey.MULTI_PART_DOWNLOAD:
          value = s.DownloadSettings.MultiPartDownload ? 1 : 0;
          return true;
        case MblcSettingsKey.KEEP_ENCRYPTED_FILES:
          value = s.DownloadSettings.KeepEncryptedFiles ? 1 : 0;
          return true;
        case MblcSettingsKey.ENCRYPT_CONFIGURATION:
          value = s.ConfigSettings.EncryptConfiguration ? 1 : 0;
          return true;
        case MblcSettingsKey.INITIAL_SORTING:
          value = (int)s.DownloadSettings.InitialSorting;
          return true;
        case MblcSettingsKey.DOWNLOAD_QUALITY:
          // The UI-level reduced choice set (0 = Normal, 1 = High); DownloadSettings stores
          // the reduced value internally and exposes full choices — expose the reduced one.
          value = (int)s.DownloadSettings.DownloadQuality.ToReducedChoices ();
          return true;
        case MblcSettingsKey.EXPORT_TO_AAX:
          // Tri-state: -1 = unset (null), 0 = false, 1 = true.
          value = s.ExportSettings.ExportToAax is bool b ? (b ? 1 : 0) : -1;
          return true;
        default:
          return false;
      }
    }

    internal static bool TrySetInt (MblcUserSettings s, MblcSettingsKey key, int value) {
      switch (key) {
        case MblcSettingsKey.AUTO_REFRESH:
          s.DownloadSettings.AutoRefresh = value != 0;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.AUTO_UPDATE_LIBRARY:
          s.DownloadSettings.AutoUpdateLibrary = value != 0;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.AUTO_OPEN_DOWNLOAD_DIALOG:
          s.DownloadSettings.AutoOpenDownloadDialog = value != 0;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.INCLUDE_ADULT_PRODUCTS:
          s.DownloadSettings.IncludeAdultProducts = value != 0;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.HIDE_UNAVAILABLE_PRODUCTS:
          s.DownloadSettings.HideUnavailableProducts = value != 0;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.MULTI_PART_DOWNLOAD:
          s.DownloadSettings.MultiPartDownload = value != 0;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.KEEP_ENCRYPTED_FILES:
          s.DownloadSettings.KeepEncryptedFiles = value != 0;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.ENCRYPT_CONFIGURATION:
          // Setter raises OnChange internally (ConfigSettings.EncryptConfiguration) — no
          // explicit OnChange here (no double-fire).
          s.ConfigSettings.EncryptConfiguration = value != 0;
          return true;
        case MblcSettingsKey.INITIAL_SORTING:
          if (!Enum.IsDefined (typeof (EInitialSorting), value))
            return false;
          s.DownloadSettings.InitialSorting = (EInitialSorting)value;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.DOWNLOAD_QUALITY:
          if (value is < 0 or > 1) // reduced choices only: 0 = Normal, 1 = High
            return false;
          s.DownloadSettings.DownloadQuality = ((EDownloadQualityReducedChoices)value).ToFullChoices ();
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.EXPORT_TO_AAX:
          // Setter raises OnChange internally (ExportSettings.ExportToAax).
          s.ExportSettings.ExportToAax = value < 0 ? null : value != 0;
          return true;
        default:
          return false;
      }
    }

    internal static bool TryGetString (MblcUserSettings s, MblcSettingsKey key, out string value) {
      value = null;
      switch (key) {
        case MblcSettingsKey.DOWNLOAD_DIR:
          value = s.DownloadSettings.DownloadDirectory;
          return true;
        case MblcSettingsKey.EXPORT_DIR:
          value = s.ExportSettings.ExportDirectory;
          return true;
        default:
          return false;
      }
    }

    internal static bool TrySetString (MblcUserSettings s, MblcSettingsKey key, string value) {
      switch (key) {
        case MblcSettingsKey.DOWNLOAD_DIR:
          s.DownloadSettings.DownloadDirectory = value;
          s.DownloadSettings.OnChange ();
          return true;
        case MblcSettingsKey.EXPORT_DIR:
          // Setter raises OnChange internally (ExportSettings.ExportDirectory).
          s.ExportSettings.ExportDirectory = value;
          return true;
        default:
          return false;
      }
    }
  }
}