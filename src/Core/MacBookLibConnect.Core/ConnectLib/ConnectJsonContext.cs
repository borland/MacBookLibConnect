// New file (plan Task 7a, 2026-12-12) — no original counterpart; follows the Task 2
// AudibleJsonContext precedent (AudibleJson/Serialization.cs). Source-generated JSON
// metadata for the ConnectLib settings types persisted through AuxLib's
// SettingsManager/JsonSerialization path, plus the Task 7a AOT dispatch registration.
//
// THE TASK 7a PATTERN (how later tasks plug types into AOT-safe JSON):
//  1. Add the type to the [JsonSerializable] list below (settings-path types persisted via
//     SettingsManager/JsonSerialization) — or to a sibling context for the FileExtensions/
//     SerializeToJsonAny path (see "Task 8" below).
//  2. Add a registration line to RegisterAll().
//  3. Done. The [ModuleInitializer] below runs RegisterAll() on first use of the Core
//     assembly — verified 2026-12-12 to run under Native AOT — so the JsonSerialization/
//     JsonExtensions helpers resolve the type with no extra wiring anywhere. Unregistered
//     types throw NotSupportedException (JsonSerialization path) or return null/default
//     (JsonExtensions path). Types outside this assembly (e.g. the SwiftUI app's own
//     settings types, Task 13/14) register via JsonSerialization.RegisterJsonTypeInfo with
//     their own JsonSerializerContext — same pattern, no module initializer needed there.
//
// Option semantics: this context mirrors the ORIGINAL AuxLib JsonSerialization
// __jsonSerializerOptions (the SettingsManager persistence path): WriteIndented,
// ReadCommentHandling.Skip, AllowTrailingCommas, UseStringEnumConverter — and deliberately
// NO DefaultIgnoreCondition (nulls are written; that path's original options had none).
// The relaxed JavaScriptEncoder cannot be baked into a context ([JsonSourceGenerationOptions]
// has no Encoder property — verified Task 2, re-verified 2026-12-12), so the write call
// sites supply it via JsonWriterOptions (JsonSerialization.cs does).
//
// Task 8 (Profile.cs / Configuration): the profiles-list persistence (Configuration.json —
// written via ConnectLib FileExtensions.WriteJsonFileAsync -> JsonExtensions.SerializeToJsonAny,
// read via ReadJsonFileAsync -> DeserializeJson<T>, plus the encrypt/decrypt paths'
// JsonSerializer.Serialize (configuration.Profiles) / Deserialize<List<Profile>>) originally
// used reflection-based System.Text.Json. The plan's Task 8 AOT note forbids introducing
// reflection-based calls; route everything through this dispatch. Note the TWO original option
// sets: the Configuration.json file path (WriteJsonFileAsync/ReadJsonFileAsync) used
// JsonExtensions.Options (WhenWritingNull + string enums + indented + comment-tolerant), while
// the encrypt/decrypt blob paths (Profile.cs:280/:293 — JsonSerializer.Serialize
// (configuration.Profiles) / Deserialize<List<Profile>>(json), no options argument) used
// DEFAULT options. The blob is machine-internal (encrypt -> decrypt round-trip on the same
// machine), so any registered context round-trips it identically; for blob byte-fidelity,
// give List<Profile>/Profile a default-options sibling context and use its JsonTypeInfo
// explicitly at those two call sites (the registry dispatch only serves the generic helpers).
// To preserve the original
// Configuration.json file shape EXACTLY (that path's options — JsonExtensions.Options — also
// had DefaultIgnoreCondition=WhenWritingNull), create a sibling context here (e.g.
// ConnectFileJsonContext) with WhenWritingNull + its own [JsonSerializable] entries for
// Profile/Configuration/SerializableConfig + RegisterAll registrations (an options-only
// context with no [JsonSerializable] types does NOT compile — verified 2026-12-12 — so the
// sibling must be created together with its first type). Alternatively register the Task 8
// types in THIS context: round-trip is identical, but the file would additionally contain
// explicit nulls — a fidelity trade-off to decide in Task 8. Do NOT suppress IL2xxx/IL3xxx
// for persistence types; source generation is the sanctioned route.
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using core.audiamus.aux;

namespace core.audiamus.connect {

  /// <summary>
  /// Source-generated JSON metadata for the ConnectLib settings types (Task 7a).
  /// See the file header for the dispatch pattern and the Task 8 instructions.
  /// </summary>
  [JsonSourceGenerationOptions (
      WriteIndented = true,
      ReadCommentHandling = JsonCommentHandling.Skip,
      AllowTrailingCommas = true,
      UseStringEnumConverter = true)]
  [JsonSerializable (typeof (ConfigSettings))]
  [JsonSerializable (typeof (DownloadSettings))]
  [JsonSerializable (typeof (ExportSettings))]
  public partial class ConnectJsonContext : JsonSerializerContext {

    /// <summary>
    /// Registers all ConnectLib settings types in the JsonSerialization dispatch registry
    /// (AuxLib). Called by the module initializer below on first use of the Core assembly;
    /// idempotent, safe to call again from an application startup hook if desired.
    /// </summary>
    public static void RegisterAll () {
      JsonSerialization.RegisterJsonTypeInfo (typeof (ConfigSettings), Default.ConfigSettings);
      JsonSerialization.RegisterJsonTypeInfo (typeof (DownloadSettings), Default.DownloadSettings);
      JsonSerialization.RegisterJsonTypeInfo (typeof (ExportSettings), Default.ExportSettings);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage (
        "Microsoft.Performance", "CA2255",
        Justification = "Task 7a dispatch bootstrap: this library-internal module initializer registers the source-generated JSON type dispatch (see file header); verified to run under Native AOT. CA2255's 'application code only' guidance does not cover the Task 7a pattern, which Task 8 reuses.")]
    [ModuleInitializer]
    internal static void RegisterOnAssemblyLoad () => RegisterAll ();
  }
}