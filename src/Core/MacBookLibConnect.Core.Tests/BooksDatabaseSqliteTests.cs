using core.audiamus.booksdb;
using core.audiamus.booksdb.sqlite;
using core.audiamus.common;
using Microsoft.Data.Sqlite;
using System.Text;

namespace MacBookLibConnect.Core.Tests;

/// <summary>
/// Plan Task 6 acceptance tests for the hand-rolled SQLite data layer
/// (BooksDatabase/Sqlite/BookDatabase.cs + BookDatabaseSchema.cs).
///
/// The schema ground truth (SchemaGroundTruth/ef_empty_database_schema.txt) is a dump of
/// sqlite_master / __EFMigrationsHistory / sqlite_sequence / pragmas captured from a database
/// migrated by the REAL EF Core 9.0.21 migrations (original BookLibConnect sources, run
/// unmodified in a scratch project outside this repo). The byte-for-byte diff test below is the
/// "eyeball diff" automation: the hand-rolled replay must reproduce the EF-produced layout
/// exactly (table set, column text, indexes, autoindexes, history rows, sequence rows, WAL).
/// </summary>
public class BooksDatabaseSqliteTests : IDisposable {
    readonly string _dir;

    public BooksDatabaseSqliteTests () {
        _dir = Path.Combine (Path.GetTempPath (), "booksdb-tests-" + Guid.NewGuid ().ToString ("N"));
        Directory.CreateDirectory (_dir);
    }

    public void Dispose () {
        try { Directory.Delete (_dir, true); } catch (IOException) { /* WAL leftovers: best effort */ }
    }

    string DbPath => Path.Combine (_dir, "audiobooks.db");

    static string GroundTruthPath =>
        Path.Combine (AppContext.BaseDirectory, "SchemaGroundTruth", "ef_empty_database_schema.txt");

    // ---------------------------------------------------------------- schema fidelity

    [Fact]
    public async Task FreshStartup_GeneratesSchemaIdenticalToEfGroundTruth () {
        bool ok = await BookDatabase.StartupAsync (_dir);
        Assert.True (ok);

        string generated = DumpSchema (DbPath);
        string groundTruth = File.ReadAllText (GroundTruthPath);
        Assert.Equal (groundTruth, generated);

        // explicit assertions (better failure messages than the blob diff alone)
        using var conn = OpenRawDb ();
        var tables = QueryStrings (conn, @"SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name");
        Assert.Equal (24, tables.Count); // 21 domain + __EFMigrationsHistory + __EFMigrationsLock + sqlite_sequence
        Assert.Equal (
            new [] {
                "Accounts", "AuthorBook", "Authors", "BookCodec", "BookGenre", "BookLadder",
                "BookNarrator", "Books", "Chapters", "ChapterInfos", "Codecs", "Components",
                "Conversions", "Genres", "LadderRung", "Ladders", "Narrators",
                "PseudoAsins", "Rungs", "Series", "SeriesBooks",
                "__EFMigrationsHistory", "__EFMigrationsLock", "sqlite_sequence",
            }.OrderBy (s => s, StringComparer.Ordinal),
            tables);

        var hist = QueryStrings (conn, @"SELECT ""MigrationId"" FROM __EFMigrationsHistory ORDER BY ""MigrationId""");
        Assert.Equal (
            new [] {
                "20220107145340_InitialCreate",
                "20220119172449_SeriesSeq",
                "20220122181409_ChapterTree",
                "20220210175323_NullableDeleted",
                "20220219161122_DownloadQuality",
            },
            hist);
        foreach (string version in QueryStrings (conn, @"SELECT ""ProductVersion"" FROM __EFMigrationsHistory"))
            Assert.Equal ("9.0.21", version);

        // key columns: M4 renamed Removed -> Deleted; M5 added DownloadQuality; M2 added SeriesBooks.Sequence/Sort;
        // M3 made Chapters.ChapterInfoId nullable and added ParentChapterId
        AssertTrue (conn, @"SELECT COUNT(*) FROM pragma_table_info ('Books') WHERE name = 'Deleted'");
        AssertTrue (conn, @"SELECT COUNT(*) FROM pragma_table_info ('Books') WHERE name = 'DownloadQuality'");
        AssertFalse (conn, @"SELECT COUNT(*) FROM pragma_table_info ('Books') WHERE name = 'Removed'");
        AssertTrue (conn, @"SELECT COUNT(*) FROM pragma_table_info ('SeriesBooks') WHERE name = 'Sequence'");
        AssertTrue (conn, @"SELECT COUNT(*) FROM pragma_table_info ('SeriesBooks') WHERE name = 'Sort'");
        // ChapterInfoId became nullable in M3 (nested chapters hang off ParentChapterId instead)
        Assert.Equal (0, TableInfo (conn, "Chapters", "ChapterInfoId").Item1); // notnull = 0
        Assert.Equal ("INTEGER", TableInfo (conn, "Chapters", "ChapterInfoId").Item2);
        Assert.Equal (0, TableInfo (conn, "Chapters", "ParentChapterId").Item1);
        Assert.Equal ("INTEGER", TableInfo (conn, "Chapters", "ParentChapterId").Item2);

        // unique indexes present (IX_Books_Asin etc. — the blob diff covers the rest)
        Assert.Equal (1, Convert.ToInt64 (Single (conn, @"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_Books_Asin' AND sql LIKE 'CREATE UNIQUE INDEX%'")));

        // sqlite_sequence: exactly the four rebuilt/AUTOINCREMENT tables, all at 0 on an empty DB
        var seq = QueryStrings (conn, @"SELECT name || '|' || seq FROM sqlite_sequence ORDER BY name");
        Assert.Equal (new [] { "Books|0", "ChapterInfos|0", "Chapters|0", "Conversions|0" }, seq);

        // pragmas (EF SQLite provider behavior)
        Assert.Equal ("wal", Single (conn, "PRAGMA journal_mode"));
        Assert.Equal (1L, Convert.ToInt64 (Single (conn, "PRAGMA foreign_keys")));
    }

    [Fact]
    public async Task Startup_PartiallyMigratedDb_AppliesRemainingMigrationsAndBacksUp () {
        // apply M1-M3 by hand (the internal schema + history rows), exactly as an older app
        // version would have left the file
        ApplyMigrationsManually (DbPath, 0, 3);
        Assert.Equal (3, ReadHistory (DbPath).Count);

        bool ok = await BookDatabase.StartupAsync (_dir);
        Assert.True (ok);

        // backup of the previous version, named after the LAST applied migration (original naming)
        Assert.True (File.Exists (Path.Combine (_dir, "audiobooks 20220122181409_ChapterTree.db")));

        // M4 + M5 applied; final schema identical to a fresh EF-migrated database
        Assert.Equal (5, ReadHistory (DbPath).Count);
        Assert.Equal (File.ReadAllText (GroundTruthPath), DumpSchema (DbPath));
    }

    [Fact]
    public async Task Startup_EmptyExistingFile_BackupsNoMigAndAppliesEverything () {
        File.WriteAllBytes (DbPath, Array.Empty<byte> ()); // 0-byte file, no history table

        bool ok = await BookDatabase.StartupAsync (_dir);
        Assert.True (ok);

        Assert.True (File.Exists (Path.Combine (_dir, "audiobooks (no mig).db")));
        Assert.Equal (5, ReadHistory (DbPath).Count);
        Assert.Equal (File.ReadAllText (GroundTruthPath), DumpSchema (DbPath));
    }

    [Fact]
    public async Task Startup_UpToDate_CreatesNoBackup () {
        Assert.True (await BookDatabase.StartupAsync (_dir));
        Assert.True (await BookDatabase.StartupAsync (_dir)); // second run: nothing pending

        Assert.Empty (Directory.GetFiles (_dir, "audiobooks *.db"));
        Assert.Equal (5, ReadHistory (DbPath).Count);
    }

    // ---------------------------------------------------------------- graph round trip

    [Fact]
    public async Task AddBookGraphs_RoundTripsFullGraphWithNestedChapterTree () {
        await BookDatabase.StartupAsync (_dir);
        var db = new BookDatabase (_dir);

        var account = new Account { Alias = "primary", AudibleId = "A1B2C3D4" };
        db.AddAccount (account);
        Assert.True (account.Id > 0);

        // -- build the graph the way ported addPageBooks will (Task 10)
        var author = new Author { Asin = "A0AUTHOR01", Name = "Test Author" };
        var narrator = new Narrator { Asin = "A0NARRAT1", Name = "Test Narrator" };
        var genre = new Genre { ExternalId = 1234567890L, Name = "Sci-Fi" };
        var rung = new Rung { OrderIdx = 1, Genre = genre };
        var ladder = new Ladder ();
        ladder.Rungs.Add (rung);
        var series = new Series { Asin = "A0SERIES1", Title = "Test Series", Sku = "s-sku", SkuLite = "s-sklite" };
        var codec = new Codec { Name = ECodec.aax_44_128 };

        var purchaseDate = new DateTime (2024, 3, 4, 5, 6, 7).AddTicks (1234567); // 7-digit fraction probe
        var book = new Book {
            Asin = "B0TESTBOOK1",
            Title = "Round Trip",
            Subtitle = "sub",
            PublisherName = "pub",
            PublisherSummary = "ps",
            MerchandisingSummary = "ms",
            AverageRating = 0.1f, // float->REAL->float round trip probe
            RunTimeLengthSeconds = 3600,
            FileSizeBytes = 1234567890123L, // long probe
            SampleRate = 44100,
            BitRate = 128,
            DownloadQuality = EDownloadQuality.High,
            FileCodec = ECodec.aax_44_128,
            DeliveryType = EDeliveryType.SinglePartBook,
            Unabridged = true,
            AdultProduct = false,
            PurchaseDate = purchaseDate,
            ReleaseDate = new DateTime (2023, 1, 2),
            Language = "english",
            CoverImageUrl = "https://example.invalid/500.jpg",
            Sku = "book-sku",
            SkuLite = "book-sklite",
            LicenseKey = null,
            LicenseIv = null,
        };
        book.Conversion = new Conversion {
            AccountId = account.Id,
            Region = ERegion.us,
            State = EConversionState.remote,
            LastUpdate = new DateTime (2024, 1, 1, 12, 0, 0),
            DownloadFileName = "/tmp/dl/file",
            DestDirectory = null,
            NamedChapters = true,
            VariableBitRate = false,
            ReducedBitRate = 64,
        };
        book.Authors.Add (author);
        book.Narrators.Add (narrator);
        book.Genres.Add (genre);
        book.Ladders.Add (ladder);
        book.Codecs.Add (codec);
        var seriesBook = new SeriesBook { Series = series, BookNumber = 2, SubNumber = 1, Sequence = "2.1", Sort = 5 };
        book.Series.Add (seriesBook);

        var comp1 = new Component {
            Asin = "B0TESTBOOK1P1",
            Title = "Part 1",
            PartNumber = 1,
            RunTimeLengthSeconds = 1800,
            FileSizeBytes = 111L,
            DownloadQuality = EDownloadQuality.Normal,
        };
        comp1.Conversion = new Conversion {
            AccountId = account.Id,
            Region = ERegion.us,
            State = EConversionState.remote,
            LastUpdate = new DateTime (2024, 1, 1, 12, 0, 0),
        };
        var comp2 = new Component { Asin = "B0TESTBOOK1P2", Title = null, PartNumber = 2 };
        comp2.Conversion = new Conversion {
            AccountId = account.Id,
            Region = ERegion.us,
            State = EConversionState.remote,
            LastUpdate = new DateTime (2024, 1, 1, 12, 0, 0),
        };
        book.Components.Add (comp1);
        book.Components.Add (comp2);

        db.AddBookGraphs (new [] { book });

        // ids assigned back onto the graph
        Assert.True (book.Id > 0);
        Assert.True (book.Conversion.Id > 0);
        Assert.True (comp1.Id > 0 && comp1.Conversion.Id > 0);
        Assert.True (comp2.Id > 0 && comp2.Conversion.Id > 0);
        Assert.True (author.Id > 0 && narrator.Id > 0 && genre.Id > 0 && codec.Id > 0 && series.Id > 0);
        Assert.True (ladder.Id > 0);
        Assert.Equal (genre.Id, rung.GenreId);

        // -- reload and compare
        var loaded = Assert.Single (db.GetBooksWithGraphs ());
        Assert.Equal (book.Id, loaded.Id);
        Assert.Equal ("B0TESTBOOK1", loaded.Asin);
        Assert.Equal ("Round Trip", loaded.Title);
        Assert.Equal ("sub", loaded.Subtitle);
        Assert.Equal ("pub", loaded.PublisherName);
        Assert.Equal ("ps", loaded.PublisherSummary);
        Assert.Equal ("ms", loaded.MerchandisingSummary);
        Assert.Equal (0.1f, loaded.AverageRating);
        Assert.Equal (3600, loaded.RunTimeLengthSeconds);
        Assert.Equal (1234567890123L, loaded.FileSizeBytes);
        Assert.Equal (44100, loaded.SampleRate);
        Assert.Equal (128, loaded.BitRate);
        Assert.Equal (EDownloadQuality.High, loaded.DownloadQuality);
        Assert.Equal (ECodec.aax_44_128, loaded.FileCodec);
        Assert.Equal (EDeliveryType.SinglePartBook, loaded.DeliveryType);
        Assert.Equal (true, loaded.Unabridged);
        Assert.Equal (false, loaded.AdultProduct);
        Assert.Equal (purchaseDate, loaded.PurchaseDate);
        Assert.Equal (new DateTime (2023, 1, 2), loaded.ReleaseDate);
        Assert.Equal ("english", loaded.Language);
        Assert.Equal ("https://example.invalid/500.jpg", loaded.CoverImageUrl);
        Assert.Equal ("book-sku", loaded.Sku);
        Assert.Equal ("book-sklite", loaded.SkuLite);
        Assert.Null (loaded.LicenseKey);
        Assert.Null (loaded.LicenseIv);
        Assert.Null (loaded.Deleted);

        // conversion (book level)
        Assert.NotNull (loaded.Conversion);
        Assert.Equal (book.Conversion.Id, loaded.Conversion.Id);
        Assert.Equal (account.Id, loaded.Conversion.AccountId);
        Assert.Equal (ERegion.us, loaded.Conversion.Region);
        Assert.Equal (EConversionState.remote, loaded.Conversion.State);
        Assert.Equal (new DateTime (2024, 1, 1, 12, 0, 0), loaded.Conversion.LastUpdate);
        Assert.Equal ("/tmp/dl/file", loaded.Conversion.DownloadFileName);
        Assert.True (loaded.Conversion.NamedChapters);
        Assert.Equal (false, loaded.Conversion.VariableBitRate);
        Assert.Equal (64, loaded.Conversion.ReducedBitRate);
        Assert.Same (loaded, loaded.Conversion.Book);

        // components (+ their conversions), wired both ways
        Assert.Equal (2, loaded.Components.Count);
        var lc1 = loaded.Components.Single (c => c.PartNumber == 1);
        var lc2 = loaded.Components.Single (c => c.PartNumber == 2);
        Assert.Equal ("Part 1", lc1.Title);
        Assert.Null (lc2.Title);
        Assert.Equal (1800, lc1.RunTimeLengthSeconds);
        Assert.Equal (111L, lc1.FileSizeBytes);
        Assert.Equal (EDownloadQuality.Normal, lc1.DownloadQuality);
        Assert.Same (loaded, lc1.Book);
        Assert.Same (loaded, lc2.Book);
        Assert.NotNull (lc1.Conversion);
        Assert.NotNull (lc2.Conversion);
        Assert.Equal (book.Conversion.Id + 1, lc1.Conversion.Id); // sequential AUTOINCREMENT
        Assert.Same (lc1, lc1.Conversion.Component);
        Assert.Equal (account.Id, lc1.Conversion.AccountId);

        // persons / genre / ladder / rung / codec / series
        var la = Assert.Single (loaded.Authors);
        Assert.Equal ("A0AUTHOR01", la.Asin);
        Assert.Equal ("Test Author", la.Name);
        Assert.Contains (loaded, la.Books); // reloaded graph wired both ways (EF fixup parity)
        var ln = Assert.Single (loaded.Narrators);
        Assert.Equal ("Test Narrator", ln.Name);
        var lg = Assert.Single (loaded.Genres);
        Assert.Equal (1234567890L, lg.ExternalId);
        Assert.Equal ("Sci-Fi", lg.Name);
        var ll = Assert.Single (loaded.Ladders);
        var lr = Assert.Single (ll.Rungs);
        Assert.Equal (1, lr.OrderIdx);
        Assert.Same (lg, lr.Genre);
        Assert.Contains (ll, lr.Ladders);
        var lc = Assert.Single (loaded.Codecs);
        Assert.Equal (ECodec.aax_44_128, lc.Name);
        var ls = Assert.Single (loaded.Series);
        Assert.Equal (2, ls.BookNumber);
        Assert.Equal (1, ls.SubNumber);
        Assert.Equal ("2.1", ls.Sequence);
        Assert.Equal (5, ls.Sort);
        Assert.Equal ("2.1", ls.SeqString);
        Assert.Same (loaded, ls.Book);
        Assert.Equal ("Test Series", ls.Series.Title);
        Assert.Contains (ls, ls.Series.Books);

        // -- chapter tree: nested, ReplaceChapterInfo + LoadChapterInfoForBook
        var info = new ChapterInfo {
            BrandIntroDurationMs = 100,
            BrandOutroDurationMs = 200,
            RuntimeLengthMs = 3600000,
            IsAccurate = true,
        };
        var top1 = new Chapter { LengthMs = 1000, StartOffsetMs = 0, Title = "Top 1" };
        var top1child = new Chapter { LengthMs = 500, StartOffsetMs = 0, Title = "Top 1 child" };
        top1.Chapters.Add (top1child);
        var top2 = new Chapter { LengthMs = 2000, StartOffsetMs = 1000, Title = "Top 2" };
        info.Chapters.Add (top1);
        info.Chapters.Add (top2);

        db.ReplaceChapterInfo (loaded, info);
        Assert.True (info.Id > 0);
        Assert.Same (info, loaded.ChapterInfo);
        Assert.Same (loaded, info.Book);

        var reloaded = Assert.Single (db.GetBooksWithGraphs ());
        var loadedInfo = db.LoadChapterInfoForBook (reloaded);
        Assert.NotNull (loadedInfo);
        Assert.Same (reloaded, loadedInfo.Book);
        Assert.Equal (100, loadedInfo.BrandIntroDurationMs);
        Assert.Equal (200, loadedInfo.BrandOutroDurationMs);
        Assert.Equal (3600000, loadedInfo.RuntimeLengthMs);
        Assert.Equal (true, loadedInfo.IsAccurate);
        Assert.Equal (2, loadedInfo.Chapters.Count);

        var t1 = loadedInfo.Chapters.Single (c => c.Title == "Top 1");
        Assert.Equal (loadedInfo.Id, t1.ChapterInfoId); // top level: ChapterInfoId set
        Assert.Null (t1.ParentChapterId);
        Assert.Same (loadedInfo, t1.ChapterInfo);
        var t1c = Assert.Single (t1.Chapters);
        Assert.Equal ("Top 1 child", t1c.Title);
        Assert.Null (t1c.ChapterInfoId);          // nested: ChapterInfoId NULL
        Assert.Equal (t1.Id, t1c.ParentChapterId); // nested: ParentChapterId set
        Assert.Same (t1, t1c.ParentChapter);
        var t2 = loadedInfo.Chapters.Single (c => c.Title == "Top 2");
        Assert.Equal (1000, t2.StartOffsetMs);
        Assert.Empty (t2.Chapters);

        // replacing again deletes the old info + cascades its chapters, then inserts the new tree
        var info2 = new ChapterInfo { BrandIntroDurationMs = 1, BrandOutroDurationMs = 2, RuntimeLengthMs = 3 };
        info2.Chapters.Add (new Chapter { LengthMs = 9, StartOffsetMs = 0, Title = "Only" });
        db.ReplaceChapterInfo (loaded, info2);
        var reloaded2 = Assert.Single (db.GetBooksWithGraphs ());
        var info3 = db.LoadChapterInfoForBook (reloaded2);
        Assert.NotNull (info3);
        Assert.NotEqual (info.Id, info3.Id);
        Assert.Equal ("Only", Assert.Single (info3.Chapters).Title);
        Assert.Equal (1, info3.BrandIntroDurationMs);

        // GetAllConversions wires book/component navigations (CheckUpdateFilesAndState parity)
        var convs = db.GetAllConversions ();
        Assert.Equal (3, convs.Count);
        var bookConv = convs.Single (c => c.BookId is not null);
        Assert.NotNull (bookConv.Book);
        Assert.Equal (2, bookConv.Book.Components.Count);
        foreach (var c in bookConv.Book.Components) {
            Assert.NotNull (c.Conversion);
            Assert.Same (bookConv.Book, c.Book);
        }
        var compConvs = convs.Where (c => c.ComponentId is not null).ToList ();
        Assert.Equal (2, compConvs.Count);
        foreach (var cc in compConvs) {
            Assert.NotNull (cc.Component);
            Assert.NotNull (cc.Component.Book);
        }

        // FindConversionById
        Assert.NotNull (db.FindConversionById (bookConv.Id));
        Assert.Null (db.FindConversionById (999999));

        // GetBookAsins
        Assert.Equal (new [] { "B0TESTBOOK1" }, db.GetBookAsins ());
    }

    [Fact]
    public async Task LoadChapterInfoForComponent_WiresTree () {
        await BookDatabase.StartupAsync (_dir);
        var db = new BookDatabase (_dir);

        var account = new Account { AudibleId = "A-CC" };
        db.AddAccount (account);

        var book = new Book { Asin = "B-CC", Title = "CC Book" };
        book.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.uk, State = EConversionState.remote, LastUpdate = DateTime.UtcNow };
        var comp = new Component { Asin = "B-CCP1", Title = "Part", PartNumber = 1 };
        comp.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.uk, State = EConversionState.remote, LastUpdate = DateTime.UtcNow };
        book.Components.Add (comp);
        db.AddBookGraphs (new [] { book });

        var loaded = Assert.Single (db.GetBooksWithGraphs ());
        var lcomp = Assert.Single (loaded.Components);

        var info = new ChapterInfo { BrandIntroDurationMs = 0, BrandOutroDurationMs = 0, RuntimeLengthMs = 60000 };
        var top = new Chapter { LengthMs = 60000, StartOffsetMs = 0, Title = "Whole" };
        var child = new Chapter { LengthMs = 30000, StartOffsetMs = 0, Title = "Half" };
        top.Chapters.Add (child);
        info.Chapters.Add (top);

        db.ReplaceChapterInfo (lcomp, info);
        Assert.True (info.Id > 0);
        Assert.Same (info, lcomp.ChapterInfo);
        Assert.Same (lcomp, info.Component);

        var reloaded = Assert.Single (db.GetBooksWithGraphs ());
        var rcomp = Assert.Single (reloaded.Components);
        var loadedInfo = db.LoadChapterInfoForComponent (rcomp);
        Assert.NotNull (loadedInfo);
        Assert.Same (rcomp, loadedInfo.Component);
        Assert.Null (loadedInfo.Book);
        var ltop = Assert.Single (loadedInfo.Chapters);
        Assert.Equal (loadedInfo.Id, ltop.ChapterInfoId);
        var lchild = Assert.Single (ltop.Chapters);
        Assert.Equal (ltop.Id, lchild.ParentChapterId);
        Assert.Null (lchild.ChapterInfoId);

        // no chapter info -> null navigation stays null (original NRE parity is Task 10's)
        var book2 = new Book { Asin = "B-CC2", Title = "No Chapters" };
        book2.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.uk, State = EConversionState.remote, LastUpdate = DateTime.UtcNow };
        db.AddBookGraphs (new [] { book2 });
        var reloaded2 = db.GetBooksWithGraphs ().Single (b => b.Asin == "B-CC2");
        Assert.Null (db.LoadChapterInfoForBook (reloaded2));
        Assert.Null (reloaded2.ChapterInfo);
    }

    // ---------------------------------------------------------------- FK enforcement / cascade

    [Fact]
    public async Task ForeignKeys_AreEnforcedAndCascade () {
        await BookDatabase.StartupAsync (_dir);
        var db = new BookDatabase (_dir);

        var account = new Account { AudibleId = "A-FK" };
        db.AddAccount (account);
        var book = new Book { Asin = "B-FK", Title = "FK" };
        book.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.de, State = EConversionState.remote, LastUpdate = DateTime.UtcNow };
        var comp = new Component { Asin = "B-FKP1", Title = "P", PartNumber = 1 };
        comp.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.de, State = EConversionState.remote, LastUpdate = DateTime.UtcNow };
        book.Components.Add (comp);
        db.AddBookGraphs (new [] { book });
        var info = new ChapterInfo { BrandIntroDurationMs = 0, BrandOutroDurationMs = 0, RuntimeLengthMs = 1 };
        info.Chapters.Add (new Chapter { LengthMs = 1, StartOffsetMs = 0, Title = "c" });
        db.ReplaceChapterInfo (Assert.Single (db.GetBooksWithGraphs ()), info);

        using var conn = OpenRawDb ();

        // bad FK -> SQLITE_CONSTRAINT (error 19)
        var exc = Assert.Throws<SqliteException> (() => {
            using var cmd = conn.CreateCommand ();
            cmd.CommandText = @"INSERT INTO ""Conversions"" (""State"", ""LastUpdate"", ""AccountId"", ""Region"", ""BookId"")
                                VALUES (0, '2024-01-01 00:00:00', 1, 0, 999999)";
            cmd.ExecuteNonQuery ();
        });
        Assert.Equal (19, exc.SqliteErrorCode);

        // duplicate Asin -> unique index IX_Books_Asin
        Assert.Throws<SqliteException> (() => {
            using var cmd = conn.CreateCommand ();
            cmd.CommandText = @"INSERT INTO ""Books"" (""Asin"") VALUES ('B-FK')";
            cmd.ExecuteNonQuery ();
        });

        // deleting the book cascades conversions/components/chapterinfos/chapters/join rows
        long bookId = Convert.ToInt64 (Single (conn, @"SELECT ""Id"" FROM ""Books"" WHERE ""Asin"" = 'B-FK'"));
        ExecRaw (conn, @"DELETE FROM ""Books"" WHERE ""Id"" = @p0", bookId);
        Assert.Equal (0L, Convert.ToInt64 (Single (conn, @"SELECT COUNT(*) FROM ""Conversions""")));
        Assert.Equal (0L, Convert.ToInt64 (Single (conn, @"SELECT COUNT(*) FROM ""Components""")));
        Assert.Equal (0L, Convert.ToInt64 (Single (conn, @"SELECT COUNT(*) FROM ""ChapterInfos""")));
        Assert.Equal (0L, Convert.ToInt64 (Single (conn, @"SELECT COUNT(*) FROM ""Chapters""")));
        Assert.Equal (0L, Convert.ToInt64 (Single (conn, @"SELECT COUNT(*) FROM ""AuthorBook""")));
    }

    // ---------------------------------------------------------------- updates

    [Fact]
    public async Task Updates_PersistScalarChanges () {
        await BookDatabase.StartupAsync (_dir);
        var db = new BookDatabase (_dir);

        var account = new Account { AudibleId = "A-UP" };
        db.AddAccount (account);
        var book = new Book { Asin = "B-UP", Title = "UP", CoverImageFile = null };
        book.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.us, State = EConversionState.remote, LastUpdate = new DateTime (2024, 1, 1), DownloadFileName = "/tmp/dl/file" };
        var comp = new Component { Asin = "B-UPP1", Title = "Part 1", PartNumber = 1 };
        comp.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.us, State = EConversionState.remote, LastUpdate = new DateTime (2024, 1, 1) };
        book.Components.Add (comp);
        db.AddBookGraphs (new [] { book });

        var loaded = Assert.Single (db.GetBooksWithGraphs ());

        // SaveFileNameSuffix parity
        loaded.Conversion.DownloadFileName += ".suffix";
        loaded.Conversion.State = EConversionState.converted;
        loaded.Conversion.LastUpdate = new DateTime (2025, 12, 1, 8, 0, 0);
        db.UpdateConversion (loaded.Conversion);

        // AddCoverImages parity (single book) + Deleted flag
        loaded.CoverImageFile = "/img/B-UP.jpg";
        loaded.Deleted = true;
        db.UpdateBook (loaded);

        // UpdateComponentProduct parity
        var lcomp = loaded.Components.Single ();
        lcomp.Title = "Part 1 renamed";
        lcomp.RunTimeLengthSeconds = 42 * 60;
        db.UpdateComponent (lcomp);

        var reloaded = Assert.Single (db.GetBooksWithGraphs ());
        Assert.Equal ("/tmp/dl/file.suffix", reloaded.Conversion.DownloadFileName);
        Assert.Equal (EConversionState.converted, reloaded.Conversion.State);
        Assert.Equal (new DateTime (2025, 12, 1, 8, 0, 0), reloaded.Conversion.LastUpdate);
        Assert.Equal ("/img/B-UP.jpg", reloaded.CoverImageFile);
        Assert.Equal (true, reloaded.Deleted);
        Assert.Equal ("Part 1 renamed", reloaded.Components.Single ().Title);
        Assert.Equal (42 * 60, reloaded.Components.Single ().RunTimeLengthSeconds);

        // batch conversion update (CheckUpdateFilesAndState parity)
        var convs = db.GetAllConversions ();
        foreach (var c in convs) {
            c.LastUpdate = new DateTime (2026, 1, 1);
            c.State = EConversionState.exported;
        }
        db.UpdateConversions (convs);
        foreach (var c in db.GetAllConversions ()) {
            Assert.Equal (new DateTime (2026, 1, 1), c.LastUpdate);
            Assert.Equal (EConversionState.exported, c.State);
        }

        // batch book update
        var books = db.GetAllBooks ();
        foreach (var b in books)
            b.CoverImageFile = "/img2/x.jpg";
        db.UpdateBooks (books);
        Assert.All (db.GetAllBooks (), b => Assert.Equal ("/img2/x.jpg", b.CoverImageFile));

        // batch component update
        var comps = db.GetAllComponents ();
        foreach (var c in comps)
            c.Sku = "comp-sku";
        db.UpdateComponents (comps);
        Assert.All (db.GetAllComponents (), c => Assert.Equal ("comp-sku", c.Sku));

        // updating a missing row is a silent no-op (EF parity: no concurrency token);
        // this graph has exactly 2 conversions (book + 1 component)
        db.UpdateConversion (new Conversion { Id = 999999, State = EConversionState.unknown, LastUpdate = DateTime.UtcNow, AccountId = 1, Region = ERegion.us });
        Assert.Equal (2, db.GetAllConversions ().Count);
    }

    // ---------------------------------------------------------------- accounts

    [Fact]
    public async Task Accounts_CrudFlow () {
        await BookDatabase.StartupAsync (_dir);
        var db = new BookDatabase (_dir);

        var account = new Account { AudibleId = "A-CRUD", Alias = "old" };
        db.AddAccount (account);
        Assert.True (account.Id > 0);

        var found = db.FindAccountByAudibleId ("A-CRUD");
        Assert.NotNull (found);
        Assert.Equal (account.Id, found.Id);
        Assert.Null (db.FindAccountByAudibleId ("A-MISSING"));

        found.Alias = "new";
        db.UpdateAccount (found);
        Assert.Equal ("new", db.FindAccountById (account.Id).Alias);

        Assert.Single (db.GetAccounts ());

        db.DeleteAccount (found);
        Assert.Empty (db.GetAccounts ());
        Assert.Null (db.FindAccountByAudibleId ("A-CRUD"));
    }

    // ---------------------------------------------------------------- pseudo ASINs

    [Fact]
    public async Task GetNextPseudoAsin_SequencesPerType () {
        await BookDatabase.StartupAsync (_dir);
        var db = new BookDatabase (_dir);

        Assert.Equal ("0000001", db.GetNextPseudoAsin (typeof (Author)));
        Assert.Equal ("0000002", db.GetNextPseudoAsin<Author> ());
        Assert.Equal ("0000001", db.GetNextPseudoAsin (typeof (Narrator)));
        Assert.Null (db.GetNextPseudoAsin (typeof (Book))); // unmapped type

        using var conn = OpenRawDb ();
        var rows = new List<string> ();
        using (var cmd = conn.CreateCommand ()) {
            cmd.CommandText = @"SELECT ""Id"", ""LatestId"" FROM ""PseudoAsins"" ORDER BY ""Id""";
            using var rdr = cmd.ExecuteReader ();
            while (rdr.Read ())
                rows.Add ($"{rdr.GetInt32 (0)}:{rdr.GetInt32 (1)}");
        }
        Assert.Equal (new [] { "1:2", "2:1" }, rows); // author=1 narrator=2 (EPseudoAsinId)
    }

    // ---------------------------------------------------------------- duplicate-author cleanup support

    [Fact]
    public async Task ReplaceAuthorLinksAndDeleteAuthor_RepointAndCascade () {
        await BookDatabase.StartupAsync (_dir);
        var db = new BookDatabase (_dir);

        var account = new Account { AudibleId = "A-DUP" };
        db.AddAccount (account);

        // two books, one author each, same Name (cleanupDuplicateAuthors scenario: the keeper is
        // the one whose Asin is longer than 7 chars — a pseudo ASIN)
        var pseudoAuthor = new Author { Asin = "A0000001", Name = "Same Name" };
        var dupAuthor = new Author { Asin = "DUP", Name = "Same Name" };

        var book1 = new Book { Asin = "B-DUP1", Title = "DUP1" };
        book1.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.us, State = EConversionState.remote, LastUpdate = DateTime.UtcNow };
        book1.Authors.Add (dupAuthor);
        dupAuthor.Books.Add (book1);

        var book2 = new Book { Asin = "B-DUP2", Title = "DUP2" };
        book2.Conversion = new Conversion { AccountId = account.Id, Region = ERegion.us, State = EConversionState.remote, LastUpdate = DateTime.UtcNow };
        book2.Authors.Add (pseudoAuthor);
        pseudoAuthor.Books.Add (book2);

        db.AddBookGraphs (new [] { book1, book2 });

        var authors = db.GetAuthorsWithBooks ();
        var loadedPseudo = authors.Single (a => a.Id == pseudoAuthor.Id);
        var loadedDup = authors.Single (a => a.Id == dupAuthor.Id);
        Assert.Single (loadedDup.Books);
        Assert.Single (loadedPseudo.Books);

        // cleanupDuplicateAuthors flow: re-point the dup's books to the keeper, then delete the dup
        db.ReplaceAuthorLinks (loadedDup, loadedPseudo);
        db.DeleteAuthor (loadedDup);

        var after = db.GetAuthorsWithBooks ();
        Assert.DoesNotContain (after, a => a.Id == dupAuthor.Id);
        var keeper = after.Single (a => a.Id == pseudoAuthor.Id);
        Assert.Equal (2, keeper.Books.Count); // book2 (original) + book1 (re-pointed)

        var graph1 = db.GetBooksWithGraphs ().Single (b => b.Asin == "B-DUP1");
        var graphAuthor = Assert.Single (graph1.Authors);
        Assert.Equal (pseudoAuthor.Id, graphAuthor.Id);
    }

    // ---------------------------------------------------------------- GetLatestPurchaseDate

    [Fact]
    public async Task GetLatestPurchaseDate_FiltersByAccountAndRegion () {
        await BookDatabase.StartupAsync (_dir);
        var db = new BookDatabase (_dir);

        var acc1 = new Account { AudibleId = "A-L1" };
        db.AddAccount (acc1);
        var acc2 = new Account { AudibleId = "A-L2" };
        db.AddAccount (acc2);

        var dt1 = new DateTime (2024, 1, 1);
        var dt2 = new DateTime (2024, 6, 15, 10, 30, 0, 500);
        var dt3 = new DateTime (2025, 1, 1);
        var dt4 = new DateTime (2023, 1, 1);

        void AddBook (string asin, int accountId, ERegion region, DateTime? purchase) {
            var book = new Book { Asin = asin, Title = asin, PurchaseDate = purchase };
            book.Conversion = new Conversion { AccountId = accountId, Region = region, State = EConversionState.remote, LastUpdate = DateTime.UtcNow };
            db.AddBookGraphs (new [] { book });
        }

        AddBook ("B-L1", acc1.Id, ERegion.us, dt1);
        AddBook ("B-L2", acc1.Id, ERegion.us, dt2);
        AddBook ("B-L3", acc1.Id, ERegion.uk, dt3);  // different region
        AddBook ("B-L4", acc2.Id, ERegion.us, dt4);  // different account
        AddBook ("B-L5", acc1.Id, ERegion.us, null); // no purchase date

        Assert.Equal (dt2, db.GetLatestPurchaseDate (acc1.Id, ERegion.us));
        Assert.Equal (dt3, db.GetLatestPurchaseDate (acc1.Id, ERegion.uk));
        Assert.Equal (dt4, db.GetLatestPurchaseDate (acc2.Id, ERegion.us));
        Assert.Null (db.GetLatestPurchaseDate (acc1.Id, ERegion.fr));
        Assert.Null (db.GetLatestPurchaseDate (999999, ERegion.us));
    }

    // ---------------------------------------------------------------- concurrency (Q7 lock)

    [Fact]
    public async Task ConcurrentWriters_SerializeWithoutBusyErrors () {
        await BookDatabase.StartupAsync (_dir);

        const int Instances = 4;
        const int PerInstance = 25;

        var tasks = Enumerable.Range (0, Instances).Select (i => Task.Run (() => {
            // separate instance per task, same file -> the per-path lock must serialize them
            var db = new BookDatabase (_dir);
            for (int j = 0; j < PerInstance; j++)
                db.AddAccount (new Account { AudibleId = $"A{i}-{j}", Alias = $"alias{i}-{j}" });
        })).ToArray ();

        await Task.WhenAll (tasks);

        var db2 = new BookDatabase (_dir);
        Assert.Equal (Instances * PerInstance, db2.GetAccounts ().Count);
    }

    // ---------------------------------------------------------------- helpers

    static string DumpSchema (string dbPath) {
        using var conn = new SqliteConnection ("Data Source=" + dbPath);
        conn.Open ();
        var sb = new StringBuilder ();

        using (var cmd = conn.CreateCommand ()) {
            cmd.CommandText = "SELECT type, name, sql FROM sqlite_master ORDER BY type, name";
            using var r = cmd.ExecuteReader ();
            while (r.Read ()) {
                sb.Append ($"### {r.GetString (0)} | {r.GetString (1)}\n");
                sb.Append ((r.IsDBNull (2) ? "<NULL>" : r.GetString (2)) + "\n");
            }
        }
        using (var cmd = conn.CreateCommand ()) {
            cmd.CommandText = @"SELECT ""MigrationId"", ""ProductVersion"" FROM __EFMigrationsHistory ORDER BY ""MigrationId""";
            using var r = cmd.ExecuteReader ();
            while (r.Read ())
                sb.Append ($"HIST | {r.GetString (0)} | {r.GetString (1)}\n");
        }
        using (var cmd = conn.CreateCommand ()) {
            cmd.CommandText = "SELECT name, seq FROM sqlite_sequence ORDER BY name";
            using var r = cmd.ExecuteReader ();
            while (r.Read ())
                sb.Append ($"SEQ | {r.GetString (0)} | {r.GetInt64 (1)}\n");
        }
        foreach (var p in new [] { "journal_mode", "foreign_keys" }) {
            using var cmd = conn.CreateCommand ();
            cmd.CommandText = $"PRAGMA {p}";
            sb.Append ($"{p}={cmd.ExecuteScalar ()}\n");
        }

        return sb.ToString ();
    }

    /// <summary>Applies Migrations[from..from+count) by hand (history rows included), mimicking an
    /// older app version's state. Uses the internal BookDatabaseSchema (InternalsVisibleTo).</summary>
    static void ApplyMigrationsManually (string dbPath, int from, int count) {
        using var conn = new SqliteConnection ("Data Source=" + dbPath);
        conn.Open ();
        ExecRaw (conn, "PRAGMA journal_mode = 'wal'");
        ExecRaw (conn, "PRAGMA foreign_keys = 0");

        EnsureTable (conn, BookDatabaseSchema.HistoryTable, BookDatabaseSchema.HistoryTableDdl);
        EnsureTable (conn, BookDatabaseSchema.LockTable, BookDatabaseSchema.LockTableDdl);

        for (int i = from; i < from + count; i++) {
            MigrationStep mig = BookDatabaseSchema.Migrations[i];
            using var tx = conn.BeginTransaction ();
            foreach (string sql in mig.Statements)
                ExecRaw (conn, tx, sql);
            using (var cmd = conn.CreateCommand ()) {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO __EFMigrationsHistory (""MigrationId"", ""ProductVersion"") VALUES (@p0, @p1)";
                cmd.Parameters.AddWithValue ("@p0", mig.Id);
                cmd.Parameters.AddWithValue ("@p1", BookDatabaseSchema.ProductVersion);
                cmd.ExecuteNonQuery ();
            }
            tx.Commit ();
        }

        ExecRaw (conn, "PRAGMA foreign_keys = 1");
    }

    static void EnsureTable (SqliteConnection conn, string name, string ddl) {
        bool exists = Convert.ToInt64 (Single (conn, @"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @p0", name)) > 0;
        if (!exists)
            ExecRaw (conn, ddl);
    }

    static List<string> ReadHistory (string dbPath) {
        using var conn = new SqliteConnection ("Data Source=" + dbPath);
        conn.Open ();
        return QueryStrings (conn, @"SELECT ""MigrationId"" FROM __EFMigrationsHistory ORDER BY ""MigrationId""");
    }

    SqliteConnection OpenRawDb () {
        var conn = new SqliteConnection ("Data Source=" + DbPath);
        conn.Open ();
        return conn;
    }

    static List<string> QueryStrings (SqliteConnection conn, string sql, params object[] args) {
        using var cmd = conn.CreateCommand ();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue ($"@p{i}", args[i]);
        using var rdr = cmd.ExecuteReader ();
        var list = new List<string> ();
        while (rdr.Read ())
            list.Add (rdr.GetString (0));
        return list;
    }

    static object? Single (SqliteConnection conn, string sql, params object[] args) {
        using var cmd = conn.CreateCommand ();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue ($"@p{i}", args[i]);
        return cmd.ExecuteScalar ();
    }

    static void ExecRaw (SqliteConnection conn, string sql, params object[] args) {
        using var cmd = conn.CreateCommand ();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue ($"@p{i}", args[i]);
        cmd.ExecuteNonQuery ();
    }

    static void ExecRaw (SqliteConnection conn, SqliteTransaction tx, string sql) {
        using var cmd = conn.CreateCommand ();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery ();
    }

    static (int notnull, string type) TableInfo (SqliteConnection conn, string table, string column) {
        using var cmd = conn.CreateCommand ();
        cmd.CommandText = @"SELECT ""notnull"", ""type"" FROM pragma_table_info (@p0) WHERE name = @p1";
        cmd.Parameters.AddWithValue ("@p0", table);
        cmd.Parameters.AddWithValue ("@p1", column);
        using var rdr = cmd.ExecuteReader ();
        Assert.True (rdr.Read ());
        return (rdr.GetInt32 (0), rdr.GetString (1));
    }

    static void AssertTrue (SqliteConnection conn, string sql) =>
        Assert.Equal (1L, Convert.ToInt64 (Single (conn, sql)));

    static void AssertFalse (SqliteConnection conn, string sql) =>
        Assert.Equal (0L, Convert.ToInt64 (Single (conn, sql)));
}