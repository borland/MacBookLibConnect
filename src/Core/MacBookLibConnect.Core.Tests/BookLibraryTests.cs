// Plan Task 9 acceptance tests: BookLibrary <-> hand-rolled BookDatabase repository adaptation
// (the EF Core call sites in the original BookLibrary.cs were replaced by BookDatabase methods
// per the mapping table in BookDatabase.cs's header; these tests exercise the adapted paths
// end-to-end against a real SQLite file: paged add via AddBookGraphs, eager-loading graphs via
// GetBooksWithGraphs/GetAllConversions, resync remove-marking + readd, chapter tree
// build/persist/load via ReplaceChapterInfo/LoadChapterInfoForBook, license persistence via
// UpdateLicenseAndChapters, persistent-state round-trips, and the account-alias CRUD).
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using core.audiamus.aux.ex;
using core.audiamus.booksdb;
using core.audiamus.booksdb.sqlite;
using core.audiamus.common;
using core.audiamus.connect;
using Json = core.audiamus.adb.json;

namespace MacBookLibConnect.Core.Tests;

public class BookLibraryTests : IDisposable {
    readonly string _dir;

    public BookLibraryTests () {
        _dir = Path.Combine (Path.GetTempPath (), "booklibrary-tests-" + Guid.NewGuid ().ToString ("N"));
        Directory.CreateDirectory (_dir);
    }

    public void Dispose () {
        try { Directory.Delete (_dir, true); } catch (IOException) { /* WAL leftovers: best effort */ }
    }

    static readonly ProfileId TestProfileId = new ProfileId (1, ERegion.us);

    async Task<BookLibrary> NewLibraryAsync () {
        bool ok = await BookDatabase.StartupAsync (_dir);
        Assert.True (ok);
        return new BookLibrary (_dir);
    }

    // A product exercising: pseudo-ASIN author (asin null), real-ASIN narrator, a component
    // relationship, a series relationship ("2.5" -> BookNumber 2 / SubNumber 5, sort 7),
    // a genre ladder, and a codec. (Task 12: title parameterized for the filename-truncation
    // test; the default keeps every existing call site unchanged.)
    static List<Json.Product> MakeProducts (string title = "Test Book") => new () {
        new Json.Product {
            asin = "B0TEST0001",
            title = title,
            runtime_length_min = 60,
            purchase_date = new DateTime (2024, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            content_delivery_type = "SinglePartBook",
            format_type = "unabridged",
            authors = new [] { new Json.Author { asin = null, name = "John Doe" } },
            narrators = new [] { new Json.Narrator { asin = "NARR00001", name = "Jane Doe" } },
            relationships = new [] {
                new Json.Relationship {
                    relationship_to_product = "child", relationship_type = "component",
                    asin = "B0TEST0002", title = "Test Book Part 1", sort = "1"
                },
                new Json.Relationship {
                    relationship_to_product = "parent", relationship_type = "series",
                    asin = "SER000001", title = "Test Series", sequence = "2.5", sort = "7"
                },
            },
            category_ladders = new [] {
                new Json.Category {
                    root = "Genres",
                    ladder = new [] { new Json.Ladder { id = "1001", name = "Literature" } }
                }
            },
            available_codecs = new [] { new Json.Codec { name = "aax" } },
        }
    };

    // ---------------------------------------------------------------- add + eager-loading graph

    [Fact]
    public async Task AddRemBooks_ThenGetBooks_ReturnsEagerlyLoadedGraph () {
        BookLibrary lib = await NewLibraryAsync ();

        await lib.AddRemBooksAsync (MakeProducts (), TestProfileId, resync: false);

        Book book = Assert.Single (lib.GetBooks (TestProfileId));

        // book scalars (addBook mapping)
        Assert.Equal ("B0TEST0001", book.Asin);
        Assert.Equal ("Test Book", book.Title);
        Assert.Equal (3600, book.RunTimeLengthSeconds);
        Assert.Equal (EDeliveryType.SinglePartBook, book.DeliveryType);
        Assert.Equal (true, book.Unabridged);

        // book-level conversion (addConversions): remote, bound to the profile
        Assert.NotNull (book.Conversion);
        Assert.Equal (EConversionState.remote, book.Conversion.State);
        Assert.Equal (1, book.Conversion.AccountId);
        Assert.Equal (ERegion.us, book.Conversion.Region);

        // component + its conversion (GetAllConversions/GetBooksWithGraphs eager wiring)
        Component comp = Assert.Single (book.Components);
        Assert.Equal ("B0TEST0002", comp.Asin);
        Assert.Equal (1, comp.PartNumber);
        Assert.NotNull (comp.Conversion);
        Assert.Equal (EConversionState.remote, comp.Conversion.State);
        Assert.Same (book, comp.Conversion.Component.Book);

        // pseudo-ASIN author (GetNextPseudoAsin) + real narrator
        Author author = Assert.Single (book.Authors);
        Assert.Equal ("John Doe", author.Name);
        Assert.Matches ("^[0-9]{7}$", author.Asin);
        Narrator narrator = Assert.Single (book.Narrators);
        Assert.Equal ("NARR00001", narrator.Asin);
        Assert.Contains (book, author.Books);

        // series (regex "2.5" -> 2.5, sort 7)
        SeriesBook sb = Assert.Single (book.Series);
        Assert.Equal ("SER000001", sb.Series.Asin);
        Assert.Equal (2, sb.BookNumber);
        Assert.Equal (5, sb.SubNumber);
        Assert.Equal (7, sb.Sort);
        Assert.Equal ("2.5", sb.SeqString);

        // genre ladder + rung (ExternalId-based comparison)
        Genre genre = Assert.Single (book.Genres);
        Assert.Equal (1001L, genre.ExternalId);
        Ladder ladder = Assert.Single (book.Ladders);
        Rung rung = Assert.Single (ladder.Rungs);
        Assert.Equal (1, rung.OrderIdx);
        Assert.Equal (1001L, rung.Genre.ExternalId);

        // codec
        Codec codec = Assert.Single (book.Codecs);
        Assert.Equal (ECodec.aax, codec.Name);
    }

    // ---------------------------------------------------------------- resync: remove-mark + readd

    [Fact]
    public async Task Resync_EmptyList_MarksRemoved_ThenReadd_RestoresRemote () {
        BookLibrary lib = await NewLibraryAsync ();
        await lib.AddRemBooksAsync (MakeProducts (), TestProfileId, resync: false);

        // resync with an empty library marks the book removed (removeBooks)
        await lib.AddRemBooksAsync (new List<Json.Product> (), TestProfileId, resync: true);

        BookLibrary lib2 = new BookLibrary (_dir);
        Book book = Assert.Single (lib2.GetBooks (TestProfileId));
        Assert.Equal (true, book.Deleted);
        Assert.Equal (EConversionState.unknown, book.Conversion.State);
        Assert.Equal (EConversionState.unknown, book.Components.Single ().Conversion.State);

        // re-add with resync clears the mark and restores state (readd)
        await lib.AddRemBooksAsync (MakeProducts (), TestProfileId, resync: true);

        BookLibrary lib3 = new BookLibrary (_dir);
        Book book2 = Assert.Single (lib3.GetBooks (TestProfileId));
        Assert.Equal (false, book2.Deleted);
        Assert.Equal (EConversionState.remote, book2.Conversion.State);
        Assert.Equal (EConversionState.remote, book2.Components.Single ().Conversion.State);
    }

    // ---------------------------------------------------------------- license + chapters

    // (Task 12: contentFormat parameterized for the setDownloadFilenameAndCodec branch tests;
    // the default keeps every existing call site unchanged.)
    static Json.ContentLicense MakeLicense (string contentFormat = "aax_44_128") => new Json.ContentLicense {
        voucher = new Json.Voucher { key = "KEY123", iv = "IV456" },
        content_metadata = new Json.ContentMetadata {
            content_url = new Json.ContentUrl { offline_url = "https://example.invalid/download" },
            content_reference = new Json.ContentReference {
                content_format = contentFormat,
                content_size_in_bytes = 12345
            },
            chapter_info = new Json.ChapterInfo {
                brandIntroDurationMs = 100,
                brandOutroDurationMs = 200,
                is_accurate = true,
                runtime_length_ms = 3600000,
                runtime_length_sec = 3600,
                chapters = new [] {
                    new Json.Chapter { title = "Ch 1", length_ms = 1000, start_offset_ms = 0 },
                    new Json.Chapter {
                        title = "Ch 2", length_ms = 2000, start_offset_ms = 1000,
                        chapters = new [] {
                            new Json.Chapter { title = "Ch 2.1", length_ms = 500, start_offset_ms = 1000 }
                        }
                    },
                }
            }
        }
    };

    [Fact]
    public async Task UpdateLicenseAndChapters_PersistsLicenseFilenameAndChapterTree () {
        BookLibrary lib = await NewLibraryAsync ();
        await lib.AddRemBooksAsync (MakeProducts (), TestProfileId, resync: false);

        Conversion conversion = Assert.Single (lib.GetBooks (TestProfileId)).Conversion;
        string dlldir = Path.Combine (_dir, "dl");
        conversion.DownloadFileName = dlldir;

        var aq = lib.UpdateLicenseAndChapters (MakeLicense (), conversion, EDownloadQuality.Normal);

        // quality derived from content_format "aax_44_128" (44 kHz -> 44100 after the *22050/22 shift)
        Assert.NotNull (aq);
        Assert.Equal (128, aq.BitRate);
        Assert.Equal (44100, aq.SampleRate);

        // in-memory state after the license update
        Assert.Equal (EConversionState.license_granted, conversion.State);
        Assert.Equal (Path.Combine (dlldir, "Test Book_B0TEST0001_LC_128_44100"), conversion.DownloadFileName);

        Book book = conversion.Book;
        Assert.Equal ("KEY123", book.LicenseKey);
        Assert.Equal ("IV456", book.LicenseIv);
        Assert.Equal (12345L, book.FileSizeBytes);
        Assert.Equal (3600, book.RunTimeLengthSeconds);
        Assert.Equal (ECodec.aax_44_128, book.FileCodec);
        Assert.Equal (EDownloadQuality.Normal, book.DownloadQuality);

        Assert.NotNull (book.ChapterInfo);
        Assert.Equal (100, book.ChapterInfo.BrandIntroDurationMs);
        Assert.Equal (3600000, book.ChapterInfo.RuntimeLengthMs);
        Assert.Equal (true, book.ChapterInfo.IsAccurate);

        // flattened tree: Ch 1, Ch 2, Ch 2.1 (sorted by start offset at each level)
        var accu = new List<List<ChapterExtract>> ();
        IEnumerable<Chapter> flat = lib.GetChaptersFlattened (book, accu);
        Assert.Equal (new [] { "Ch 1", "Ch 2", "Ch 2.1" }, flat.Select (c => c.Title));

        // persisted state, read back through a FRESH BookLibrary (forces DB reads, no cache)
        BookLibrary lib2 = new BookLibrary (_dir);
        Book book2 = Assert.Single (lib2.GetBooks (TestProfileId));
        Assert.Equal (EConversionState.license_granted, book2.Conversion.State);
        Assert.Equal (Path.Combine (dlldir, "Test Book_B0TEST0001_LC_128_44100"), book2.Conversion.DownloadFileName);
        Assert.Equal ("KEY123", book2.LicenseKey);
        Assert.Equal ("IV456", book2.LicenseIv);
        Assert.Equal (12345L, book2.FileSizeBytes);
        Assert.Equal (3600, book2.RunTimeLengthSeconds);

        // chapter tree survived ReplaceChapterInfo -> LoadChapterInfoForBook
        var accu2 = new List<List<ChapterExtract>> ();
        IEnumerable<Chapter> flat2 = lib2.GetChaptersFlattened (book2, accu2);
        Assert.Equal (new [] { "Ch 1", "Ch 2", "Ch 2.1" }, flat2.Select (c => c.Title));
    }

    // ---------------------------------------------------------------- setDownloadFilenameAndCodec
    // Plan Task 12 — naming-rule branch coverage the full-form test above does not reach:
    // {title20}_{asin}_LC[_{bitrate}[_{samplerate}]] (BookLibrary.cs setDownloadFilenameAndCodec,
    // verbatim port). All three go through the PUBLIC UpdateLicenseAndChapters path (no Core
    // visibility tweak needed — the method itself stays private as in the original).

    [Fact]
    public async Task UpdateLicenseAndChapters_TitleOver20Chars_TruncatedInFilename () {
        BookLibrary lib = await NewLibraryAsync ();
        // 40-char title; Prune leaves it unchanged (no invalid/doubtful chars), then
        // Substring (0, min (20, len)) -> "Audiobook With A Ver"
        await lib.AddRemBooksAsync (MakeProducts ("Audiobook With A Very Long Title Indeed"),
            TestProfileId, resync: false);

        Conversion conversion = Assert.Single (lib.GetBooks (TestProfileId)).Conversion;
        string dlldir = Path.Combine (_dir, "dl");
        conversion.DownloadFileName = dlldir;

        // codec still parses (aax_44_128) -> the quality suffix survives the truncation
        var aq = lib.UpdateLicenseAndChapters (MakeLicense (), conversion, EDownloadQuality.Normal);

        Assert.Equal (128, aq.BitRate);
        Assert.Equal (44100, aq.SampleRate);
        Assert.Equal (Path.Combine (dlldir, "Audiobook With A Ver_B0TEST0001_LC_128_44100"),
            conversion.DownloadFileName);
    }

    [Fact]
    public async Task UpdateLicenseAndChapters_CodecAaxWithoutQualityParts_FilenameEndsAtLC () {
        BookLibrary lib = await NewLibraryAsync ();
        await lib.AddRemBooksAsync (MakeProducts (), TestProfileId, resync: false);

        Conversion conversion = Assert.Single (lib.GetBooks (TestProfileId)).Conversion;
        string dlldir = Path.Combine (_dir, "dl");
        conversion.DownloadFileName = dlldir;

        // "aax" parses as ECodec but ToQuality returns default (name.SplitTrim ('_') has
        // < 3 parts) -> no _bitrate/_samplerate suffix; the codec IS still recorded
        var aq = lib.UpdateLicenseAndChapters (MakeLicense ("aax"), conversion, EDownloadQuality.Normal);

        Assert.Null (aq);
        Assert.Equal (Path.Combine (dlldir, "Test Book_B0TEST0001_LC"), conversion.DownloadFileName);
        Assert.Equal<ECodec?> (ECodec.aax, conversion.Book.FileCodec);
    }

    [Fact]
    public async Task UpdateLicenseAndChapters_UnparseableContentFormat_FilenameEndsAtLC_CodecUnset () {
        BookLibrary lib = await NewLibraryAsync ();
        await lib.AddRemBooksAsync (MakeProducts (), TestProfileId, resync: false);

        Conversion conversion = Assert.Single (lib.GetBooks (TestProfileId)).Conversion;
        string dlldir = Path.Combine (_dir, "dl");
        conversion.DownloadFileName = dlldir;

        // Enum.TryParse<ECodec> fails -> FileCodec untouched (null), no suffix, aq null
        var aq = lib.UpdateLicenseAndChapters (MakeLicense ("bogus_format"),
            conversion, EDownloadQuality.Normal);

        Assert.Null (aq);
        Assert.Equal (Path.Combine (dlldir, "Test Book_B0TEST0001_LC"), conversion.DownloadFileName);
        Assert.Null (conversion.Book.FileCodec);
    }

    // ---------------------------------------------------------------- persistent state round-trip

    [Fact]
    public async Task PersistentState_SaveGetRestore_RoundTrips () {
        BookLibrary lib = await NewLibraryAsync ();
        await lib.AddRemBooksAsync (MakeProducts (), TestProfileId, resync: false);

        Conversion conversion = Assert.Single (lib.GetBooks (TestProfileId)).Conversion;

        Assert.Equal (EConversionState.remote, lib.GetPersistentState (conversion));

        // _syncContext is null on the test thread -> SyncContextExtensions execute directly (Q7)
        lib.SavePersistentState (conversion, EConversionState.local_unlocked);

        BookLibrary lib2 = new BookLibrary (_dir);
        Assert.Equal (EConversionState.local_unlocked, lib2.GetPersistentState (conversion));

        Conversion fresh = new Conversion { Id = conversion.Id };
        lib.RestorePersistentState (fresh);
        Assert.Equal (EConversionState.local_unlocked, fresh.State);
    }

    // ---------------------------------------------------------------- account alias CRUD

    [Fact]
    public async Task AccountAlias_CreateSetListRemove_RoundTrips () {
        BookLibrary lib = await NewLibraryAsync ();
        var profile = new FakeProfile (new FakeCustomerInfo ("Customer One", "ACC-1"));

        // first call creates the account (FindAccountByAudibleId miss -> AddAccount)
        AccountAliasContext ctxt = lib.GetAccountId (profile, newAlias: false);
        Assert.True (ctxt.LocalId >= 1);
        Assert.Equal ("Customer One", ctxt.CustomerName);
        Assert.Empty (ctxt.Hashes);

        // account exists but has no alias yet (GetAccountAliases lists ALL accounts, like the original)
        AccountAlias early = Assert.Single (lib.GetAccountAliases ());
        Assert.Equal ("ACC-1", early.AccountId);
        Assert.Null (early.Alias);

        // set via the IProfileKey overload, then list
        lib.SetAccountAlias (new ProfileKey ((uint)ctxt.LocalId, ERegion.us, "ACC-1"), "Alias One");
        AccountAlias alias = Assert.Single (lib.GetAccountAliases ());
        Assert.Equal ("ACC-1", alias.AccountId);
        Assert.Equal ("Alias One", alias.Alias);

        // existing alias + !newAlias -> alias returned, no name/hashes
        AccountAliasContext ctxt2 = lib.GetAccountId (profile, newAlias: false);
        Assert.Equal ("Alias One", ctxt2.Alias);
        Assert.Null (ctxt2.CustomerName);
        Assert.Null (ctxt2.Hashes);

        // newAlias -> asks for a fresh alias, keeps the current one visible, offers checksums
        AccountAliasContext ctxt3 = lib.GetAccountId (profile, newAlias: true);
        Assert.Equal ("Alias One", ctxt3.Alias);
        Assert.Equal ("Customer One", ctxt3.CustomerName);
        Assert.Equal (new [] { "Alias One".Checksum32 () }, ctxt3.Hashes);

        // remove (FindAccountByAudibleId + DeleteAccount), then gone
        Assert.True (lib.RemoveAccountId (new ProfileKey ((uint)ctxt.LocalId, ERegion.us, "ACC-1")));
        Assert.Empty (lib.GetAccountAliases ());
        Assert.False (lib.RemoveAccountId (new ProfileKey ((uint)ctxt.LocalId, ERegion.us, "ACC-1")));
    }

    // ---------------------------------------------------------------- stubs

    sealed class FakeCustomerInfo : ICustomerInfo {
        public string Name { get; }
        public string AccountId { get; }
        public FakeCustomerInfo (string name, string accountId) {
            Name = name;
            AccountId = accountId;
        }
    }

    sealed class FakeProfile : IProfile {
        public uint Id => 0;
        public bool PreAmazon => false;
        public ERegion Region => ERegion.us;
        public IAuthorization Authorization => null;
        public ICustomerInfo CustomerInfo { get; }
        public IDeviceInfo DeviceInfo => null;
        public ITokenBearer Token => null;
        public IEnumerable<KeyValuePair<string, string>> Cookies => null;
        public string PrivateKey => null;
        public string AdpToken => null;
        public string StoreAuthentCookie => null;
        public FakeProfile (ICustomerInfo customerInfo) => CustomerInfo = customerInfo;
        public void Refresh (ITokenBearer token) { }
    }
}