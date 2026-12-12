// Ported from src/AuxLib.core/ExtensionsVarious.cs — deviations (plan Task 3):
// 1. ExImage.FindImageFormat: the original used System.Drawing.Bitmap, which throws
//    PlatformNotSupportedException on macOS since .NET 6 and whose package must not enter the port
//    (plan Sections 1.5/1.6). Replaced with magic-byte sniffing of the JPEG (FF D8 FF), PNG
//    (89 50 4E 47 0D 0A 1A 0A), GIF ("GIF87a"/"GIF89a"), BMP ("BM") and TIFF ("II*\0"/"MM\0*")
//    headers, returning the same extension strings (.jpg/.png/.gif/.bmp/.tif; null when
//    unrecognised, as the original did on exception). The `using System.Drawing;` /
//    `using System.Drawing.Imaging;` directives are dropped accordingly (System.Drawing is used
//    nowhere else in this file).
// 2. ExUnc (Windows long-path UNC hack): IsUnc/AsUncIfLong/AsUnc/StripUnc are no-ops on non-Windows
//    via OperatingSystem.IsWindows() guards — IsUnc returns false, the others return the path
//    unchanged — so call sites (AudibleApi.cs, DownloadDecryptJob.cs, AaxExporter.cs, BookLibrary.cs,
//    Tasks 9-10) keep working identically on macOS (plan Sections 1.6/3). Bodies unchanged on Windows.
// 3. JsonExtensions (Task 7a, 2026-12-12 — see the class comment): the reflection-based
//    Options property is removed and all three helpers dispatch through the
//    JsonSerialization source-generated registry (Task 7a pattern). The original Options
//    (JsonSerializerOptions with new JsonStringEnumConverter()) triggered IL3050/IL2026 at
//    Native-AOT publish and cannot be made AOT-clean; it had zero callers in the ported
//    repo. SerializeToJsonAny/SerializeToJson/DeserializeJson keep their names, signatures
//    and catch-and-return-null/default contracts, but now require the runtime type to be
//    registered in the registry (source generation fundamentally cannot cover arbitrary
//    runtime types — see the class comment and file header of JsonSerialization.cs).
// 4. Everything else verbatim.
// Plus "#nullable disable" (solution builds with Nullable=enable); original BOM not carried over.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Web;
using System.Xml;
using static System.Math;

namespace core.audiamus.aux.ex {
  public static class ExtDirInfo {
    public static void Clear (this DirectoryInfo di) {
      foreach (DirectoryInfo dir in di.GetDirectories ()) {
        try {
          dir.Clear ();
          dir.Delete (true);
        } catch (IOException) {
        }
      }
      foreach (FileInfo file in di.GetFiles ()) {
        try {
          file.Delete ();
        } catch (IOException) {
        }
      }
    }
  }


  public static class ExInt {
    public static int Digits (this Int32 n) =>
          n == 0 ? 1 : 1 + (int)Math.Log10 (Math.Abs (n));
    public static int Digits (this UInt32 n) =>
          n == 0 ? 1 : 1 + (int)Math.Log10 (Math.Abs (n));
  }

  public static class ExDouble {
    public static double MinMax (this double value, double min, double max) => 
      Min (Max (value, min), max);
  }

  public static class ExNullable {
    public static bool IsNullOrWhiteSpace (this string s) => string.IsNullOrWhiteSpace (s); 
    public static bool IsNullOrEmpty (this string s) => string.IsNullOrEmpty (s); 
    public static bool IsNullOrEmpty<T> (this IEnumerable<T> e) => e is null || e.Count() == 0; 
    public static bool IsNull (this object o) => o is null;
  }

  public static class ExEnumerable {
    public static void ForEach<T> (this IEnumerable<T> items, Action<T> action) {
      foreach (T item in items)
        action (item);
    }

    public static string ToItemString<T> (
        this IEnumerable<T> items,
        string separator = ", ",
        bool parentheses = false,
        Func<T, string> toString = null
    ) {
      var result = string.Join (separator, items.Select (
          item => item is null
              ? string.Empty
              : toString is null ? item.ToString () : toString (item)));

      return parentheses ? $"({result})" : result;
    }
  }

  public static class ExString {
    public const string SEPARATOR = "; ";
    public const char ELLIPSIS = '…';
    
    public static string FirstEtAl (this IEnumerable<string> values, char separator) =>
      values.firstEtAl ($"{separator} ");
    
    public static string FirstEtAl (this IEnumerable<string> values, string separator = SEPARATOR) =>
      values.firstEtAl (separator);

    public static string Combine (this IEnumerable<string> values, char separator) =>
      values.combine (false, $"{separator} ");
    
    public static string Combine (this IEnumerable<string> values, string separator = SEPARATOR) =>
      values.combine (false, separator);

    public static string Combine (this IEnumerable<string> values, bool newLine) =>
      values.combine (newLine, SEPARATOR);
    
    private static string firstEtAl (this IEnumerable<string> values, string separator) {
      if (values.IsNullOrEmpty())
        return null;
      if (values.Count () > 1)
        return $"{values.First ()}{separator}{ELLIPSIS}";
      else
        return values.First ();
    }

    private static string combine (this IEnumerable<string> values, bool newLine, string separator) {
      if (values is null)
        return null;
      var sb = new StringBuilder ();
      foreach (string v in values) {
        if (string.IsNullOrWhiteSpace (v))
          continue;
        if (sb.Length > 0) {
          sb.Append (separator);
          if (newLine)
            sb.AppendLine ();
        }
        sb.Append (v);
      }
      return sb.ToString ();
    }

    public static string[] SplitTrim (this string value, char separator) => value.SplitTrim (new[] { separator });

    public static string[] SplitTrim (this string value, char[] separators = null) {
      if (string.IsNullOrWhiteSpace (value))
        return new string[0];
      if (separators is null)
        separators = new[] { ',', ';' };

      var values = value.Split (separators);
      values = values.Select (v => v.Trim ()).ToArray ();
      return values;
    }

    static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars ();
    static readonly char[] DoubtfulFileNameChars = {
      '¡', '¢', '£', '¤', '¥', '¦', '§', '¨', '©', 'ª', '«', '¬', '®', '¯', '°', '±',
      '²', '³', '´', 'µ', '¶', '·', '¸', '¹', 'º', '»', '¼', '½', '¾', '¿', '×', '÷',
      '‘', '’', 'ƒ', '„', '…', '†', '‡', 'ˆ', '‰', '‹', '’', '“', '”', '•', '–', '—',
      '˜', '™', '›'
    };

    public static string Prune (this string s, char[] invalid) {
      char[] doubtful = null;
      if (s is null)
        return null;
      if (invalid is null) {
        invalid = InvalidFileNameChars;
        doubtful = DoubtfulFileNameChars;
      }
      StringBuilder sb = new StringBuilder ();
      foreach (char c in s) {
        if (invalid.Contains (c))
          continue;
        //sb.Append (',');
        else if (doubtful?.Contains (c) ?? false)
          continue;
        else
          sb.Append (c);
      }
      return sb.ToString ();
    }

    public static string Prune (this string s) {
      if (s is null)
        return null;
      string pruned = s.Prune (null);
      pruned = pruned.Trim ('.');
      return pruned;
    }

    public static string SubstitUser (this string s) {
      if (s is null)
        return null;
      string userdir = ApplEnv.UserDirectoryRoot;
      if (!s.Contains (userdir))
        return s;
      string userdir1 = userdir.Replace (ApplEnv.UserName, "USER");
      string s1 = s.Replace (userdir, userdir1);
      return s1;
    }

    const int MAXLEN_SHORTSTRING = 40;

    public static string Shorten (this string s, int maxlen = 0) {
      if (s is null)
        return null;
      if (maxlen == 0)
        maxlen = MAXLEN_SHORTSTRING;
      if (maxlen < 0 || s.Length <= maxlen)
        return s;

      int partLen1 = maxlen * 2 / 3;
      int partLen2 = maxlen - partLen1 - 1;

      int p2 = s.Length - partLen2;
      return s.Substring (0, partLen1).Trim() + '…' + s.Substring (p2).Trim();
    }

    /// <summary>
    /// Performs the ROT13 character rotation.
    /// </summary>
    public static string Rot13 (this string value) {
      const int C = 13;
      char[] array = value.ToCharArray ();
      for (int i = 0; i < array.Length; i++) {
        int number = (int)array[i];

        if (number >= 'a' && number <= 'z') {
          if (number > 'm') {
            number -= C;
          } else {
            number += C;
          }
        } else if (number >= 'A' && number <= 'Z') {
          if (number > 'M') {
            number -= C;
          } else {
            number += C;
          }
        }
        array[i] = (char)number;
      }
      return new string (array);
    }
  }

  public static class ExEncoding {
    // TODO implement encoding param
    public static byte[] GetBytes (this string s, Encoding enc = null) => Encoding.ASCII.GetBytes (s);
    public static string GetString (this byte[] bytes, Encoding enc = null) => Encoding.ASCII.GetString (bytes);
  }

  /// <summary>
  /// JSON helpers for the ConnectLib file-helper path (WriteTempJsonFile/WriteJsonFile/
  /// ReadJsonFile etc.) and debug dumps. Task 7a: reflection-based serialization is gone —
  /// all three helpers dispatch through the <see cref="JsonSerialization"/> source-generated
  /// registry (the Task 7a AOT pattern; see JsonSerialization.cs file header). Registered
  /// types keep the original JsonExtensions.Options semantics: indented, comment/trailing-
  /// comma-tolerant reads, string enums, relaxed escaping, and
  /// DefaultIgnoreCondition=WhenWritingNull — the ignore-null and enum/string-enum settings
  /// are baked into the registering context (e.g. a Task 8 ConnectFileJsonContext for
  /// Profile/Configuration; the settings-path ConnectJsonContext deliberately has NO
  /// ignore-null, matching its original options). UNREGISTERED types return null/default —
  /// a deliberate behavior change (the original reflectively serialized any runtime type;
  /// source generation fundamentally cannot cover arbitrary runtime types, and annotating
  /// the object-typed entry points would only relocate IL2070/IL2072 to every caller).
  /// null/default matches these helpers' original catch-and-return-default contract, and
  /// their callers (FileExtensions) already treat null as "nothing written/read". This is
  /// the debug/dump + file-helper path — NOT the SettingsManager persistence path, which
  /// throws NotSupportedException loudly for unregistered types (JsonSerialization).
  /// </summary>
  public static class JsonExtensions {

    public static string SerializeToJsonAny (this object any) {
      // Original: JsonSerializer.Serialize (any, any.GetType (), Options), catch -> null.
      // (null input hit a NullReferenceException on any.GetType () -> caught -> null.)
      if (any is null)
        return null;
      try {
        if (!JsonSerialization.TryGetTypeInfo (any.GetType (), out var typeInfo))
          return null;
        return serialize (any, typeInfo);
      } catch (Exception) {
        return null;
      }
    }


    public static string SerializeToJson<T> (this T value) {
      // Original: JsonSerializer.Serialize (value, typeof(T), Options), catch -> null.
      try {
        if (!JsonSerialization.TryGetTypeInfo (typeof (T), out var typeInfo))
          return null;
        return serialize (value, typeInfo);
      } catch (Exception) {
        return null;
      }
    }

    public static T DeserializeJson<T> (this string json) {
      // Original: JsonSerializer.Deserialize<T> (json, Options), catch -> default.
      try {
        if (!JsonSerialization.TryGetTypeInfo (typeof (T), out var typeInfo))
          return default (T);
        return JsonSerializer.Deserialize (json, (JsonTypeInfo<T>) typeInfo);
      } catch (Exception) {
        return default (T);
      }
    }

    // Writer-based source-generated serialize: indentation + relaxed escaping via
    // JsonWriterOptions (the original Options had both; neither can be baked into a
    // [JsonSourceGenerationOptions] context — see JsonSerialization.cs header).
    private static string serialize (object value, JsonTypeInfo typeInfo) {
      using var buffer = new MemoryStream ();
      using (var writer = new Utf8JsonWriter (buffer, new JsonWriterOptions {
          Indented = true,
          Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
        JsonSerializer.Serialize (writer, value, typeInfo);
      }
      return Encoding.UTF8.GetString (buffer.ToArray ());
    }
  }

  public static class ExTimeSpan {
    public static string ToStringHMS (this TimeSpan value) {
      string sgn = value < TimeSpan.Zero ? "-" : string.Empty;
      int hours = Abs (value.Days) * 24 + Abs (value.Hours);
      return $"{sgn}{Abs (hours):D2}:{Abs (value.Minutes):D2}:{Abs (value.Seconds):D2}";
    }
    public static string ToStringHMSm (this TimeSpan value) => $"{value.ToStringHMS ()}.{Abs (value.Milliseconds):D3}";
  }

  public static class ExDateTime {
    public static DateTime RoundDown (this DateTime date, TimeSpan span) {
      long ticks = date.Ticks / span.Ticks;
      return new DateTime (ticks * span.Ticks, date.Kind);
    }
    public static DateTime RoundUp (this DateTime date, TimeSpan span) {
      long ticks = (date.Ticks + span.Ticks - 1) / span.Ticks;
      return new DateTime (ticks * span.Ticks, date.Kind);
    }

    public static string ToXmlTime (this DateTime dt) =>
      XmlConvert.ToString (dt, XmlDateTimeSerializationMode.Utc);

    public static DateTime FromXmlTime (this string s) =>
      XmlConvert.ToDateTime (s, XmlDateTimeSerializationMode.Utc);
  }

  public static class ExUnc {
    private const string UNC = @"UNC\";
    private const string UNC_PFX = @"\\?\";
    private const string UNC_NET = UNC_PFX + UNC;

    // Plan Task 3: Windows long-path UNC hack — no-op on non-Windows (see file header).
    public static bool IsUnc (this string path) {
      if (!OperatingSystem.IsWindows ())
        return false;
      string root = Path.GetPathRoot (path);

      if (root.StartsWith (UNC_PFX))
        return true;

      return false;
    }

    public static string AsUncIfLong (this string path) {
      if (!OperatingSystem.IsWindows ())
        return path;
      if (path.IsUnc ())
        return path;
      path = Path.GetFullPath (path);
      if (path.Length < 250)
        return path;
      return path.AsUnc ();
    }

    public static string AsUnc (this string path) {
      if (!OperatingSystem.IsWindows ())
        return path;
      if (path.IsUnc ())
        return path;
      else {
        string root = Path.GetPathRoot (path);

        if (root.StartsWith (@"\\")) {
          string s = path.Substring (2);
          return UNC_NET + s;
        } else
          return UNC_PFX + path;
      }
    }

    public static string StripUnc (this string path) {
      if (!OperatingSystem.IsWindows ())
        return path;
      if (!path.IsUnc ())
        return path;
      else {
        string root = Path.GetPathRoot (path);

        if (root.StartsWith (UNC_NET)) {
          string s = path.Substring (UNC_NET.Length);
          return @"\\" + s;
        } else
          return path.Substring (UNC_PFX.Length);
      }
    }
  }

  public static class ExHex {
    public static byte[] HexStringToBytes (this string hex) {
      int NumberChars = hex.Length;
      byte[] bytes = new byte[NumberChars / 2];
      for (int i = 0; i < NumberChars; i += 2)
        bytes[i / 2] = Convert.ToByte (hex.Substring (i, 2), 16);
      return bytes;
    }

    public static string BytesToHexString (this byte[] ba) {
      if (ba is null)
        return null;
      return BitConverter.ToString (ba).Replace ("-", "").ToLower ();
    }
  }

  public static class ExFile {
    private static readonly TimeSpan ONE_MS = TimeSpan.FromMilliseconds (1);

    public static string GetUniqueTimeBasedFilename (this string path, bool alwaysUseSpaceSep = false) {
      const char SPC = ' ';
      const char DSH = '-';

      string dir = Path.GetDirectoryName (path);
      string filnamstub = Path.GetFileNameWithoutExtension (path);
      string ext = Path.GetExtension (path);
      
      char c = (alwaysUseSpaceSep || filnamstub.Contains (SPC)) ? SPC : DSH;
      string fmt1 = $"{c}yyyy_MM_dd{c}HH_mm_ss";
      string fmt2 = $"{fmt1}_fff";
      string fmt = fmt1;

      string result;

      DateTime timestamp = DateTime.Now;
      while (true) {
        string sTimestamp = timestamp.ToString (fmt);
        result = Path.Combine (dir, filnamstub + sTimestamp + ext);
        if (!File.Exists (result))
          break;
        timestamp += ONE_MS;
        fmt = fmt2;
      }

      return result;
    }
  }
  public static class ExBase64 {
    public static string ToBase64StringTrimmed (this byte [] bytes) =>
      bytes.ToBase64String ().TrimBase64String ();

    public static string ToBase64String (this byte [] bytes) => 
      Convert.ToBase64String (bytes);
   
    public static string ToUrlBase64String (this byte[] bytes) =>
      bytes.ToBase64StringTrimmed ().Replace ('+', '-').Replace ('/', '_');
        
    public static string TrimBase64String (this string s) =>
      s.TrimEnd ('=');

    public static byte[] FromBase64String (this string s) {
      s = s.Trim ();
      int n = s.Length % 4;
      string padded = n switch {
        2 => s + "==",
        3 => s + "=",
        _ => s,
      };
      try {
        return Convert.FromBase64String (padded);
      } catch (Exception) {
        return null;
      }
    }

    public static byte[] FromUrlBase64String (this string s) =>
      s.Replace ('_', '/').Replace ('-', '+').FromBase64String ();

  }

  public static class ExImage {
    // Plan Task 3: original used System.Drawing.Bitmap (unusable on macOS, package dropped —
    // see file header). Magic-byte sniffing of the same five formats, same return values.
    public static string FindImageFormat (this byte[] bytes) {
      if (bytes is null || bytes.Length == 0)
        return null;
      // BMP: "BM" (2-byte magic checked first so truncated headers still sniff)
      if (bytes.Length >= 2 && bytes[0] == 'B' && bytes[1] == 'M')
        return ".bmp";
      if (bytes.Length < 4)
        return null;
      // JPEG: FF D8 FF
      if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        return ".jpg";
      // PNG: 89 50 4E 47 0D 0A 1A 0A
      if (bytes.Length >= 8
          && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
          && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        return ".png";
      // GIF: "GIF87a" / "GIF89a"
      if (bytes.Length >= 6
          && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F'
          && bytes[3] == '8' && (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a')
        return ".gif";
      // TIFF: "II*\0" (little-endian) or "MM\0*" (big-endian)
      if ((bytes[0] == 'I' && bytes[1] == 'I' && bytes[2] == 0x2A && bytes[3] == 0x00)
          || (bytes[0] == 'M' && bytes[1] == 'M' && bytes[2] == 0x00 && bytes[3] == 0x2A))
        return ".tif";
      return null;
    }

  }

  public static class ExList {
    public static void StableSort<T> (this List<T> list, IComparer<T> comparer) {
      var pairs = list.Select ((value, index) => Tuple.Create (value, index)).ToList ();
      pairs.Sort ((x, y) => {
        int result = comparer.Compare (x.Item1, y.Item1);
        return result != 0 ? result : x.Item2 - y.Item2;
      });
      list.Clear ();
      list.AddRange (pairs.Select (key => key.Item1));
    }
  }

  public static class ExException {
    public static string Summary (this Exception exc, bool withCRLF = false) =>
      $"{exc.GetType ().Name}:{(withCRLF ? Environment.NewLine : " ")}\"{exc.Message.SubstitUser()}\"";
  }

  public static class ExType {
    public static string PrettyName (this Type type, int? level = null, bool fullName = false) {
      int nargs = type.GetGenericArguments ().Length;
      if (nargs == 0 || (level.HasValue && nargs > level.Value))
        return typeName ();
      var genericArguments = type.GetGenericArguments ();
      var typeDefinition = type.Name;
      int idx = typeDefinition.IndexOf ("`");
      if (idx < 0)
        return typeName ();
      var unmangledName = typeDefinition.Substring (0, idx);
      return unmangledName + $"<{string.Join (",", genericArguments.Select (t => t.PrettyName(1)))}>";

      string typeName () => fullName ? type.FullName : type.Name;

    }
  }
}
