// Ported from src/AuxLib.core/JsonSerialization.cs — deviations (plan Task 7a, 2026-12-12):
// 1. The reflection-based __jsonSerializerOptions (JsonSerializerOptions with
//    new JsonStringEnumConverter()) is REMOVED: reflection-based System.Text.Json
//    (Serialize<T>/SerializeAsync<T>/Deserialize<T>/DeserializeAsync<T> with options, and
//    the non-generic JsonStringEnumConverter) is not Native-AOT-clean — the Task 17 Verify
//    gate found 9 IL2026/IL3050 warnings here. The same option semantics now live in
//    source-generated JsonSerializerContexts: each helper resolves a JsonTypeInfo<T> for T
//    from the registry below and calls the trim-safe JsonTypeInfo overloads (the Task 2
//    AudibleJsonContext precedent). Enum-as-string comes from UseStringEnumConverter baked
//    into each registering context ([JsonSourceGenerationOptions]); indentation and the
//    relaxed JavaScriptEncoder come from JsonWriterOptions at the write call sites — the
//    stream SerializeAsync overload cannot carry an Encoder ([JsonSourceGenerationOptions]
//    has no Encoder property, verified Task 2 and re-verified 2026-12-12), so writes go
//    through Utf8JsonWriter exactly as in AudibleJson/Serialization.cs.
// 2. Dispatch registry (the Task 7a AOT pattern): the type-owning layer registers its
//    source-generated JsonTypeInfo per type via RegisterJsonTypeInfo (public — external
//    layers such as the SwiftUI app's settings types in Task 13/14 use it with their own
//    context). ConnectLib/ConnectJsonContext.RegisterAll() registers the settings types
//    (ConfigSettings/DownloadSettings/ExportSettings) and is invoked from a
//    [ModuleInitializer] — verified 2026-12-12 to run under Native AOT, so no explicit
//    wiring is needed. JsonExtensions (AuxLib/ExtensionsVarious.cs) dispatches through the
//    same registry for SerializeToJsonAny/SerializeToJson/DeserializeJson.
//    Behavior change: ToJsonString/ToJsonFile/FromJsonString/FromJsonFile now throw
//    NotSupportedException for unregistered types instead of reflectively serializing
//    anything (loud failure — the reflection path cannot work under AOT; the original threw
//    STJ NotSupportedException for unserializable types, which SettingsManager.Save
//    propagated likewise). Note: a settings type reached through an interface-typed generic
//    argument (e.g. IDownloadSettings.Save()) is NOT in the registry by its interface type —
//    callers must use the concrete settings type, as the original GUI callers did.
// 3. Public API (ToJsonString<T>/ToJsonFile<T>/FromJsonString<T>/FromJsonFile<T>, extension
//    style) and the Task.Run+Wait file structure are unchanged; write/read semantics
//    preserved: indented, comment/trailing-comma-tolerant reads, string enums, relaxed
//    escaping, and nulls WRITTEN (this path's original options had no DefaultIgnoreCondition
//    — the JsonExtensions Options property, which did have WhenWritingNull, is the separate
//    file-helper path; see ExtensionsVarious.cs).
// Plus "#nullable disable"; original BOM not carried over.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;

namespace core.audiamus.aux {
  public static class JsonSerialization {

    // Task 7a: Type -> source-generated JsonTypeInfo registry (the AOT dispatch pattern).
    static readonly Dictionary<Type, JsonTypeInfo> __typeInfoRegistry = new Dictionary<Type, JsonTypeInfo> ();
    static readonly object __registryLock = new object ();

    /// <summary>
    /// Registers the source-generated <see cref="JsonTypeInfo"/> for <paramref name="type"/>,
    /// enabling the JsonSerialization/JsonExtensions JSON helpers for that type under
    /// Native AOT. Idempotent; see ConnectJsonContext.RegisterAll (ConnectLib) for the
    /// reference implementation of this pattern.
    /// </summary>
    public static void RegisterJsonTypeInfo (Type type, JsonTypeInfo typeInfo) {
      lock (__registryLock)
        __typeInfoRegistry[type] = typeInfo;
    }

    /// <summary>
    /// Looks up the registered source-generated JsonTypeInfo for <paramref name="type"/>.
    /// </summary>
    public static bool TryGetTypeInfo (Type type, out JsonTypeInfo typeInfo) {
      lock (__registryLock)
        return __typeInfoRegistry.TryGetValue (type, out typeInfo);
    }

    static JsonTypeInfo TypeInfoFor (Type type) =>
        TryGetTypeInfo (type, out var typeInfo) ? typeInfo
        : throw new NotSupportedException (
            $"No source-generated JsonTypeInfo registered for '{type}'. Register it via " +
            "JsonSerialization.RegisterJsonTypeInfo (see ConnectJsonContext.RegisterAll for " +
            "the Task 7a pattern) — reflection-based JsonSerializer is not available under " +
            "Native AOT.");

    static JsonTypeInfo<T> TypeInfoFor<T> (Type type) => (JsonTypeInfo<T>) TypeInfoFor (type);

    public static string ToJsonString<T> (this T obj) {
      // Original: JsonSerializer.Serialize<T> (obj, __jsonSerializerOptions).
      // Writer-based source-generated overload: indentation + relaxed escaping via
      // JsonWriterOptions; metadata + baked-in settings (string enums) via the JsonTypeInfo.
      var typeInfo = TypeInfoFor<T> (typeof (T));
      using var buffer = new MemoryStream ();
      using (var writer = new Utf8JsonWriter (buffer, new JsonWriterOptions {
          Indented = true,
          Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
        JsonSerializer.Serialize (writer, obj, typeInfo);
      }
      return Encoding.UTF8.GetString (buffer.ToArray ());
    }

    public static void ToJsonFile<T> (this T obj, string path) {
      // Original: Task.Run (async () => await JsonSerializer.SerializeAsync (fs, obj,
      // __jsonSerializerOptions)); task.Wait (). The stream SerializeAsync overload cannot
      // carry the relaxed Encoder (writer-level setting; see file header), so the same
      // Task.Run+Wait structure now wraps a writer-based source-generated serialize —
      // identical file content.
      var typeInfo = TypeInfoFor<T> (typeof (T));
      using var fs = new FileStream (path, FileMode.Create);
      var task = Task.Run (() => {
        using var writer = new Utf8JsonWriter (fs, new JsonWriterOptions {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        JsonSerializer.Serialize (writer, obj, typeInfo);
      });
      task.Wait ();
    }

    public static T FromJsonString<T> (this string json) {
      // Original: JsonSerializer.Deserialize<T> (json, __jsonSerializerOptions).
      // Read-side semantics (comment/trailing-comma tolerance, case-sensitive names,
      // string enums) come from the options baked into the source-generated context.
      return JsonSerializer.Deserialize (json, TypeInfoFor<T> (typeof (T)));
    }

    public static T FromJsonFile<T> (this string path) {
      // Original: Task.Run (async () => await JsonSerializer.DeserializeAsync<T> (fs,
      // __jsonSerializerOptions)); task.Result. Structure kept; only the metadata source
      // changed (JsonTypeInfo instead of reflection options).
      var typeInfo = TypeInfoFor<T> (typeof (T));
      using var fs = new FileStream (path, FileMode.Open, FileAccess.Read);
      Task<T> task = Task.Run (async () => await JsonSerializer.DeserializeAsync (fs, typeInfo));
      return task.Result;
    }

  }
}