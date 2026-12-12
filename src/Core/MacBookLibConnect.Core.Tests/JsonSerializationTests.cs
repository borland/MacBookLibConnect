#nullable disable
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using core.audiamus.aux;
using core.audiamus.aux.ex;
using core.audiamus.booksdb;
using core.audiamus.connect;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

// ---------------------------------------------------------------------------
// Plan Task 7a: the reflection-based JSON helpers are gone; serialization is
// dispatched through source-generated JsonSerializerContexts via the
// JsonSerialization registry. These tests pin the behavior preservation:
// enum-as-string, indentation, comment/trailing-comma-tolerant reads, null
// handling per path (settings path WRITES nulls — its original options had no
// DefaultIgnoreCondition; the JsonExtensions file-helper path OMITS nulls —
// its original Options had WhenWritingNull), round-trips, the loud-failure
// contract for unregistered types, and the module-initializer bootstrap.
//
// The test-local contexts below also prove the registration pattern for types
// OUTSIDE the Core assembly — what the SwiftUI app's settings types will do in
// Task 13/14 (RegisterJsonTypeInfo with their own context).
// ---------------------------------------------------------------------------

[JsonSourceGenerationOptions (
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UseStringEnumConverter = true)]
[JsonSerializable (typeof (TestUserSettings))]
partial class TestUserSettingsContext : JsonSerializerContext { }

[JsonSourceGenerationOptions (
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable (typeof (TestFileSettings))]
partial class TestFileSettingsContext : JsonSerializerContext { }

class TestUserSettings : IUserSettings {
  public string Name { get; set; }
  public int Count { get; set; }
  public EQuality Quality { get; set; }
  public string NullProp { get; set; }
}

class TestFileSettings {
  public string Name { get; set; }
  public string NullProp { get; set; }
}

class UnregisteredSettings {
  public string Name { get; set; }
}

enum EQuality { Low, High }

public class JsonSerializationTests {

  static void EnsureTestRegistrations () {
    JsonSerialization.RegisterJsonTypeInfo (
        typeof (TestUserSettings), TestUserSettingsContext.Default.TestUserSettings);
    JsonSerialization.RegisterJsonTypeInfo (
        typeof (TestFileSettings), TestFileSettingsContext.Default.TestFileSettings);
  }

  [Fact]
  public void ConnectLibSettingsTypes_AreAutoRegistered_ByModuleInitializer () {
    // No explicit wiring: ConnectJsonContext's [ModuleInitializer] registers the
    // settings types on first use of the Core assembly (verified to run under
    // Native AOT by a scratch probe, 2026-12-12). If the bootstrap were broken,
    // ToJsonString would throw NotSupportedException here.
    var settings = new DownloadSettings {
      DownloadQuality = EDownloadQuality.Extreme,
      DownloadDirectory = "/tmp/downloads",
      InitialSorting = EInitialSorting.title_author,
      AutoUpdateLibrary = false,
    };

    string json = settings.ToJsonString ();

    // enum-as-string (original JsonStringEnumConverter semantics), indented,
    // nulls written (the settings path's original options had no
    // DefaultIgnoreCondition).
    // Note: Extreme collapses to High through the original reduced-choices
    // mapping (ToReducedChoices: Extreme->High; ToFullChoices: High->High),
    // so the serialized value is "High" — behavior preserved from the port.
    Assert.Contains ("\"DownloadQuality\": \"High\"", json);
    Assert.Contains ("\"DownloadDirectory\": \"/tmp/downloads\"", json);
    Assert.Contains ("\"InitialSorting\": \"title_author\"", json);
    Assert.Contains ("\"AutoUpdateLibrary\": false", json);
    Assert.Contains ("\"Profile\": null", json);
    Assert.Contains ('\n', json);

    var back = json.FromJsonString<DownloadSettings> ();
    Assert.Equal (EDownloadQuality.High, back.DownloadQuality);
    Assert.Equal ("/tmp/downloads", back.DownloadDirectory);
    Assert.Equal (EInitialSorting.title_author, back.InitialSorting);
    Assert.False (back.AutoUpdateLibrary);
  }

  [Fact]
  public void ExportSettings_NullableBool_IsWritten_SettingsPathHasNoIgnoreNull () {
    var settings = new ExportSettings { ExportDirectory = "/tmp/export" };

    string json = settings.ToJsonString ();

    // Fidelity check: the original JsonSerialization options wrote nulls
    // (no DefaultIgnoreCondition) — the null ExportToAax is present in the
    // output. The JsonExtensions file-helper path does omit nulls (see
    // JsonExtensions_Registered_KeepsOriginalOptionsSemantics).
    Assert.Contains ("\"ExportToAax\": null", json);
    Assert.Contains ("\"ExportDirectory\": \"/tmp/export\"", json);

    var back = json.FromJsonString<ExportSettings> ();
    Assert.Null (back.ExportToAax);
    Assert.Equal ("/tmp/export", back.ExportDirectory);
  }

  [Fact]
  public void ConfigSettings_RoundTrips () {
    var settings = new ConfigSettings { EncryptConfiguration = false };

    string json = settings.ToJsonString ();
    Assert.Contains ("\"EncryptConfiguration\": false", json);

    var back = json.FromJsonString<ConfigSettings> ();
    Assert.False (back.EncryptConfiguration);
  }

  [Fact]
  public void ToJsonFile_FromJsonFile_RoundTrips () {
    string path = Path.Combine (Path.GetTempPath (),
        "mblc_test_dlsettings_" + Guid.NewGuid ().ToString ("N") + ".json");
    try {
      var settings = new DownloadSettings {
        DownloadQuality = EDownloadQuality.Normal,
        DownloadDirectory = "/tmp/d2",
        MultiPartDownload = true,
      };
      settings.ToJsonFile (path);
      Assert.True (File.Exists (path));

      var back = path.FromJsonFile<DownloadSettings> ();
      Assert.Equal (EDownloadQuality.Normal, back.DownloadQuality);
      Assert.Equal ("/tmp/d2", back.DownloadDirectory);
      Assert.True (back.MultiPartDownload);
    } finally {
      File.Delete (path);
    }
  }

  [Fact]
  public void UnregisteredType_Throws_NotSupported () {
    // The reflection path cannot work under Native AOT; the settings-path
    // helpers fail loudly instead (the original threw STJ NotSupportedException
    // for unserializable types, which SettingsManager.Save propagated likewise).
    Assert.Throws<NotSupportedException> (() => new UnregisteredSettings ().ToJsonString ());
    Assert.Throws<NotSupportedException> (() => "{}".FromJsonString<UnregisteredSettings> ());
  }

  [Fact]
  public void ExternalRegistration_Pattern_SettingsPath () {
    // The Task 13/14 pattern: a type outside Core registers its own source-gen
    // context via RegisterJsonTypeInfo; enum-as-string + nulls-written +
    // comment/trailing-comma-tolerant reads follow from the baked options.
    EnsureTestRegistrations ();
    var settings = new TestUserSettings {
      Name = "n", Count = 3, Quality = EQuality.High, NullProp = null };

    string json = settings.ToJsonString ();
    Assert.Contains ("\"Quality\": \"High\"", json);
    Assert.Contains ("\"NullProp\": null", json);
    Assert.Contains ('\n', json);

    var back = json.FromJsonString<TestUserSettings> ();
    Assert.Equal ("n", back.Name);
    Assert.Equal (3, back.Count);
    Assert.Equal (EQuality.High, back.Quality);
    Assert.Null (back.NullProp);

    // Read-side tolerance from the baked options (comment + trailing comma).
    var tolerant = "{ /* comment */ \"Name\": \"tolerated\", \"Quality\": \"Low\", }"
        .FromJsonString<TestUserSettings> ();
    Assert.Equal ("tolerated", tolerant.Name);
    Assert.Equal (EQuality.Low, tolerant.Quality);
  }

  [Fact]
  public void SettingsManager_SaveLoad_RoundTrips () {
    // End-to-end through the ORIGINAL SettingsManager API (unchanged public
    // surface) — the persistence path Task 7a had to make AOT-safe.
    EnsureTestRegistrations ();
    string dir = Path.Combine (Path.GetTempPath (),
        "mblc_test_settings_" + Guid.NewGuid ().ToString ("N"));
    string settingsFile = Path.Combine (dir, "testsettings");
    try {
      // First read: file does not exist -> fresh instance (original behavior).
      var first = SettingsManager.GetUserSettings<TestUserSettings> (settingsFile);
      Assert.NotNull (first);
      Assert.Null (first.Name);

      first.Name = "saved";
      first.Count = 42;
      first.Quality = EQuality.Low;
      Assert.True (first.Save ());

      string file = Path.Combine (dir, "testsettings.json");
      Assert.True (File.Exists (file));
      string json = File.ReadAllText (file);
      Assert.Contains ("\"Name\": \"saved\"", json);
      Assert.Contains ("\"Quality\": \"Low\"", json);   // enum-as-string on disk

      // renew: re-reads from disk through the source-gen dispatch.
      var second = SettingsManager.GetUserSettings<TestUserSettings> (settingsFile, renew: true);
      Assert.Equal ("saved", second.Name);
      Assert.Equal (42, second.Count);
      Assert.Equal (EQuality.Low, second.Quality);
    } finally {
      if (Directory.Exists (dir))
        Directory.Delete (dir, true);
    }
  }

  [Fact]
  public void JsonExtensions_Registered_KeepsOriginalOptionsSemantics () {
    // SerializeToJsonAny/SerializeToJson/DeserializeJson dispatch through the
    // registry; the registering context bakes the original JsonExtensions.Options
    // semantics (ignore-null + indented + string enums + relaxed escaping).
    EnsureTestRegistrations ();
    var settings = new TestFileSettings { Name = "n", NullProp = null };

    string json = settings.SerializeToJsonAny ();
    Assert.NotNull (json);
    Assert.DoesNotContain ("NullProp", json);            // WhenWritingNull
    Assert.Contains ("\"Name\": \"n\"", json);
    Assert.Contains ('\n', json);                        // indented

    string json2 = settings.SerializeToJson ();
    Assert.Equal (json, json2);

    var back = json.DeserializeJson<TestFileSettings> ();
    Assert.Equal ("n", back.Name);
    Assert.Null (back.NullProp);
  }

  [Fact]
  public void JsonExtensions_Unregistered_ReturnsNullDefault () {
    // Behavior change (Task 7a): arbitrary runtime types cannot be source-generated;
    // unregistered -> null/default (the helpers' original catch-and-default
    // contract; their FileExtensions callers already treat null as
    // "nothing written/read").
    Assert.Null (((object) null).SerializeToJsonAny ());
    Assert.Null (new UnregisteredSettings ().SerializeToJsonAny ());
    Assert.Null (new UnregisteredSettings ().SerializeToJson ());
    Assert.Null (Guid.NewGuid ().ToString ().DeserializeJson<UnregisteredSettings> ());
  }
}