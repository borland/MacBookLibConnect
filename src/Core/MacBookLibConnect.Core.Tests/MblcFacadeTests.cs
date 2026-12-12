// Plan Task 11 — focused facade-helper tests for the C-ABI interop layer (plan Section 2.3).
// Pure helpers only — no mblc_init, no database, no network. Covers the parts of the ABI
// contract that macos/Interop/include/mblc.h asserts on the C side (_Static_assert struct
// sizes, enum values), the status-mapping rules (faithful to the original NewProfileForm /
// RemoveProfileAsync semantics), the settings-key map, and the convert-selection rule
// (the original getDownloadConversions behaviour). Internal visibility via the assembly's
// InternalsVisibleTo("MacBookLibConnect.Core.Tests").
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using core.audiamus.booksdb;
using core.audiamus.connect;
using MacBookLibConnect.Interop;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class MblcFacadeTests {

  [Fact]
  public void StructSizesMatchCHeader () {
    // _Static_assert in mblc.h: MblcEvent=48 (9x int32 + char*), MblcProfileDesc=32,
    // MblcBookDesc=72, MblcProfileList=16, MblcBookList=16.
    Assert.Equal (48, Marshal.SizeOf<MblcEvent> ());
    Assert.Equal (32, Marshal.SizeOf<MblcProfileDesc> ());
    Assert.Equal (72, Marshal.SizeOf<MblcBookDesc> ());
    Assert.Equal (16, Marshal.SizeOf<MblcProfileList> ());
    Assert.Equal (16, Marshal.SizeOf<MblcBookList> ());
  }

  [Fact]
  public void StatusEnumMatchesCHeader () {
    Assert.Equal (0, (int)MblcStatus.MBLC_OK);
    Assert.Equal (-1, (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED);
    Assert.Equal (-2, (int)MblcStatus.MBLC_ERR_INVALID_ARG);
    Assert.Equal (-3, (int)MblcStatus.MBLC_ERR_NOT_FOUND);
    Assert.Equal (-4, (int)MblcStatus.MBLC_ERR_IO);
    Assert.Equal (-5, (int)MblcStatus.MBLC_ERR_NETWORK);
    Assert.Equal (-6, (int)MblcStatus.MBLC_ERR_AUTH);
    Assert.Equal (-7, (int)MblcStatus.MBLC_ERR_OPERATION);
    Assert.Equal (-8, (int)MblcStatus.MBLC_ERR_BUSY);
    Assert.Equal (-9, (int)MblcStatus.MBLC_ERR_TIMEOUT);
    Assert.Equal (-10, (int)MblcStatus.MBLC_ERR_CANCELLED);
    Assert.Equal (-99, (int)MblcStatus.MBLC_ERR_INTERNAL);
    Assert.Equal (-1000, (int)MblcStatus.MBLC_RUNNING);
  }

  [Fact]
  public void EventKindAndSettingsKeyEnumsMatchCHeader () {
    Assert.Equal (0, (int)MblcEventKind.STATE_CHANGED);
    Assert.Equal (1, (int)MblcEventKind.PROGRESS);
    Assert.Equal (2, (int)MblcEventKind.LOG);
    Assert.Equal (3, (int)MblcEventKind.OPERATION_COMPLETED);
    // MblcSettingsKey is contiguous 0..12 (DOWNLOAD_DIR .. EXPORT_TO_AAX).
    for (int i = 0; i <= 12; i++)
      Assert.True (Enum.IsDefined (typeof (MblcSettingsKey), i), $"key {i} missing");
    Assert.Equal (13, Enum.GetValues<MblcSettingsKey> ().Length);
  }

  [Theory]
  [InlineData (EAuthorizeResult.succ, MblcStatus.MBLC_OK)]
  // succ AND deregistrationFailed/removeProfileFailed are informational SUCCESS — mirrors
  // the original NewProfileForm UX and AudibleClient.RemoveProfileAsync's `result >= succ`.
  [InlineData (EAuthorizeResult.deregistrationFailed, MblcStatus.MBLC_OK)]
  [InlineData (EAuthorizeResult.removeProfileFailed, MblcStatus.MBLC_OK)]
  [InlineData (EAuthorizeResult.invalidUrl, MblcStatus.MBLC_ERR_INVALID_ARG)]
  [InlineData (EAuthorizeResult.none, MblcStatus.MBLC_ERR_AUTH)]
  [InlineData (EAuthorizeResult.authorizationFailed, MblcStatus.MBLC_ERR_AUTH)]
  [InlineData (EAuthorizeResult.registrationFailed, MblcStatus.MBLC_ERR_AUTH)]
  [InlineData (EAuthorizeResult.removeFailed, MblcStatus.MBLC_ERR_AUTH)]
  public void MapAuthorizeResultMatchesOriginalSemantics (EAuthorizeResult input, MblcStatus expected) =>
    Assert.Equal (expected, MblcMarshal.MapAuthorizeResult (input));

  [Fact]
  public void ClassifyErrorMapsExceptions () {
    Assert.Equal (MblcStatus.MBLC_ERR_NETWORK,
      MblcMarshal.ClassifyError (new MblcCoreException (MblcStatus.MBLC_ERR_NETWORK, "x")));
    Assert.Equal (MblcStatus.MBLC_ERR_TIMEOUT, MblcMarshal.ClassifyError (new TimeoutException ()));
    Assert.Equal (MblcStatus.MBLC_ERR_CANCELLED, MblcMarshal.ClassifyError (new OperationCanceledException ()));
    Assert.Equal (MblcStatus.MBLC_ERR_INVALID_ARG, MblcMarshal.ClassifyError (new ArgumentException ()));
    Assert.Equal (MblcStatus.MBLC_ERR_OPERATION, MblcMarshal.ClassifyError (new InvalidOperationException ()));
  }

  [Fact]
  public void LastErrorRoundTrip () {
    MblcMarshal.ClearError ();
    Assert.Null (MblcMarshal.GetError ());
    MblcMarshal.SetError ("boom");
    Assert.Equal ("boom", MblcMarshal.GetError ());
    MblcMarshal.ClearError ();
    Assert.Null (MblcMarshal.GetError ());
  }

  [Fact]
  public void SettingsMapRoundTripsIntKeys () {
    // No Init() — the ChangedSettings -> Save wiring is not attached, so nothing touches disk.
    MblcUserSettings s = new ();

    // bool toggles round-trip as 0/1
    Assert.True (MblcSettingsMap.TrySetInt (s, MblcSettingsKey.AUTO_REFRESH, 1));
    Assert.True (MblcSettingsMap.TryGetInt (s, MblcSettingsKey.AUTO_REFRESH, out int v));
    Assert.Equal (1, v);
    Assert.True (MblcSettingsMap.TrySetInt (s, MblcSettingsKey.AUTO_REFRESH, 0));
    Assert.True (MblcSettingsMap.TryGetInt (s, MblcSettingsKey.AUTO_REFRESH, out v));
    Assert.Equal (0, v);

    // enum-valued key: defined values round-trip, undefined rejected
    Assert.True (MblcSettingsMap.TrySetInt (s, MblcSettingsKey.INITIAL_SORTING, (int)EInitialSorting.author_title));
    Assert.True (MblcSettingsMap.TryGetInt (s, MblcSettingsKey.INITIAL_SORTING, out v));
    Assert.Equal ((int)EInitialSorting.author_title, v);
    Assert.False (MblcSettingsMap.TrySetInt (s, MblcSettingsKey.INITIAL_SORTING, 999));

    // reduced download-quality choices (0 = Normal, 1 = High) map to/from full choices;
    // anything outside 0..1 rejected
    Assert.True (MblcSettingsMap.TrySetInt (s, MblcSettingsKey.DOWNLOAD_QUALITY, 1));
    Assert.True (MblcSettingsMap.TryGetInt (s, MblcSettingsKey.DOWNLOAD_QUALITY, out v));
    Assert.Equal (1, v);
    Assert.False (MblcSettingsMap.TrySetInt (s, MblcSettingsKey.DOWNLOAD_QUALITY, 2));

    // tri-state export-to-aax: unset (null) reads as -1
    Assert.True (MblcSettingsMap.TryGetInt (s, MblcSettingsKey.EXPORT_TO_AAX, out v));
    Assert.Equal (-1, v);
    Assert.True (MblcSettingsMap.TrySetInt (s, MblcSettingsKey.EXPORT_TO_AAX, 1));
    Assert.True (MblcSettingsMap.TryGetInt (s, MblcSettingsKey.EXPORT_TO_AAX, out v));
    Assert.Equal (1, v);

    // string keys are rejected by the int map
    Assert.False (MblcSettingsMap.TryGetInt (s, MblcSettingsKey.DOWNLOAD_DIR, out v));
  }

  [Fact]
  public void SettingsMapRoundTripsStringKeys () {
    MblcUserSettings s = new ();
    Assert.True (MblcSettingsMap.TrySetString (s, MblcSettingsKey.DOWNLOAD_DIR, "/tmp/mblc-test-download"));
    Assert.True (MblcSettingsMap.TryGetString (s, MblcSettingsKey.DOWNLOAD_DIR, out string v));
    Assert.Equal ("/tmp/mblc-test-download", v);
    Assert.True (MblcSettingsMap.TrySetString (s, MblcSettingsKey.EXPORT_DIR, "/tmp/mblc-test-export"));
    Assert.True (MblcSettingsMap.TryGetString (s, MblcSettingsKey.EXPORT_DIR, out v));
    Assert.Equal ("/tmp/mblc-test-export", v);
    // int keys are rejected by the string map
    Assert.False (MblcSettingsMap.TryGetString (s, MblcSettingsKey.AUTO_REFRESH, out v));
  }

  [Fact]
  public void ConvertSelectMatchesOriginalRule () {
    // The original getDownloadConversions rule: match ASINs case-insensitively, collect
    // missing ones, single-part books contribute their own Conversion, multi-part books
    // contribute component conversions ordered by PartNumber (null-Conversion components
    // skipped), books without a Conversion contribute nothing.
    Conversion singleConv = new ();
    Book single = new Book { Asin = "B0SINGLE" };
    single.Conversion = singleConv;
    Book noConv = new Book { Asin = "B0NOCONV" };
    Book multi = new Book { Asin = "B0MULTI", DeliveryType = EDeliveryType.MultiPartBook };
    Conversion part1 = new (), part2 = new ();
    multi.Components.Add (new Component { PartNumber = 2, Conversion = part2 });
    multi.Components.Add (new Component { PartNumber = 1, Conversion = part1 });
    multi.Components.Add (new Component { PartNumber = 3, Conversion = null });

    IReadOnlyList<Book> books = new Book[] { single, noConv, multi };

    // single-part path: case-insensitive match ("b0single" -> B0SINGLE); unknown ASIN missing;
    // noConv contributes nothing even though it matched.
    (List<Conversion> conversions, List<string> missing) =
      MblcConvertSelect.Select (books, new[] { "b0single", "B0MISSING" }, multiPart: false);
    Assert.Equal (new[] { singleConv }, conversions);
    Assert.Equal (new[] { "B0MISSING" }, missing);

    // multi-part path: component conversions ordered by PartNumber, null-Conversion skipped.
    (conversions, missing) = MblcConvertSelect.Select (books, new[] { "B0MULTI" }, multiPart: true);
    Assert.Equal (new[] { part1, part2 }, conversions);
    Assert.Empty (missing);
  }
}