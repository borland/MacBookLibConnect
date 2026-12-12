// Ported from src/Audible.json.core/Serialization.cs — deviations (plan Task 2):
// 1. Reflection-based metadata construction (JsonSerializer.Serialize(this, typeof(T),
//    JsonExtensions.Options) / JsonSerializer.Deserialize<T>) is replaced with
//    source-generated JsonTypeInfo from the new AudibleJsonContext below (Native-AOT
//    requirement, plan Sections 1.5/2.2). Option semantics are unchanged; each setting
//    of the original core.audiamus.aux.ex.JsonExtensions.Options now lives in one of:
//      - [JsonSourceGenerationOptions] on AudibleJsonContext (baked into the context's
//        options, used by the JsonTypeInfo-based calls): ReadCommentHandling=Skip,
//        AllowTrailingCommas, UseStringEnumConverter, DefaultIgnoreCondition=
//        WhenWritingNull, WriteIndented (the latter also mirrored on the writer below);
//      - JsonWriterOptions in Serialize(): Indented=true and the relaxed Encoder
//        (JavaScriptEncoder.UnsafeRelaxedJsonEscaping) — [JsonSourceGenerationOptions]
//        has no Encoder property (verified against the net11.0 System.Text.Json ref
//        assembly, 2026-12-12), and net11 has no Serialize/Deserialize overload taking
//        both a JsonTypeInfo and a JsonSerializerOptions, so writer-level settings must
//        go through JsonWriterOptions.
//    The public API of Serialization<T> (instance Serialize(), static
//    Deserialize(string) with catch-log-return-default) is unchanged, so all original
//    call sites (AudibleApi.cs, Authorize.cs, AaxExporter.cs) keep working without
//    modification.
// 2. The original's AuxLib dependencies are NOT pulled forward (kept minimal per the
//    Task 2 brief): the catch-block logging call (Logging.Log + ExException.Summary,
//    AuxLib.core) is deferred until Task 3 ports AuxLib.core. Default behavior is
//    unchanged: Logging.Level defaults to -1, so the original level-1 message was only
//    emitted when logging was explicitly enabled.
//    >>> TASK 3: restore the logging call in Deserialize's catch block (see below). <<<
// 3. `#nullable disable` added because the original predates nullable annotations
//    (the ported solution builds with Nullable=enable).
#nullable disable
using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace core.audiamus.adb.json {

  /// <summary>
  /// Source-generated JSON metadata for all Audible API DTOs (replaces the original
  /// reflection-based metadata construction; see file header). The generated
  /// <see cref="JsonSerializerContext.Default"/> instance and its per-type
  /// <c>JsonTypeInfo&lt;T&gt;</c> properties are AOT/trim-safe. The baked-in options
  /// (see <see cref="JsonSerializerContext.GeneratedSerializerOptions"/>) mirror the
  /// original core.audiamus.aux.ex.JsonExtensions.Options for everything
  /// [JsonSourceGenerationOptions] can express; the relaxed encoder and indentation are
  /// supplied per-call via <see cref="JsonWriterOptions"/> in
  /// <see cref="Serialization{T}.Serialize"/>.
  /// </summary>
  [JsonSourceGenerationOptions (
      WriteIndented = true,
      ReadCommentHandling = JsonCommentHandling.Skip,
      AllowTrailingCommas = true,
      UseStringEnumConverter = true,
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
  [JsonSerializable (typeof (LibraryResponse))]
  [JsonSerializable (typeof (ProductResponse))]
  [JsonSerializable (typeof (SimsBySeriesResponse))]
  [JsonSerializable (typeof (LicenseResponse))]
  [JsonSerializable (typeof (MetadataContainer))]
  [JsonSerializable (typeof (RegistrationResponse))]
  [JsonSerializable (typeof (Voucher))]
  public partial class AudibleJsonContext : JsonSerializerContext {

    // Compile-time registry mapping each Serialization<T> closed type to its
    // source-generated JsonTypeInfo. Uses only typeof comparisons and casts (no
    // reflection), so it is Native-AOT/trim-safe. Any new Serialization<T> subclass
    // must be registered here AND in the [JsonSerializable] list above.
    internal static JsonTypeInfo<T> TypeInfoFor<T> () {
      if (typeof (T) == typeof (LibraryResponse)) return (JsonTypeInfo<T>) (object) Default.LibraryResponse;
      if (typeof (T) == typeof (ProductResponse)) return (JsonTypeInfo<T>) (object) Default.ProductResponse;
      if (typeof (T) == typeof (SimsBySeriesResponse)) return (JsonTypeInfo<T>) (object) Default.SimsBySeriesResponse;
      if (typeof (T) == typeof (LicenseResponse)) return (JsonTypeInfo<T>) (object) Default.LicenseResponse;
      if (typeof (T) == typeof (MetadataContainer)) return (JsonTypeInfo<T>) (object) Default.MetadataContainer;
      if (typeof (T) == typeof (RegistrationResponse)) return (JsonTypeInfo<T>) (object) Default.RegistrationResponse;
      if (typeof (T) == typeof (Voucher)) return (JsonTypeInfo<T>) (object) Default.Voucher;
      throw new NotSupportedException (
          $"No source-generated JsonTypeInfo registered for '{typeof (T)}'; " +
          $"add it to AudibleJsonContext ([JsonSerializable] + TypeInfoFor).");
    }
  }

  public abstract class Serialization<T> {

    public string Serialize () {
      // Original: JsonSerializer.Serialize (this, typeof(T), JsonExtensions.Options).
      // Writer-based source-generated overload: indentation + relaxed escaping via
      // JsonWriterOptions; metadata + baked-in write settings (ignore-null, string
      // enums) via the JsonTypeInfo.
      using var buffer = new MemoryStream ();
      using (var writer = new Utf8JsonWriter (buffer, new JsonWriterOptions {
          Indented = true,
          Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
        JsonSerializer.Serialize (writer, this, AudibleJsonContext.TypeInfoFor<T> ());
      }
      return Encoding.UTF8.GetString (buffer.ToArray ());
    }

    public static T Deserialize (string json) {
      try {
        // Original: JsonSerializer.Deserialize<T> (json, JsonExtensions.Options).
        // Read-side semantics (comment/trailing-comma tolerance, case-sensitive names,
        // string enums) come from the options baked into the source-generated context.
        return JsonSerializer.Deserialize<T> (json, AudibleJsonContext.TypeInfoFor<T> ());
      } catch (Exception) {
        // Original line (requires AuxLib, ported in Task 3 — restore there):
        //   Logging.Log (1, typeof (Serialization<T>), () => exc.Summary ());
        // with `catch (Exception exc)` instead of `catch (Exception)`.
        return default;
      }
    }
  }
}