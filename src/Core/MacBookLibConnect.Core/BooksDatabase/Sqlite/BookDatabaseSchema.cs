// Ported from src/BooksDatabase.core/BooksDbContext.cs (schema definition) and
// src/BooksDatabase.core/Migrations/*.cs (the five EF Core migrations) — the original
// BookDbContextModelSnapshot.cs was used only as a cross-check.
//
// DEVIATIONS (plan Section 5 Q1: EF Core is forbidden for Native AOT, so the EF Core
// migrations are replayed as hand-written plain SQL instead of being run by EF):
//
//  1. The five EF migrations are reproduced here as ordered lists of SQL statements and
//     replayed verbatim by BookDatabase.ApplyMigrations. Ground truth for "verbatim" was
//     captured by running the REAL EF Core 9.0.21 migrations (original sources, unmodified,
//     in a scratch project outside this repo) and dumping sqlite_master:
//       - 24 named tables (21 domain + __EFMigrationsHistory + __EFMigrationsLock +
//         sqlite_sequence), 24 IX_ indexes + 9 automatic sqlite_autoindex_* entries,
//       - __EFMigrationsHistory rows: the 5 migration IDs below with ProductVersion "9.0.21",
//       - journal_mode = wal (the EF SQLite provider issues "PRAGMA journal_mode = 'wal'";
//         BookDatabase mirrors that on every connection open),
//       - foreign_keys = 1 (Microsoft.Data.Sqlite default; the EF provider relies on it).
//     A test (BooksDatabaseSqliteTests) diffs the generated sqlite_master against the
//     ground-truth dump text-for-text.
//
//  2. Column order quirks are reproduced because the same operations are replayed:
//       - M3 (ChapterTree) and M4 (NullableDeleted) require SQLite table rebuilds (EF does
//         them for FK/delete-behavior changes and DropColumn). EF's rebuilt tables list the
//         primary key first and the remaining columns alphabetically; the non-rebuilt tables
//         keep InitialCreate declaration order, with ALTER-added columns appended in place
//         (Components.DownloadQuality after BookId; SeriesBooks.Sequence/Sort after SubNumber;
//         Books.DownloadQuality last). The replayed rebuilds below produce exactly that text.
//       - Rebuild side effect: the "INSERT INTO ef_temp_x SELECT ..." of a rebuild creates a
//         sqlite_sequence row (seq = 0 on an empty DB) even when it copies zero rows, and
//         RENAME TO carries it over. Ground truth (empty EF DB): sqlite_sequence contains
//         exactly Books|0, ChapterInfos|0, Chapters|0, Conversions|0. The replay reproduces
//         this automatically because it issues the same INSERT/RENAME statements.
//       - EF's actual M3/M4 issue several rebuilds per table (one per FK/column operation);
//         this port consolidates each table's net result into ONE rebuild per migration.
//         Intermediate states are not observable after the fact; the final sqlite_master text
//         and the sqlite_sequence rows are identical (verified by the diff test).
//
//  3. EF Core 9 also creates an inert "__EFMigrationsLock" table (used by its
//     IMigrationsDatabaseLock to serialize concurrent migrators). It is created here empty,
//     purely for layout fidelity with existing databases. Write serialization in this port is
//     the in-process lock inside BookDatabase (Q7 resolution) — see BookDatabase.cs.
//
//  4. Type storage formats match the EF SQLite provider (verified empirically against a
//     probe database): DateTime -> TEXT "yyyy-MM-dd HH:mm:ss.FFFFFFF" (trailing fraction
//     zeros trimmed; Kind is preserved as wall time and read back as Unspecified),
//     bool -> INTEGER 0/1, float -> REAL (stored with float->double expansion),
//     enums -> INTEGER (0-based), null -> NULL. Conversion/mapping lives in BookDatabase.cs.
//
//  5. No reflection, no expression trees, no EF assemblies: plain parameterized SQL only
//     (AOT-safe; the native library is SQLitePCLRaw.bundle_e_sqlite3 — verify at Task 11
//     publish with the Native AOT trim/PublishAot settings).
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;

namespace core.audiamus.booksdb.sqlite {

  /// <summary>One EF migration replayed as an ordered list of plain SQL statements.</summary>
  internal sealed class MigrationStep {
    public string Id { get; }
    public string[] Statements { get; }

    public MigrationStep (string id, string[] statements) {
      Id = id;
      Statements = statements;
    }
  }

  internal static class BookDatabaseSchema {

    /// <summary>ProductVersion stored in __EFMigrationsHistory by the original EF 9.0.21 runs.</summary>
    public const string ProductVersion = "9.0.21";

    public const string HistoryTable = "__EFMigrationsHistory";
    public const string LockTable = "__EFMigrationsLock";

    public static readonly string HistoryTableDdl = CreateTable (
      HistoryTable,
      new [] {
        ColPk ("MigrationId", "TEXT", "PK___EFMigrationsHistory"),
        Col ("ProductVersion", "TEXT", false),
      },
      null);

    // __EFMigrationsLock is created by the EF runtime (not by any of the five migrations),
    // and its runtime-generated DDL uses CRLF line endings — reproduced verbatim so the
    // generated sqlite_master matches the ground-truth dump byte-for-byte.
    public static readonly string LockTableDdl =
      "CREATE TABLE \"__EFMigrationsLock\" (\r\n"
      + "    \"Id\" INTEGER NOT NULL CONSTRAINT \"PK___EFMigrationsLock\" PRIMARY KEY,\r\n"
      + "    \"Timestamp\" TEXT NOT NULL\r\n"
      + ")";

    /// <summary>The five migrations in the original order (EF orders by MigrationId).</summary>
    public static readonly MigrationStep[] Migrations = {
      new MigrationStep ("20220107145340_InitialCreate", InitialCreate ()),
      new MigrationStep ("20220119172449_SeriesSeq", SeriesSeq ()),
      new MigrationStep ("20220122181409_ChapterTree", ChapterTree ()),
      new MigrationStep ("20220210175323_NullableDeleted", NullableDeleted ()),
      new MigrationStep ("20220219161122_DownloadQuality", DownloadQuality ()),
    };

    // ---------------------------------------------------------------- statements

    private static string[] InitialCreate () {
      var sql = new List<string> {
        CreateTable ("Accounts",
          new [] { AiPk ("PK_Accounts"), Col ("Alias", "TEXT", true), Col ("AudibleId", "TEXT", true) },
          null),
        CreateTable ("Authors",
          new [] { AiPk ("PK_Authors"), Col ("Asin", "TEXT", true), Col ("Name", "TEXT", true) },
          null),
        CreateTable ("Books",
          new [] {
            AiPk ("PK_Books"),
            Col ("Asin", "TEXT", true),
            Col ("Title", "TEXT", true),
            Col ("Subtitle", "TEXT", true),
            Col ("PublisherName", "TEXT", true),
            Col ("PublisherSummary", "TEXT", true),
            Col ("MerchandisingSummary", "TEXT", true),
            Col ("AverageRating", "REAL", true),
            Col ("RunTimeLengthSeconds", "INTEGER", true),
            Col ("FileSizeBytes", "INTEGER", true),
            Col ("SampleRate", "INTEGER", true),
            Col ("BitRate", "INTEGER", true),
            Col ("FileCodec", "INTEGER", true),
            Col ("DeliveryType", "INTEGER", true),
            Col ("Unabridged", "INTEGER", true),
            Col ("AdultProduct", "INTEGER", true),
            Col ("PurchaseDate", "TEXT", true),
            Col ("ReleaseDate", "TEXT", true),
            Col ("Language", "TEXT", true),
            Col ("CoverImageUrl", "TEXT", true),
            Col ("CoverImageFile", "TEXT", true),
            Col ("Sku", "TEXT", true),
            Col ("SkuLite", "TEXT", true),
            Col ("LicenseKey", "TEXT", true),
            Col ("LicenseIv", "TEXT", true),
            Col ("Removed", "INTEGER", false),
          },
          null),
        CreateTable ("Codecs",
          new [] { AiPk ("PK_Codecs"), Col ("Name", "INTEGER", false) },
          null),
        CreateTable ("Genres",
          new [] { AiPk ("PK_Genres"), Col ("ExternalId", "INTEGER", false), Col ("Name", "TEXT", true) },
          null),
        CreateTable ("Ladders",
          new [] { AiPk ("PK_Ladders") },
          null),
        CreateTable ("Narrators",
          new [] { AiPk ("PK_Narrators"), Col ("Asin", "TEXT", true), Col ("Name", "TEXT", true) },
          null),
        CreateTable ("PseudoAsins",
          new [] { IntPk ("PK_PseudoAsins"), Col ("LatestId", "INTEGER", false) },
          null),
        CreateTable ("Series",
          new [] { AiPk ("PK_Series"), Col ("Asin", "TEXT", true), Col ("Title", "TEXT", true), Col ("Sku", "TEXT", true), Col ("SkuLite", "TEXT", true) },
          null),
        CreateTable ("AuthorBook",
          new [] { Col ("AuthorsId", "INTEGER", false), Col ("BooksId", "INTEGER", false) },
          new [] {
            Pk ("PK_AuthorBook", "AuthorsId", "BooksId"),
            Fk ("FK_AuthorBook_Authors_AuthorsId", "AuthorsId", "Authors", "Id", "CASCADE"),
            Fk ("FK_AuthorBook_Books_BooksId", "BooksId", "Books", "Id", "CASCADE"),
          }),
        CreateTable ("Components",
          new [] {
            AiPk ("PK_Components"),
            Col ("Asin", "TEXT", true),
            Col ("Title", "TEXT", true),
            Col ("PartNumber", "INTEGER", false),
            Col ("RunTimeLengthSeconds", "INTEGER", true),
            Col ("FileSizeBytes", "INTEGER", true),
            Col ("SampleRate", "INTEGER", true),
            Col ("BitRate", "INTEGER", true),
            Col ("FileCodec", "INTEGER", true),
            Col ("Sku", "TEXT", true),
            Col ("SkuLite", "TEXT", true),
            Col ("LicenseKey", "TEXT", true),
            Col ("LicenseIv", "TEXT", true),
            Col ("BookId", "INTEGER", false),
          },
          new [] {
            Fk ("FK_Components_Books_BookId", "BookId", "Books", "Id", "CASCADE"),
          }),
        CreateTable ("BookCodec",
          new [] { Col ("BooksId", "INTEGER", false), Col ("CodecsId", "INTEGER", false) },
          new [] {
            Pk ("PK_BookCodec", "BooksId", "CodecsId"),
            Fk ("FK_BookCodec_Books_BooksId", "BooksId", "Books", "Id", "CASCADE"),
            Fk ("FK_BookCodec_Codecs_CodecsId", "CodecsId", "Codecs", "Id", "CASCADE"),
          }),
        CreateTable ("BookGenre",
          new [] { Col ("BooksId", "INTEGER", false), Col ("GenresId", "INTEGER", false) },
          new [] {
            Pk ("PK_BookGenre", "BooksId", "GenresId"),
            Fk ("FK_BookGenre_Books_BooksId", "BooksId", "Books", "Id", "CASCADE"),
            Fk ("FK_BookGenre_Genres_GenresId", "GenresId", "Genres", "Id", "CASCADE"),
          }),
        CreateTable ("Rungs",
          new [] { Col ("OrderIdx", "INTEGER", false), Col ("GenreId", "INTEGER", false) },
          new [] {
            Pk ("PK_Rungs", "OrderIdx", "GenreId"),
            Fk ("FK_Rungs_Genres_GenreId", "GenreId", "Genres", "Id", "CASCADE"),
          }),
        CreateTable ("BookLadder",
          new [] { Col ("BooksId", "INTEGER", false), Col ("LaddersId", "INTEGER", false) },
          new [] {
            Pk ("PK_BookLadder", "BooksId", "LaddersId"),
            Fk ("FK_BookLadder_Books_BooksId", "BooksId", "Books", "Id", "CASCADE"),
            Fk ("FK_BookLadder_Ladders_LaddersId", "LaddersId", "Ladders", "Id", "CASCADE"),
          }),
        CreateTable ("BookNarrator",
          new [] { Col ("BooksId", "INTEGER", false), Col ("NarratorsId", "INTEGER", false) },
          new [] {
            Pk ("PK_BookNarrator", "BooksId", "NarratorsId"),
            Fk ("FK_BookNarrator_Books_BooksId", "BooksId", "Books", "Id", "CASCADE"),
            Fk ("FK_BookNarrator_Narrators_NarratorsId", "NarratorsId", "Narrators", "Id", "CASCADE"),
          }),
        CreateTable ("SeriesBooks",
          new [] { Col ("SeriesId", "INTEGER", false), Col ("BookId", "INTEGER", false), Col ("BookNumber", "INTEGER", false), Col ("SubNumber", "INTEGER", true) },
          new [] {
            Pk ("PK_SeriesBooks", "SeriesId", "BookId"),
            Fk ("FK_SeriesBooks_Books_BookId", "BookId", "Books", "Id", "CASCADE"),
            Fk ("FK_SeriesBooks_Series_SeriesId", "SeriesId", "Series", "Id", "CASCADE"),
          }),
        CreateTable ("ChapterInfos",
          new [] {
            AiPk ("PK_ChapterInfos"),
            Col ("BrandIntroDurationMs", "INTEGER", false),
            Col ("BrandOutroDurationMs", "INTEGER", false),
            Col ("RuntimeLengthMs", "INTEGER", false),
            Col ("IsAccurate", "INTEGER", true),
            Col ("BookId", "INTEGER", true),
            Col ("ComponentId", "INTEGER", true),
          },
          new [] {
            Fk ("FK_ChapterInfos_Books_BookId", "BookId", "Books", "Id", "RESTRICT"),
            Fk ("FK_ChapterInfos_Components_ComponentId", "ComponentId", "Components", "Id", "RESTRICT"),
          }),
        CreateTable ("Conversions",
          new [] {
            AiPk ("PK_Conversions"),
            Col ("State", "INTEGER", false),
            Col ("LastUpdate", "TEXT", false),
            Col ("DownloadFileName", "TEXT", true),
            Col ("DestDirectory", "TEXT", true),
            Col ("ConvMode", "INTEGER", true),
            Col ("ConvFormat", "INTEGER", true),
            Col ("Mp4AAudio", "INTEGER", true),
            Col ("AveTrackLengthMinutes", "INTEGER", true),
            Col ("NamedChapters", "INTEGER", true),
            Col ("ChapterMarkAdjusting", "INTEGER", true),
            Col ("PreferEmbChapMarks", "INTEGER", true),
            Col ("VariableBitRate", "INTEGER", true),
            Col ("ReducedBitRate", "INTEGER", true),
            Col ("ShortChapDurSeconds", "INTEGER", true),
            Col ("VeryShortChapDurSeconds", "INTEGER", true),
            Col ("AccountId", "INTEGER", false),
            Col ("Region", "INTEGER", false),
            Col ("BookId", "INTEGER", true),
            Col ("ComponentId", "INTEGER", true),
          },
          new [] {
            Fk ("FK_Conversions_Books_BookId", "BookId", "Books", "Id", "RESTRICT"),
            Fk ("FK_Conversions_Components_ComponentId", "ComponentId", "Components", "Id", "RESTRICT"),
          }),
        CreateTable ("LadderRung",
          new [] { Col ("LaddersId", "INTEGER", false), Col ("RungsOrderIdx", "INTEGER", false), Col ("RungsGenreId", "INTEGER", false) },
          new [] {
            Pk ("PK_LadderRung", "LaddersId", "RungsOrderIdx", "RungsGenreId"),
            Fk ("FK_LadderRung_Ladders_LaddersId", "LaddersId", "Ladders", "Id", "CASCADE"),
            FkMulti ("FK_LadderRung_Rungs_RungsOrderIdx_RungsGenreId",
              new [] { "RungsOrderIdx", "RungsGenreId" }, "Rungs", new [] { "OrderIdx", "GenreId" }, "CASCADE"),
          }),
        CreateTable ("Chapters",
          new [] {
            AiPk ("PK_Chapters"),
            Col ("LengthMs", "INTEGER", false),
            Col ("StartOffsetMs", "INTEGER", false),
            Col ("Title", "TEXT", true),
            Col ("ChapterInfoId", "INTEGER", false),
          },
          new [] {
            Fk ("FK_Chapters_ChapterInfos_ChapterInfoId", "ChapterInfoId", "ChapterInfos", "Id", "CASCADE"),
          }),
        // indexes (InitialCreate created 23; IX_Chapters_ParentChapterId comes with ChapterTree)
        Index ("IX_AuthorBook_BooksId", "AuthorBook", "BooksId", false),
        Index ("IX_Authors_Asin", "Authors", "Asin", true),
        Index ("IX_Authors_Name", "Authors", "Name", false),
        Index ("IX_BookCodec_CodecsId", "BookCodec", "CodecsId", false),
        Index ("IX_BookGenre_GenresId", "BookGenre", "GenresId", false),
        Index ("IX_BookLadder_LaddersId", "BookLadder", "LaddersId", false),
        Index ("IX_BookNarrator_NarratorsId", "BookNarrator", "NarratorsId", false),
        Index ("IX_Books_Asin", "Books", "Asin", true),
        Index ("IX_Books_PurchaseDate", "Books", "PurchaseDate", false),
        Index ("IX_ChapterInfos_BookId", "ChapterInfos", "BookId", true),
        Index ("IX_ChapterInfos_ComponentId", "ChapterInfos", "ComponentId", true),
        Index ("IX_Chapters_ChapterInfoId", "Chapters", "ChapterInfoId", false),
        Index ("IX_Components_Asin", "Components", "Asin", true),
        Index ("IX_Components_BookId", "Components", "BookId", false),
        Index ("IX_Conversions_BookId", "Conversions", "BookId", true),
        Index ("IX_Conversions_ComponentId", "Conversions", "ComponentId", true),
        Index ("IX_Genres_ExternalId", "Genres", "ExternalId", true),
        IndexMulti ("IX_LadderRung_RungsOrderIdx_RungsGenreId", "LadderRung", new [] { "RungsOrderIdx", "RungsGenreId" }, false),
        Index ("IX_Narrators_Asin", "Narrators", "Asin", true),
        Index ("IX_Narrators_Name", "Narrators", "Name", false),
        Index ("IX_Rungs_GenreId", "Rungs", "GenreId", false),
        Index ("IX_Series_Asin", "Series", "Asin", true),
        Index ("IX_SeriesBooks_BookId", "SeriesBooks", "BookId", false),
      };
      return sql.ToArray ();
    }

    private static string[] SeriesSeq () => new [] {
      "ALTER TABLE \"SeriesBooks\" ADD COLUMN \"Sequence\" TEXT NULL",
      "ALTER TABLE \"SeriesBooks\" ADD COLUMN \"Sort\" INTEGER NULL",
    };

    private static string[] ChapterTree () {
      var sql = new List<string> {
        "PRAGMA foreign_keys = 0",
      };
      sql.AddRange (Rebuild ("ChapterInfos",
        new [] {
          AiPk ("PK_ChapterInfos"),
          Col ("BookId", "INTEGER", true),
          Col ("BrandIntroDurationMs", "INTEGER", false),
          Col ("BrandOutroDurationMs", "INTEGER", false),
          Col ("ComponentId", "INTEGER", true),
          Col ("IsAccurate", "INTEGER", true),
          Col ("RuntimeLengthMs", "INTEGER", false),
        },
        new [] {
          Fk ("FK_ChapterInfos_Books_BookId", "BookId", "Books", "Id", "CASCADE"),
          Fk ("FK_ChapterInfos_Components_ComponentId", "ComponentId", "Components", "Id", "CASCADE"),
        },
        // copy columns (same names as the InitialCreate version; ParentChapterId-era FKs changed only)
        new [] { "Id", "BookId", "BrandIntroDurationMs", "BrandOutroDurationMs", "ComponentId", "IsAccurate", "RuntimeLengthMs" },
        new [] {
          Index ("IX_ChapterInfos_BookId", "ChapterInfos", "BookId", true),
          Index ("IX_ChapterInfos_ComponentId", "ChapterInfos", "ComponentId", true),
        }));
      sql.AddRange (Rebuild ("Conversions",
        new [] {
          AiPk ("PK_Conversions"),
          Col ("AccountId", "INTEGER", false),
          Col ("AveTrackLengthMinutes", "INTEGER", true),
          Col ("BookId", "INTEGER", true),
          Col ("ChapterMarkAdjusting", "INTEGER", true),
          Col ("ComponentId", "INTEGER", true),
          Col ("ConvFormat", "INTEGER", true),
          Col ("ConvMode", "INTEGER", true),
          Col ("DestDirectory", "TEXT", true),
          Col ("DownloadFileName", "TEXT", true),
          Col ("LastUpdate", "TEXT", false),
          Col ("Mp4AAudio", "INTEGER", true),
          Col ("NamedChapters", "INTEGER", true),
          Col ("PreferEmbChapMarks", "INTEGER", true),
          Col ("ReducedBitRate", "INTEGER", true),
          Col ("Region", "INTEGER", false),
          Col ("ShortChapDurSeconds", "INTEGER", true),
          Col ("State", "INTEGER", false),
          Col ("VariableBitRate", "INTEGER", true),
          Col ("VeryShortChapDurSeconds", "INTEGER", true),
        },
        new [] {
          Fk ("FK_Conversions_Books_BookId", "BookId", "Books", "Id", "CASCADE"),
          Fk ("FK_Conversions_Components_ComponentId", "ComponentId", "Components", "Id", "CASCADE"),
        },
        new [] { "Id", "AccountId", "AveTrackLengthMinutes", "BookId", "ChapterMarkAdjusting", "ComponentId", "ConvFormat", "ConvMode", "DestDirectory", "DownloadFileName", "LastUpdate", "Mp4AAudio", "NamedChapters", "PreferEmbChapMarks", "ReducedBitRate", "Region", "ShortChapDurSeconds", "State", "VariableBitRate", "VeryShortChapDurSeconds" },
        new [] {
          Index ("IX_Conversions_BookId", "Conversions", "BookId", true),
          Index ("IX_Conversions_ComponentId", "Conversions", "ComponentId", true),
        }));
      sql.AddRange (Rebuild ("Chapters",
        new [] {
          AiPk ("PK_Chapters"),
          Col ("ChapterInfoId", "INTEGER", true),
          Col ("LengthMs", "INTEGER", false),
          Col ("ParentChapterId", "INTEGER", true),
          Col ("StartOffsetMs", "INTEGER", false),
          Col ("Title", "TEXT", true),
        },
        new [] {
          Fk ("FK_Chapters_ChapterInfos_ChapterInfoId", "ChapterInfoId", "ChapterInfos", "Id", "CASCADE"),
          Fk ("FK_Chapters_Chapters_ParentChapterId", "ParentChapterId", "Chapters", "Id", "CASCADE"),
        },
        // ParentChapterId did not exist in the InitialCreate version -> copied as NULL
        new [] { "Id", "ChapterInfoId", "LengthMs", "StartOffsetMs", "Title" },
        new [] {
          Index ("IX_Chapters_ChapterInfoId", "Chapters", "ChapterInfoId", false),
          Index ("IX_Chapters_ParentChapterId", "Chapters", "ParentChapterId", false),
        }));
      sql.Add ("PRAGMA foreign_keys = 1");
      return sql.ToArray ();
    }

    private static string[] NullableDeleted () {
      var sql = new List<string> {
        "PRAGMA foreign_keys = 0",
      };
      sql.AddRange (Rebuild ("Books",
        new [] {
          AiPk ("PK_Books"),
          Col ("AdultProduct", "INTEGER", true),
          Col ("Asin", "TEXT", true),
          Col ("AverageRating", "REAL", true),
          Col ("BitRate", "INTEGER", true),
          Col ("CoverImageFile", "TEXT", true),
          Col ("CoverImageUrl", "TEXT", true),
          Col ("Deleted", "INTEGER", true),
          Col ("DeliveryType", "INTEGER", true),
          Col ("FileCodec", "INTEGER", true),
          Col ("FileSizeBytes", "INTEGER", true),
          Col ("Language", "TEXT", true),
          Col ("LicenseIv", "TEXT", true),
          Col ("LicenseKey", "TEXT", true),
          Col ("MerchandisingSummary", "TEXT", true),
          Col ("PublisherName", "TEXT", true),
          Col ("PublisherSummary", "TEXT", true),
          Col ("PurchaseDate", "TEXT", true),
          Col ("ReleaseDate", "TEXT", true),
          Col ("RunTimeLengthSeconds", "INTEGER", true),
          Col ("SampleRate", "INTEGER", true),
          Col ("Sku", "TEXT", true),
          Col ("SkuLite", "TEXT", true),
          Col ("Subtitle", "TEXT", true),
          Col ("Title", "TEXT", true),
          Col ("Unabridged", "INTEGER", true),
        },
        null,
        // Removed (InitialCreate) is dropped; Deleted is new -> NULL for existing rows
        new [] { "Id", "AdultProduct", "Asin", "AverageRating", "BitRate", "CoverImageFile", "CoverImageUrl", "DeliveryType", "FileCodec", "FileSizeBytes", "Language", "LicenseIv", "LicenseKey", "MerchandisingSummary", "PublisherName", "PublisherSummary", "PurchaseDate", "ReleaseDate", "RunTimeLengthSeconds", "SampleRate", "Sku", "SkuLite", "Subtitle", "Title", "Unabridged" },
        new [] {
          Index ("IX_Books_Asin", "Books", "Asin", true),
          Index ("IX_Books_PurchaseDate", "Books", "PurchaseDate", false),
        }));
      sql.Add ("PRAGMA foreign_keys = 1");
      return sql.ToArray ();
    }

    private static string[] DownloadQuality () => new [] {
      "ALTER TABLE \"Components\" ADD COLUMN \"DownloadQuality\" INTEGER NULL",
      "ALTER TABLE \"Books\" ADD COLUMN \"DownloadQuality\" INTEGER NULL",
    };

    // ---------------------------------------------------------------- DDL builders
    // Text style matches the EF Core SQLite migration generator byte-for-byte:
    // 4-space indented columns, one per line, explicit NULL / NOT NULL, "\n)" terminator.

    private static string AiPk (string pkName) =>
      $"\"Id\" INTEGER NOT NULL CONSTRAINT \"{pkName}\" PRIMARY KEY AUTOINCREMENT";

    private static string IntPk (string pkName) =>
      $"\"Id\" INTEGER NOT NULL CONSTRAINT \"{pkName}\" PRIMARY KEY";

    private static string Col (string name, string type, bool nullable) =>
      $"\"{name}\" {type} {(nullable ? "NULL" : "NOT NULL")}";

    // EF inlines single-column PRIMARY KEY constraints into the column definition (no column
    // list); composite PKs are separate table constraints (see Pk below).
    private static string ColPk (string name, string type, string pkName) =>
      $"\"{name}\" {type} NOT NULL CONSTRAINT \"{pkName}\" PRIMARY KEY";

    private static string Pk (string name, params string[] columns) =>
      $"CONSTRAINT \"{name}\" PRIMARY KEY ({QuoteList (columns)})";

    private static string Fk (string name, string column, string table, string principal, string onDelete) =>
      $"CONSTRAINT \"{name}\" FOREIGN KEY ({QuoteList (new [] { column })}) REFERENCES {Quote (table)} ({Quote (principal)}) ON DELETE {onDelete}";

    private static string FkMulti (string name, string[] columns, string table, string[] principal, string onDelete) =>
      $"CONSTRAINT \"{name}\" FOREIGN KEY ({QuoteList (columns)}) REFERENCES {Quote (table)} ({QuoteList (principal)}) ON DELETE {onDelete}";

    private static string CreateTable (string name, string[] columns, string[] constraints) =>
      "CREATE TABLE " + Quote (name) + " (\n    "
      + string.Join (",\n    ", columns)
      + (constraints is null || constraints.Length == 0
        ? string.Empty
        : ",\n    " + string.Join (",\n    ", constraints))
      + "\n)";

    private static string Index (string name, string table, string column, bool unique) =>
      IndexMulti (name, table, new [] { column }, unique);

    private static string IndexMulti (string name, string table, string[] columns, bool unique) =>
      $"CREATE {(unique ? "UNIQUE " : string.Empty)}INDEX {Quote (name)} ON {Quote (table)} ({QuoteList (columns)})";

    /// <summary>
    /// EF-style SQLite table rebuild: create ef_temp_&lt;table&gt; with the final definition,
    /// copy the mapped columns, drop the old table, rename, then recreate the table's indexes.
    /// </summary>
    private static IEnumerable<string> Rebuild (string table, string[] columns, string[] constraints, string[] copyColumns, string[] recreateIndexes) {
      string temp = "ef_temp_" + table;
      yield return CreateTable (temp, columns, constraints);
      yield return $"INSERT INTO {Quote (temp)} ({QuoteList (copyColumns)}) SELECT {QuoteList (copyColumns)} FROM {Quote (table)}";
      yield return $"DROP TABLE {Quote (table)}";
      yield return $"ALTER TABLE {Quote (temp)} RENAME TO {Quote (table)}";
      foreach (string index in recreateIndexes)
        yield return index;
    }

    private static string Quote (string identifier) => "\"" + identifier + "\"";

    private static string QuoteList (string[] identifiers) => string.Join (", ", identifiers.Select (Quote));
  }
}