// New file (2026-12-13, round-5 user request) — verification tests for MblcStateRescan
// (facade export mblc_state_rescan): download states are re-derived from the files actually
// present on disk, so conversions whose claimed files were deleted behind the app's back are
// demoted (the rule table is in MblcStateRescan.cs's header). No original counterpart — the
// rescan itself is a macOS-port addition. Fixture pattern follows BooksDatabaseSqliteTests
// (temp dir + StartupAsync + AddAccount + AddBookGraphs); internals are visible through
// InternalsVisibleTo ("MacBookLibConnect.Core.Tests").
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using core.audiamus.booksdb;
using core.audiamus.booksdb.sqlite;
using core.audiamus.common;
using MacBookLibConnect.Interop;
using MacBookLibConnect.Resources;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class MblcStateRescanTests : IDisposable {
  readonly string _dir;
  readonly string _dlDir;

  static int _nextAsin;

  public MblcStateRescanTests () {
    _dir = Path.Combine (Path.GetTempPath (), "state-rescan-tests-" + Guid.NewGuid ().ToString ("N"));
    _dlDir = Path.Combine (_dir, "dl");
    Directory.CreateDirectory (_dlDir);
  }

  public void Dispose () {
    try { Directory.Delete (_dir, true); } catch (IOException) { /* WAL leftovers: best effort */ }
  }

  string NextAsin () => $"B0RESCAN{Interlocked.Increment (ref _nextAsin):D4}";

  async Task<(BookDatabase Db, Account Account)> NewDbAsync () {
    Assert.True (await BookDatabase.StartupAsync (_dir));
    var db = new BookDatabase (_dir);
    var account = new Account { Alias = "primary", AudibleId = NextAsin () };
    db.AddAccount (account);
    return (db, account);
  }

  Conversion AddBook (BookDatabase db, Account account, EConversionState state, string downloadFileName) {
    var book = new Book {
      Asin = NextAsin (),
      Title = "Rescan test",
    };
    book.Conversion = new Conversion {
      AccountId = account.Id,
      Region = ERegion.us,
      State = state,
      LastUpdate = new DateTime (2024, 1, 1, 12, 0, 0),
      DownloadFileName = downloadFileName,
    };
    db.AddBookGraphs (new [] { book });
    return book.Conversion;
  }

  string DlPath (string name) => Path.Combine (_dlDir, name);

  [Fact]
  public async Task ConvertedState_WithoutAnyFiles_DemotesToRemote () {
    (BookDatabase db, Account account) = await NewDbAsync ();
    Conversion conv = AddBook (db, account, EConversionState.converted, DlPath ("book1"));

    int resets = MblcStateRescan.Run (_dir);

    Assert.Equal (1, resets);
    Assert.Equal (EConversionState.remote, db.FindConversionById (conv.Id).State);
  }

  [Fact]
  public async Task LocalLocked_WithoutAnyFiles_DemotesToRemote () {
    (BookDatabase db, Account account) = await NewDbAsync ();
    Conversion conv = AddBook (db, account, EConversionState.local_locked, DlPath ("book1"));

    int resets = MblcStateRescan.Run (_dir);

    Assert.Equal (1, resets);
    Assert.Equal (EConversionState.remote, db.FindConversionById (conv.Id).State);
  }

  [Fact]
  public async Task UnlockedClaim_WithOnlyEncryptedFile_DemotesToLocalLocked () {
    (BookDatabase db, Account account) = await NewDbAsync ();
    string path = DlPath ("book1");
    Conversion conv = AddBook (db, account, EConversionState.local_unlocked, path);
    File.WriteAllBytes (path + FileExts.EncryptedFileExt, new byte[] { 1 });

    int resets = MblcStateRescan.Run (_dir);

    Assert.Equal (1, resets);
    Assert.Equal (EConversionState.local_locked, db.FindConversionById (conv.Id).State);
  }

  [Fact]
  public async Task StuckDownloading_IsReDerivedFromFiles () {
    (BookDatabase db, Account account) = await NewDbAsync ();
    string path = DlPath ("book1");
    Conversion conv = AddBook (db, account, EConversionState.downloading, path);
    File.WriteAllBytes (path + FileExts.EncryptedFileExt, new byte[] { 1 });

    int resets = MblcStateRescan.Run (_dir);

    Assert.Equal (1, resets);
    Assert.Equal (EConversionState.local_locked, db.FindConversionById (conv.Id).State);
  }

  [Fact]
  public async Task StatesSupportedByFiles_AreKept () {
    (BookDatabase db, Account account) = await NewDbAsync ();
    // converted, decrypted file present -> honest
    string p1 = DlPath ("book1");
    AddBook (db, account, EConversionState.converted, p1);
    File.WriteAllBytes (p1 + FileExts.DecryptedFileExt, new byte[] { 1 });
    // local_locked, encrypted file present -> honest
    string p2 = DlPath ("book2");
    AddBook (db, account, EConversionState.local_locked, p2);
    File.WriteAllBytes (p2 + FileExts.EncryptedFileExt, new byte[] { 1 });
    // license_denied — claims no local file, left untouched even with no files
    AddBook (db, account, EConversionState.license_denied, DlPath ("book3"));

    int resets = MblcStateRescan.Run (_dir);

    Assert.Equal (0, resets);
  }

  [Fact]
  public async Task EmptyDownloadFileName_IsSkipped () {
    (BookDatabase db, Account account) = await NewDbAsync ();
    Conversion conv = AddBook (db, account, EConversionState.converted, string.Empty);

    int resets = MblcStateRescan.Run (_dir);

    Assert.Equal (0, resets);
    Assert.Equal (EConversionState.converted, db.FindConversionById (conv.Id).State);
  }
}