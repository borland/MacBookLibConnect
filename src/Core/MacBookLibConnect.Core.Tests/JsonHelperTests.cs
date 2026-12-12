// Plan Task 12 — fidelity tests for the ConnectLib JSON helpers (checklist:
// "CompactJson/ValidateJson/ExtractJsonStructure"). Ported verbatim from
// src/Connect.lib.core/ExtensionsVarious.cs (JsonExtensions + JsonExtractor classes;
// verified identical bodies): CompactJson strips whitespace OUTSIDE strings only (the regex
// captures quoted strings — including \" escapes — and replaces everything else), ValidateJson
// is the JsonDocument.Parse contract (null -> false), ExtractJsonStructure rewrites every
// string value to "string N chars" keeping the rest of the tree, and returns null (after a
// level-1 log, which is dropped at the default Logging.Level of -1) on invalid input.
using System.Text.Json;
using core.audiamus.connect.ex;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class JsonHelperTests {

  [Fact]
  public void CompactJson_StripsWhitespaceOutsideStrings_KeepsItInside () {
    // input (real text): newline-indented object with a double space inside one string value
    // and an escaped-quote string containing spaces
    const string json = "{\n  \"title\": \"Test  Book\",\n  \"q\": \"say \\\"hi\\\"  now\",\n  \"n\": 1\n}";

    string compact = json.CompactJson ();

    Assert.Equal ("{\"title\":\"Test  Book\",\"q\":\"say \\\"hi\\\"  now\",\"n\":1}", compact);
    Assert.True (compact.ValidateJson ());
  }

  [Fact]
  public void ValidateJson_JsonDocumentParseContract () {
    Assert.True ("{\"a\":1}".ValidateJson ());
    Assert.True ("[1, 2, 3]".ValidateJson ());
    Assert.True ("\"just a string\"".ValidateJson ()); // JsonDocument.Parse accepts a top-level scalar

    Assert.False ("{a:1}".ValidateJson ());          // unquoted key — invalid
    Assert.False ("{\"a\":1".ValidateJson ());      // truncated
    Assert.False (((string) null!).ValidateJson ()); // explicit null contract
    Assert.False (string.Empty.ValidateJson ());    // empty input — Parse throws
  }

  [Fact]
  public void ExtractJsonStructure_ReplacesStringValues_KeepsEverythingElse () {
    // NOTE the fixture shape: arrays must contain OBJECTS only (see the next test for why —
    // that is the original's actual behavior, kept verbatim by the port).
    const string json = "{\"name\":\"Test Book\",\"count\":3,\"ok\":true,\"ratio\":0.5,"
        + "\"nothing\":null,\"nested\":{\"items\":[{\"id\":\"a\",\"note\":\"bb\"}]}}";

    string extracted = json.ExtractJsonStructure ();

    Assert.NotNull (extracted);
    Assert.Contains ('\n', extracted); // WriterOptions.Indented = true (original)

    // re-parse and check the transformation semantically (exact writer spacing is an
    // implementation detail; the string->"string N chars" replacement is the contract)
    JsonDocument doc = JsonDocument.Parse (extracted);
    JsonElement root = doc.RootElement;
    Assert.Equal ("string 9 chars", root.GetProperty ("name").GetString ());
    Assert.Equal (3, root.GetProperty ("count").GetInt32 ());
    Assert.True (root.GetProperty ("ok").GetBoolean ());
    Assert.Equal (0.5, root.GetProperty ("ratio").GetDouble ());
    Assert.Equal (JsonValueKind.Null, root.GetProperty ("nothing").ValueKind);

    JsonElement items = root.GetProperty ("nested").GetProperty ("items");
    Assert.Equal (1, items.GetArrayLength ());
    Assert.Equal ("string 1 chars", items [0].GetProperty ("id").GetString ());
    Assert.Equal ("string 2 chars", items [0].GetProperty ("note").GetString ());

    // a top-level array of OBJECTS works too (parseArray/parseObject handle the null key)
    string arr = "[{\"a\":\"x\"},{\"a\":\"y\"}]".ExtractJsonStructure ();
    Assert.NotNull (arr);
    JsonDocument arrDoc = JsonDocument.Parse (arr);
    Assert.Equal ("string 1 chars", arrDoc.RootElement [0].GetProperty ("a").GetString ());
  }

  [Fact]
  public void ExtractJsonStructure_ArrayOfScalars_ReturnsNull_UPSTREAM_LIMITATION_KEPT_VERBATIM () {
    // ACTUAL behavior of BOTH the original (src/Connect.lib.core/ExtensionsVarious.cs
    // JsonExtractor.parseArray — array elements are parsed with a NULL key, and
    // Utf8JsonWriter.WriteString/WriteNumber/WriteBoolean/WriteNull throw ArgumentNullException
    // on a null property name) and the verbatim port: any JSON containing an array of scalar
    // values (or nulls) fails inside the try, is caught, and returns null. The sole caller
    // (Authorize.cs updateProfile, Logging.Level >= 3 debug dump) tolerates the null
    // (`if (jsonCleaned is not null)` — the "(cleared)" temp file is simply not written).
    // Pinned here so the port's fidelity is explicit; do NOT "fix" the port to make scalars
    // work — that would deviate from the original's observable behavior.
    Assert.Null ("{\"items\":[\"a\",\"bb\"]}".ExtractJsonStructure ()); // array of strings
    Assert.Null ("{\"nums\":[1,2]}".ExtractJsonStructure ());           // array of numbers
    Assert.Null ("{\"flags\":[null]}".ExtractJsonStructure ());         // array with null
    Assert.Null ("[\"scalar\"]".ExtractJsonStructure ());               // top-level array of strings
  }

  [Fact]
  public void ExtractJsonStructure_InvalidJson_ReturnsNull () {
    // catch-and-null contract (original logs at level 1 via Logging.Log and returns null;
    // tests run at the default Logging.Level = -1, so nothing is written anywhere)
    Assert.Null ("{ not json".ExtractJsonStructure ());
  }
}