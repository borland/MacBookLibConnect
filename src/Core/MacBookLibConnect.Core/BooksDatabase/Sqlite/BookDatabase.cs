// Ported from src/BooksDatabase.core/BooksDbContext.cs (the data-access half: StartupAsync,
// backup, compact, GetNextPseudoAsin, and the EF Core query/mutation surface used by
// src/Connect.lib.core/BookLibrary.cs) — REPLACED by a hand-rolled SQLite data layer because
// plan Section 5 Q1 forbids EF Core (Native AOT). The schema itself lives in
// BookDatabaseSchema.cs (replayed EF migrations); this file is the repository.
//
// EF-CALL-SITE -> REPOSITORY-METHOD MAPPING (BookLibrary.cs is Task 10 and is NOT ported here;
// this table is the contract Task 10 must honor when porting it — every EF call site in
// BookLibrary.cs is covered):
//
//   BookLibrary.cs site                                   -> BookDatabase method(s)
//   ---------------------------------------------------      ------------------------------------
//   BooksDbContext.StartupAsync                            -> BookDatabase.StartupAsync (static)
//   GetBooks (Include chain + profile filter)              -> GetBooksWithGraphs (filter stays in BookLibrary)
//   AddCoverImages                                         -> GetAllBooks + UpdateBooks
//   GetAccountAliases / getAliasHashes                     -> GetAccounts
//   GetAccountId (lookup + create)                         -> FindAccountByAudibleId / AddAccount
//   RemoveAccountId                                        -> FindAccountByAudibleId + DeleteAccount
//   setAccountAlias                                        -> FindAccountById + UpdateAccount
//   SaveFileNameSuffix / SavePersistentState /
//     UpdateLicenseAndChapters (conversion fields)         -> UpdateConversion (or FindConversionById first)
//   RestorePersistentState / GetPersistentState            -> FindConversionById
//   UpdateComponentProduct                                 -> UpdateComponents
//   GetChapters + getChapters (recursive Collection.Load)  -> LoadChapterInfoForBook / LoadChapterInfoForComponent
//   UpdateLicenseAndChapters (book/component fields)       -> UpdateBook / UpdateComponent
//   addChapters                                            -> ReplaceChapterInfo(Book|Component, ChapterInfo)
//   CheckUpdateFilesAndState                               -> GetAllConversions + UpdateConversions
//   addRemBooks (BookCompositeLists construction)          -> GetBookAsins, GetAllConversions, GetAllComponents,
//        GetSeries, GetSeriesBooks, GetAuthors, GetNarrators, GetGenres, GetLadders, GetRungs, GetCodecs
//   addPageBooks (one SaveChanges per page)                 -> AddBookGraphs (one transaction per batch)
//   addPersons (pseudo ASINs)                              -> GetNextPseudoAsin / GetNextPseudoAsin<T>
//   readd / removeBooks                                    -> UpdateBook + UpdateConversions
//   sinceLatestPurchaseDate                                -> GetLatestPurchaseDate
//   cleanupDuplicateAuthors                                -> GetAuthorsWithBooks / GetNarratorsWithBooks +
//        ReplaceAuthorLinks / ReplaceNarratorLinks + DeleteAuthor / DeleteNarrator
//   getChaptersFlattened / sortChapters                    -> pure in-memory logic, unchanged (Task 10)
//
// EAGER LOADING replaces EF lazy loading: navigations are wired inside the repository methods
// that load their data (EF relationship-fixup parity: both sides of every wired relationship
// point at the same instance). Navigations NOT covered by a method stay null — Task 10 must not
// rely on lazy loading. Per-method notes below call out what is and isn't loaded.
//
// Q7 RESOLUTION (SQLite write safety): every public method takes an in-process lock keyed by the
// canonical database file path (static SyncRoots, one monitor object per file; Monitor is
// reentrant so nested calls are safe). This serializes all reads and writes to a given .db file
// within the process — the same guarantee level the original had (its _syncContext channeling of
// SaveChanges plus one DbContext at a time), and it makes the connection-per-operation model
// safe (no interleaved writers inside the process). SQLite's own locking remains a backstop for
// cross-process access, which the original also did not address. The __EFMigrationsLock table is
// still created (empty) purely for layout fidelity with EF-produced databases — this class does
// not use it; the in-process lock above replaces its migrator-serialization purpose.
//
// DEVIATIONS from the original (faithfulness-first list; each is behavior-preserving at the
// BookLibrary.cs call-site level):
//   1. StartupAsync captures File.Exists BEFORE opening anything. EF's GetPendingMigrations
//      probes a not-yet-existing file as "nothing applied" without materializing it; opening a
//      connection first would create an empty file, so the filesystem is checked first.
//   2. GetNextPseudoAsin persists the increment immediately (upsert ... RETURNING) instead of
//      relying on EF's deferred SaveChanges. The pseudo ASIN is only used after the surrounding
//      operation commits, so the observable behavior is the same.
//   3. Update* methods write ALL scalar columns of the entity (EF writes only modified ones).
//      Contract: callers pass entities loaded from this repository (or whose scalars are
//      current). Updating a missing row is a silent no-op — same as EF (an UPDATE affecting
//      zero rows throws nothing absent concurrency tokens).
//   4. AddBookGraphs: Id == 0 means "new" (EF ValueGeneratedOnAdd semantics) -> INSERT ...
//      RETURNING "Id"; Id != 0 -> UPDATE with current values (see 3). Many-to-many join rows
//      are inserted with INSERT OR IGNORE (EF would throw on an exact duplicate; the graph
//      builders never produce one, so this only adds tolerance). SeriesBooks uses a plain
//      INSERT — a duplicate throws, matching EF.
//   5. UpdateLicenseAndChapters was ONE SaveChanges in the original; Task 10 will perform it as
//      separate repository calls (conversion update, book/component update, ReplaceChapterInfo).
//      Each call is atomic; the sequence is not a single transaction.
//   6. GetRungs / GetLadders wire Rung.Genre to instances loaded within the SAME call (Genre.Id
//      is internal to this assembly, so Task 10 in another assembly cannot compare by Id —
//      compare genres by their public ExternalId instead of by reference). Cross-call instance
//      identity is not guaranteed; within one call's result it is.
//   7. One connection per operation (Microsoft.Data.Sqlite pools connections underneath), so
//      callers may hold entity graphs across operations freely.
//
// AOT: no reflection, no expression trees, no EF assemblies — hand-written parameterized SQL
// only. The native SQLite library comes from SQLitePCLRaw.bundle_e_sqlite3 (transitively via
// Microsoft.Data.Sqlite); verify the bundle at Task 11 publish with Native AOT settings.
#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using core.audiamus.aux;
using core.audiamus.aux.ex;
using core.audiamus.common;
using static core.audiamus.aux.Logging;
using Microsoft.Data.Sqlite;

namespace core.audiamus.booksdb.sqlite {

  public class BookDatabase {
    const string SUBDIR = "data";
    const string DBFILE = "audiobooks.db";
    static readonly string DEFAULT_DIR = Path.Combine (ApplEnv.LocalApplDirectory, SUBDIR);

    // Q7: one in-process monitor per canonical database file path, shared by all instances.
    static readonly ConcurrentDictionary<string, object> SyncRoots = new ConcurrentDictionary<string, object> ();

    readonly object _syncRoot;

    public string DbPath { get; }

    public BookDatabase (string dirpath = null, string filename = null) {
      if (dirpath is null)
        dirpath = DEFAULT_DIR;
      if (filename is null)
        filename = DBFILE;
      DbPath = Path.Combine (dirpath, filename);
      _syncRoot = SyncRoots.GetOrAdd (Path.GetFullPath (DbPath), _ => new object ());
    }

    // ---------------------------------------------------------------- startup (mirrors BooksDbContext.StartupAsync)

    public static async Task<bool> StartupAsync (string dirpath = null, string filename = null) {
      using var _ = new LogGuard (3, typeof (BookDatabase), () => $"dir={dirpath}, file={filename}");
      var db = new BookDatabase (dirpath, filename);
      return await Task.Run (() => db.RunStartup ());
    }

    bool RunStartup () {
      lock (_syncRoot) {
        // deviation 1: capture existence before any open (see header)
        bool fileExisted = File.Exists (DbPath);

        List<string> applied = fileExisted ? ReadAppliedMigrationIds () : new List<string> ();
        var pending = BookDatabaseSchema.Migrations
          .Where (m => !applied.Contains (m.Id))
          .ToList ();

        if (pending.Count > 0) {
          Log (2, typeof (BookDatabase), () => $"with migrations: {pending.Select (m => m.Id).Combine ()}");

          if (!fileExisted)
            Directory.CreateDirectory (Path.GetDirectoryName (DbPath));

          BackupPreviousVersion (applied);
          ApplyMigrations (pending);
          Compact ();
        }

        return CanConnect ();
      }
    }

    // EF's GetAppliedMigrations has no ORDER BY (rowid order = insertion order = chronological);
    // MigrationIds are timestamp-prefixed, so ORDER BY "MigrationId" yields the same sequence.
    List<string> ReadAppliedMigrationIds () {
      using var conn = OpenConnection ();

      bool hasHistory;
      using (var cmd = conn.CreateCommand ()) {
        cmd.CommandText = @"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @p0";
        cmd.Parameters.AddWithValue ("@p0", BookDatabaseSchema.HistoryTable);
        hasHistory = Convert.ToInt64 (cmd.ExecuteScalar ()) > 0;
      }
      if (!hasHistory)
        return new List<string> ();

      var ids = new List<string> ();
      using (var cmd = conn.CreateCommand ()) {
        cmd.CommandText = @"SELECT ""MigrationId"" FROM __EFMigrationsHistory ORDER BY ""MigrationId""";
        using var rdr = cmd.ExecuteReader ();
        while (rdr.Read ())
          ids.Add (rdr.GetString (0));
      }
      return ids;
    }

    // exact mirror of BooksDbContext.backupPreviousVersionAsync (already on a background thread)
    void BackupPreviousVersion (List<string> appliedIds) {
      if (!File.Exists (DbPath))
        return;

      try {
        string dir = Path.GetDirectoryName (DbPath);
        string filestub = Path.GetFileNameWithoutExtension (DbPath);
        string ext = Path.GetExtension (DbPath);

        string mig = appliedIds.LastOrDefault ();
        if (mig.IsNullOrEmpty ())
          mig = "(no mig)";

        string dest = Path.Combine (dir, $"{filestub} {mig}{ext}");
        Log (2, typeof (BookDatabase), () => $"create backup: \"{dest.SubstitUser()}\"");

        File.Copy (DbPath, dest, true);
      } catch (Exception exc) {
        Log (1, typeof (BookDatabase), exc.Summary ());
      }
    }

    void ApplyMigrations (List<MigrationStep> pending) {
      using var conn = OpenConnection ();

      // PRAGMA foreign_keys is a no-op inside a transaction, so it is toggled here, OUTSIDE the
      // per-migration transactions (the migration scripts carry the FK pragmas EF emitted; inside
      // a transaction they are harmless no-ops, and the outer toggling guarantees the rebuild
      // DROPs cannot cascade). End state: foreign_keys = 1.
      ExecutePragma (conn, "PRAGMA foreign_keys = 0");

      try {
        EnsureInfraTables (conn);

        foreach (MigrationStep mig in pending) {
          using var tx = conn.BeginTransaction ();
          try {
            foreach (string sql in mig.Statements)
              ExecuteStatement (conn, tx, sql);

            // history row, inside the same transaction as the migration (EF does the same)
            using (var cmd = conn.CreateCommand ()) {
              cmd.Transaction = tx;
              cmd.CommandText = @"INSERT INTO __EFMigrationsHistory (""MigrationId"", ""ProductVersion"") VALUES (@p0, @p1)";
              cmd.Parameters.AddWithValue ("@p0", mig.Id);
              cmd.Parameters.AddWithValue ("@p1", BookDatabaseSchema.ProductVersion);
              cmd.ExecuteNonQuery ();
            }

            tx.Commit ();
          } catch {
            tx.Rollback ();
            throw;
          }
        }
      } finally {
        ExecutePragma (conn, "PRAGMA foreign_keys = 1");
      }
    }

    // EF's Migrator creates __EFMigrationsHistory (and the SQLite provider creates
    // __EFMigrationsLock) when migrating a never-migrated database; created here with the same
    // DDL so freshly generated databases match EF-generated ones byte-for-byte.
    static void EnsureInfraTables (SqliteConnection conn) {
      EnsureTable (conn, BookDatabaseSchema.HistoryTable, BookDatabaseSchema.HistoryTableDdl);
      EnsureTable (conn, BookDatabaseSchema.LockTable, BookDatabaseSchema.LockTableDdl);
    }

    static void EnsureTable (SqliteConnection conn, string name, string ddl) {
      bool exists;
      using (var cmd = conn.CreateCommand ()) {
        cmd.CommandText = @"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @p0";
        cmd.Parameters.AddWithValue ("@p0", name);
        exists = Convert.ToInt64 (cmd.ExecuteScalar ()) > 0;
      }
      if (!exists)
        ExecuteStatement (conn, null, ddl);
    }

    // exact mirror of BooksDbContext.compactAsync (VACUUM cannot run inside a transaction)
    void Compact () {
      var fi = new FileInfo (DbPath);
      long size = fi.Length / 1024;
      Log (2, typeof (BookDatabase), () => $"before: {size} kB");
      try {
        lock (_syncRoot) {
          using var conn = OpenConnection ();
          ExecuteStatement (conn, null, "VACUUM");
        }
      } catch (Exception exc) {
        Log (1, typeof (BookDatabase), exc.Summary ());
        return;
      }
      fi.Refresh ();
      size = fi.Length / 1024;
      Log (2, typeof (BookDatabase), () => $"after:  {size} kB");   // double space, as in the original
    }

    bool CanConnect () {
      try {
        using var conn = OpenConnection ();
        return true;
      } catch (Exception exc) {
        Log (1, typeof (BookDatabase), exc.Summary ());
        return false;
      }
    }

    SqliteConnection OpenConnection () {
      var conn = new SqliteConnection ($"Data Source={DbPath}");
      conn.Open ();
      // The EF SQLite provider issues "PRAGMA journal_mode = 'wal'" on connect (ground-truth EF
      // databases are in WAL mode); Microsoft.Data.Sqlite defaults to journal_mode=delete, so
      // issue it here on every open.
      ExecutePragma (conn, "PRAGMA journal_mode = 'wal'");
      return conn;
    }

    // ---------------------------------------------------------------- pseudo ASINs (mirrors BooksDbContext.GetNextPseudoAsin)

    static readonly Dictionary<Type, EPseudoAsinId> _pseudoAsins
      = new Dictionary<Type, EPseudoAsinId> {
        { typeof (Author), EPseudoAsinId.author },
        { typeof (Narrator), EPseudoAsinId.narrator }
      };

    public string GetNextPseudoAsin<T> () => GetNextPseudoAsin (typeof (T));

    public string GetNextPseudoAsin (Type t) {
      lock (_syncRoot) {
        bool succ = _pseudoAsins.TryGetValue (t, out var pseudoAsinId);
        if (!succ)
          return null;

        // upsert: the original creates the entity at LatestId=0 and immediately increments
        // (first call -> "0000001"); the insert-below seeds LatestId=1 so RETURNING matches
        // (deviation 2: the increment is persisted now instead of at the next SaveChanges).
        const string sql = @"INSERT INTO ""PseudoAsins"" (""Id"", ""LatestId"") VALUES (@p0, 1)
                             ON CONFLICT (""Id"") DO UPDATE SET ""LatestId"" = ""PseudoAsins"".""LatestId"" + 1
                             RETURNING ""LatestId""";
        long latest = (long) ExecScalar (sql, b => b.Add ((int) pseudoAsinId));
        return ((int) latest).ToString ("D7");
      }
    }

    // ---------------------------------------------------------------- book queries

    /// <summary>All books with the navigations of the original GetBooks Include chain, wired
    /// (EF fixup parity): Conversion, Components (+ their Conversions), Authors, Narrators,
    /// Series (+ SeriesBooks), Ladders (+ Rungs + Genres), Genres, Codecs. ChapterInfo is NOT
    /// loaded (it was not in the original Include chain) — use LoadChapterInfoForBook.</summary>
    public List<Book> GetBooksWithGraphs () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();

        var books = Query (conn, @"SELECT * FROM ""Books""", MapBook);
        var conversions = Query (conn, @"SELECT * FROM ""Conversions""", MapConversion);
        var components = Query (conn, @"SELECT * FROM ""Components""", MapComponent);
        var authors = Query (conn, @"SELECT * FROM ""Authors""", MapAuthor);
        var narrators = Query (conn, @"SELECT * FROM ""Narrators""", MapNarrator);
        var genres = Query (conn, @"SELECT * FROM ""Genres""", MapGenre);
        var ladders = Query (conn, @"SELECT * FROM ""Ladders""", MapLadder);
        var rungs = Query (conn, @"SELECT * FROM ""Rungs""", MapRung);
        var codecs = Query (conn, @"SELECT * FROM ""Codecs""", MapCodec);
        var series = Query (conn, @"SELECT * FROM ""Series""", MapSeries);
        var seriesBooks = Query (conn, @"SELECT * FROM ""SeriesBooks""", MapSeriesBook);

        var booksById = books.ToDictionary (b => b.Id);
        var compsById = components.ToDictionary (c => c.Id);
        var authorsById = authors.ToDictionary (a => a.Id);
        var narratorsById = narrators.ToDictionary (n => n.Id);
        var genresById = genres.ToDictionary (g => g.Id);
        var laddersById = ladders.ToDictionary (l => l.Id);
        var rungsById = rungs.ToDictionary (r => (r.OrderIdx, r.GenreId));
        var codecsById = codecs.ToDictionary (c => c.Id);
        var seriesById = series.ToDictionary (s => s.Id);

        foreach (Conversion conv in conversions) {
          if (conv.BookId.HasValue && booksById.TryGetValue (conv.BookId.Value, out Book book)) {
            conv.Book = book;
            book.Conversion = conv;
          }
          if (conv.ComponentId.HasValue && compsById.TryGetValue (conv.ComponentId.Value, out Component comp)) {
            conv.Component = comp;
            comp.Conversion = conv;
          }
        }

        foreach (Component comp in components) {
          if (booksById.TryGetValue (comp.BookId, out Book book)) {
            comp.Book = book;
            book.Components.Add (comp);
          }
        }

        foreach (Pair j in Query (conn, @"SELECT ""AuthorsId"", ""BooksId"" FROM ""AuthorBook""", MapPair))
          Wire (authorsById, booksById, j.First, j.Second, (a, b) => { a.Books.Add (b); b.Authors.Add (a); });

        foreach (Pair j in Query (conn, @"SELECT ""BooksId"", ""NarratorsId"" FROM ""BookNarrator""", MapPair))
          Wire (narratorsById, booksById, j.Second, j.First, (n, b) => { n.Books.Add (b); b.Narrators.Add (n); });

        foreach (Pair j in Query (conn, @"SELECT ""BooksId"", ""GenresId"" FROM ""BookGenre""", MapPair))
          Wire (genresById, booksById, j.Second, j.First, (g, b) => { g.Books.Add (b); b.Genres.Add (g); });

        foreach (Pair j in Query (conn, @"SELECT ""BooksId"", ""LaddersId"" FROM ""BookLadder""", MapPair))
          Wire (laddersById, booksById, j.Second, j.First, (l, b) => { l.Books.Add (b); b.Ladders.Add (l); });

        foreach (Pair j in Query (conn, @"SELECT ""BooksId"", ""CodecsId"" FROM ""BookCodec""", MapPair))
          Wire (codecsById, booksById, j.Second, j.First, (c, b) => { c.Books.Add (b); b.Codecs.Add (c); });

        foreach (Triple j in Query (conn, @"SELECT ""LaddersId"", ""RungsOrderIdx"", ""RungsGenreId"" FROM ""LadderRung""", MapTriple)) {
          if (laddersById.TryGetValue (j.First, out Ladder ladder)
              && rungsById.TryGetValue ((j.Second, j.Third), out Rung rung)) {
            ladder.Rungs.Add (rung);
            rung.Ladders.Add (ladder);
          }
        }

        foreach (Rung rung in rungs) {
          if (genresById.TryGetValue (rung.GenreId, out Genre genre))
            rung.Genre = genre;
        }

        foreach (SeriesBook sb in seriesBooks) {
          if (seriesById.TryGetValue (sb.SeriesId, out Series s)) {
            sb.Series = s;
            s.Books.Add (sb);
          }
          if (booksById.TryGetValue (sb.BookId, out Book book)) {
            sb.Book = book;
            book.Series.Add (sb);
          }
        }

        return books;
      }
    }

    static void Wire<TPerson, TBook> (
      Dictionary<int, TPerson> personsById,
      Dictionary<int, TBook> booksById,
      int personId, int bookId,
      Action<TPerson, TBook> wire
    )
      where TPerson : class
      where TBook : class {
      if (personsById.TryGetValue (personId, out TPerson person)
          && booksById.TryGetValue (bookId, out TBook book))
        wire (person, book);
    }

    /// <summary>All books, scalars only (no navigations).</summary>
    public List<Book> GetAllBooks () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""Books""", MapBook);
      }
    }

    public List<string> GetBookAsins () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT ""Asin"" FROM ""Books""", rdr => rdr.GetString (0));
      }
    }

    /// <summary>Latest non-null Books.PurchaseDate among books whose conversion belongs to the
    /// given account/region; null when there is none. (The original's epoch-1970 default and the
    /// +1ms adjustment stay in BookLibrary.sinceLatestPurchaseDate.)</summary>
    public DateTime? GetLatestPurchaseDate (int accountId, ERegion region) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        const string sql = @"SELECT b.""PurchaseDate"" FROM ""Books"" b
                             INNER JOIN ""Conversions"" c ON c.""BookId"" = b.""Id""
                             WHERE c.""AccountId"" = @p0 AND c.""Region"" = @p1 AND b.""PurchaseDate"" IS NOT NULL";
        DateTime? latest = null;
        foreach (string s in Query (conn, sql, rdr => rdr.GetString (0),
            b => { b.Add (accountId); b.Add (region); })) {
          DateTime dt = DateTime.Parse (s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces);
          if (latest is null || dt > latest)
            latest = dt;
        }
        return latest;
      }
    }

    // ---------------------------------------------------------------- conversion queries

    /// <summary>All conversions, wired (lazy-loading replacement for CheckUpdateFilesAndState /
    /// readd / removeBooks): conv.Book / conv.Component (both sides), book.Components,
    /// component.Book. Deeper navigations (authors, genres, ...) are NOT loaded.</summary>
    public List<Conversion> GetAllConversions () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();

        var conversions = Query (conn, @"SELECT * FROM ""Conversions""", MapConversion);
        var books = Query (conn, @"SELECT * FROM ""Books""", MapBook);
        var components = Query (conn, @"SELECT * FROM ""Components""", MapComponent);

        var booksById = books.ToDictionary (b => b.Id);
        var compsById = components.ToDictionary (c => c.Id);

        foreach (Conversion conv in conversions) {
          if (conv.BookId.HasValue && booksById.TryGetValue (conv.BookId.Value, out Book book)) {
            conv.Book = book;
            book.Conversion = conv;
          }
          if (conv.ComponentId.HasValue && compsById.TryGetValue (conv.ComponentId.Value, out Component comp)) {
            conv.Component = comp;
            comp.Conversion = conv;
          }
        }

        foreach (Component comp in components) {
          if (booksById.TryGetValue (comp.BookId, out Book book)) {
            comp.Book = book;
            book.Components.Add (comp);
          }
        }

        return conversions;
      }
    }

    public Conversion FindConversionById (int id) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return QuerySingle (conn, @"SELECT * FROM ""Conversions"" WHERE ""Id"" = @p0", MapConversion, b => b.Add (id));
      }
    }

    // ---------------------------------------------------------------- flat list queries (BookCompositeLists material)

    public List<Component> GetAllComponents () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""Components""", MapComponent);
      }
    }

    public List<Series> GetSeries () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""Series""", MapSeries);
      }
    }

    /// <summary>Flat: Series/Book navigations are NOT wired (no call site uses them — Series are
    /// matched by Asin).</summary>
    public List<SeriesBook> GetSeriesBooks () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""SeriesBooks""", MapSeriesBook);
      }
    }

    public List<Author> GetAuthors () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""Authors""", MapAuthor);
      }
    }

    public List<Narrator> GetNarrators () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""Narrators""", MapNarrator);
      }
    }

    public List<Genre> GetGenres () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""Genres""", MapGenre);
      }
    }

    /// <summary>Ladders with their Rungs wired (each rung's Genre wired to instances loaded in
    /// this call — deviation 6: compare by ExternalId, not reference). Needed so Task 10's
    /// ladder-equality check can compare rungs like the original did.</summary>
    public List<Ladder> GetLadders () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();

        var ladders = Query (conn, @"SELECT * FROM ""Ladders""", MapLadder);
        var rungs = Query (conn, @"SELECT * FROM ""Rungs""", MapRung);
        var genres = Query (conn, @"SELECT * FROM ""Genres""", MapGenre);

        var laddersById = ladders.ToDictionary (l => l.Id);
        var rungsById = rungs.ToDictionary (r => (r.OrderIdx, r.GenreId));
        var genresById = genres.ToDictionary (g => g.Id);

        foreach (Rung rung in rungs) {
          if (genresById.TryGetValue (rung.GenreId, out Genre genre))
            rung.Genre = genre;
        }

        foreach (Triple j in Query (conn, @"SELECT ""LaddersId"", ""RungsOrderIdx"", ""RungsGenreId"" FROM ""LadderRung""", MapTriple)) {
          if (laddersById.TryGetValue (j.First, out Ladder ladder)
              && rungsById.TryGetValue ((j.Second, j.Third), out Rung rung))
            ladder.Rungs.Add (rung);
        }

        return ladders;
      }
    }

    /// <summary>Rungs with Genre wired (instances loaded in this call — deviation 6).</summary>
    public List<Rung> GetRungs () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();

        var rungs = Query (conn, @"SELECT * FROM ""Rungs""", MapRung);
        var genres = Query (conn, @"SELECT * FROM ""Genres""", MapGenre);
        var genresById = genres.ToDictionary (g => g.Id);

        foreach (Rung rung in rungs) {
          if (genresById.TryGetValue (rung.GenreId, out Genre genre))
            rung.Genre = genre;
        }

        return rungs;
      }
    }

    public List<Codec> GetCodecs () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""Codecs""", MapCodec);
      }
    }

    /// <summary>Authors with their Books wired both ways (cleanupDuplicateAuthors parity).</summary>
    public List<Author> GetAuthorsWithBooks () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();

        var authors = Query (conn, @"SELECT * FROM ""Authors""", MapAuthor);
        var books = Query (conn, @"SELECT * FROM ""Books""", MapBook);
        var authorsById = authors.ToDictionary (a => a.Id);
        var booksById = books.ToDictionary (b => b.Id);

        foreach (Pair j in Query (conn, @"SELECT ""AuthorsId"", ""BooksId"" FROM ""AuthorBook""", MapPair))
          Wire (authorsById, booksById, j.First, j.Second, (a, b) => { a.Books.Add (b); b.Authors.Add (a); });

        return authors;
      }
    }

    public List<Narrator> GetNarratorsWithBooks () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();

        var narrators = Query (conn, @"SELECT * FROM ""Narrators""", MapNarrator);
        var books = Query (conn, @"SELECT * FROM ""Books""", MapBook);
        var narratorsById = narrators.ToDictionary (n => n.Id);
        var booksById = books.ToDictionary (b => b.Id);

        foreach (Pair j in Query (conn, @"SELECT ""BooksId"", ""NarratorsId"" FROM ""BookNarrator""", MapPair))
          Wire (narratorsById, booksById, j.Second, j.First, (n, b) => { n.Books.Add (b); b.Narrators.Add (n); });

        return narrators;
      }
    }

    // ---------------------------------------------------------------- accounts

    public List<Account> GetAccounts () {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return Query (conn, @"SELECT * FROM ""Accounts""", MapAccount);
      }
    }

    public Account FindAccountByAudibleId (string audibleId) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return QuerySingle (conn, @"SELECT * FROM ""Accounts"" WHERE ""AudibleId"" = @p0", MapAccount, b => b.Add (audibleId));
      }
    }

    public Account FindAccountById (int id) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return QuerySingle (conn, @"SELECT * FROM ""Accounts"" WHERE ""Id"" = @p0", MapAccount, b => b.Add (id));
      }
    }

    public void AddAccount (Account account) {
      lock (_syncRoot) {
        account.Id = (int) (long) ExecScalar (InsertAccountSql, b => BindAccount (b, account));
      }
    }

    public void UpdateAccount (Account account) {
      lock (_syncRoot) {
        ExecNonQuery (UpdateAccountSql, b => { BindAccount (b, account); b.Add (account.Id); });
      }
    }

    public void DeleteAccount (Account account) {
      lock (_syncRoot) {
        ExecNonQuery (@"DELETE FROM ""Accounts"" WHERE ""Id"" = @p0", b => b.Add (account.Id));
      }
    }

    // ---------------------------------------------------------------- person-link maintenance (cleanupDuplicateAuthors)

    /// <summary>DB-only: re-points every AuthorBook row of <paramref name="from"/> to
    /// <paramref name="to"/> (INSERT OR IGNORE: if <paramref name="to"/> is already linked to a
    /// book, EF's navigation fixup would not duplicate the row either). The in-memory
    /// book.Authors surgery stays in BookLibrary (Task 10 keeps the original's Remove/Add
    /// lines).</summary>
    public void ReplaceAuthorLinks (Author from, Author to) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        using var tx = conn.BeginTransaction ();
        try {
          ExecuteStatement (conn, tx, @"INSERT OR IGNORE INTO ""AuthorBook"" (""AuthorsId"", ""BooksId"")
                                       SELECT @p0, ""BooksId"" FROM ""AuthorBook"" WHERE ""AuthorsId"" = @p1",
            new [] { to.Id, from.Id });
          ExecuteNonQuery (conn, @"DELETE FROM ""AuthorBook"" WHERE ""AuthorsId"" = @p0", b => b.Add (from.Id), tx);
          tx.Commit ();
        } catch {
          tx.Rollback ();
          throw;
        }
      }
    }

    public void ReplaceNarratorLinks (Narrator from, Narrator to) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        using var tx = conn.BeginTransaction ();
        try {
          ExecuteStatement (conn, tx, @"INSERT OR IGNORE INTO ""BookNarrator"" (""BooksId"", ""NarratorsId"")
                                       SELECT ""BooksId"", @p0 FROM ""BookNarrator"" WHERE ""NarratorsId"" = @p1",
            new [] { to.Id, from.Id });
          ExecuteNonQuery (conn, @"DELETE FROM ""BookNarrator"" WHERE ""NarratorsId"" = @p0", b => b.Add (from.Id), tx);
          tx.Commit ();
        } catch {
          tx.Rollback ();
          throw;
        }
      }
    }

    /// <summary>Deletes the Authors row; AuthorBook rows cascade (they were already re-pointed
    /// by ReplaceAuthorLinks in the normal flow).</summary>
    public void DeleteAuthor (Author author) {
      lock (_syncRoot) {
        ExecNonQuery (@"DELETE FROM ""Authors"" WHERE ""Id"" = @p0", b => b.Add (author.Id));
      }
    }

    public void DeleteNarrator (Narrator narrator) {
      lock (_syncRoot) {
        ExecNonQuery (@"DELETE FROM ""Narrators"" WHERE ""Id"" = @p0", b => b.Add (narrator.Id));
      }
    }

    // ---------------------------------------------------------------- scalar updates

    public void UpdateBook (Book book) {
      lock (_syncRoot) {
        ExecNonQuery (UpdateBookSql, b => { BindBook (b, book); b.Add (book.Id); });
      }
    }

    /// <summary>Batch update in one transaction (AddCoverImages parity: one SaveChanges for many
    /// books).</summary>
    public void UpdateBooks (IEnumerable<Book> books) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        using var tx = conn.BeginTransaction ();
        try {
          foreach (Book book in books)
            ExecuteNonQuery (conn, UpdateBookSql, b => { BindBook (b, book); b.Add (book.Id); }, tx);
          tx.Commit ();
        } catch {
          tx.Rollback ();
          throw;
        }
      }
    }

    public void UpdateConversion (Conversion conversion) {
      lock (_syncRoot) {
        ExecNonQuery (UpdateConversionSql, b => { BindConversion (b, conversion); b.Add (conversion.Id); });
      }
    }

    /// <summary>Batch update in one transaction (CheckUpdateFilesAndState parity: one SaveChanges
    /// for all collected callbacks).</summary>
    public void UpdateConversions (IEnumerable<Conversion> conversions) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        using var tx = conn.BeginTransaction ();
        try {
          foreach (Conversion conversion in conversions)
            ExecuteNonQuery (conn, UpdateConversionSql, b => { BindConversion (b, conversion); b.Add (conversion.Id); }, tx);
          tx.Commit ();
        } catch {
          tx.Rollback ();
          throw;
        }
      }
    }

    public void UpdateComponent (Component component) {
      lock (_syncRoot) {
        ExecNonQuery (UpdateComponentSql, b => { BindComponent (b, component); b.Add (component.Id); });
      }
    }

    /// <summary>Batch update in one transaction (UpdateComponentProduct parity).</summary>
    public void UpdateComponents (IEnumerable<Component> components) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        using var tx = conn.BeginTransaction ();
        try {
          foreach (Component component in components)
            ExecuteNonQuery (conn, UpdateComponentSql, b => { BindComponent (b, component); b.Add (component.Id); }, tx);
          tx.Commit ();
        } catch {
          tx.Rollback ();
          throw;
        }
      }
    }

    // ---------------------------------------------------------------- graph insert (addPageBooks parity)

    /// <summary>Persists a batch of book graphs in ONE transaction (the original saved one page
    /// per SaveChanges). Semantics (deviation 4): Id == 0 -> INSERT ... RETURNING "Id" (the Id is
    /// assigned back onto the entity); Id != 0 -> UPDATE with current values. FK scalars are set
    /// from the graph (conversion.BookId/ComponentId, component.BookId, seriesBook.SeriesId/
    /// BookId, rung.GenreId); many-to-many join rows are INSERT OR IGNORE; SeriesBooks is a plain
    /// INSERT (a duplicate throws, matching EF).</summary>
    public void AddBookGraphs (IEnumerable<Book> books) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        using var tx = conn.BeginTransaction ();
        try {
          foreach (Book book in books)
            AddBookGraph (conn, tx, book);
          tx.Commit ();
        } catch {
          tx.Rollback ();
          throw;
        }
      }
    }

    void AddBookGraph (SqliteConnection conn, SqliteTransaction tx, Book book) {
      // book
      if (book.Id == 0)
        book.Id = (int) (long) ExecuteScalar (conn, InsertBookSql, b => BindBook (b, book), tx);
      else
        ExecuteNonQuery (conn, UpdateBookSql, b => { BindBook (b, book); b.Add (book.Id); }, tx);

      // book-level conversion
      if (book.Conversion is Conversion conv) {
        conv.BookId = book.Id;
        conv.ComponentId = null;
        UpsertConversion (conn, tx, conv);
        conv.Book = book;
      }

      // components (+ their conversions)
      foreach (Component comp in book.Components) {
        comp.BookId = book.Id;
        if (comp.Id == 0)
          comp.Id = (int) (long) ExecuteScalar (conn, InsertComponentSql, b => BindComponent (b, comp), tx);
        else
          ExecuteNonQuery (conn, UpdateComponentSql, b => { BindComponent (b, comp); b.Add (comp.Id); }, tx);
        comp.Book = book;

        if (comp.Conversion is Conversion cconv) {
          cconv.ComponentId = comp.Id;
          cconv.BookId = null;
          UpsertConversion (conn, tx, cconv);
          cconv.Component = comp;
        }
      }

      // authors + join
      foreach (Author author in book.Authors) {
        UpsertAuthor (conn, tx, author);
        ExecuteNonQuery (conn, @"INSERT OR IGNORE INTO ""AuthorBook"" (""AuthorsId"", ""BooksId"") VALUES (@p0, @p1)",
          b => { b.Add (author.Id); b.Add (book.Id); }, tx);
      }

      // narrators + join
      foreach (Narrator narrator in book.Narrators) {
        UpsertNarrator (conn, tx, narrator);
        ExecuteNonQuery (conn, @"INSERT OR IGNORE INTO ""BookNarrator"" (""BooksId"", ""NarratorsId"") VALUES (@p0, @p1)",
          b => { b.Add (book.Id); b.Add (narrator.Id); }, tx);
      }

      // genres + join
      foreach (Genre genre in book.Genres) {
        UpsertGenre (conn, tx, genre);
        ExecuteNonQuery (conn, @"INSERT OR IGNORE INTO ""BookGenre"" (""BooksId"", ""GenresId"") VALUES (@p0, @p1)",
          b => { b.Add (book.Id); b.Add (genre.Id); }, tx);
      }

      // codecs + join
      foreach (Codec codec in book.Codecs) {
        UpsertCodec (conn, tx, codec);
        ExecuteNonQuery (conn, @"INSERT OR IGNORE INTO ""BookCodec"" (""BooksId"", ""CodecsId"") VALUES (@p0, @p1)",
          b => { b.Add (book.Id); b.Add (codec.Id); }, tx);
      }

      // ladders (+ rungs) + joins
      foreach (Ladder ladder in book.Ladders) {
        if (ladder.Id == 0)
          ladder.Id = (int) (long) ExecuteScalar (conn, @"INSERT INTO ""Ladders"" DEFAULT VALUES RETURNING ""Id""", null, tx);

        foreach (Rung rung in ladder.Rungs) {
          if (rung.Genre is not null)
            rung.GenreId = rung.Genre.Id;
          // rung identity is the composite key; OR IGNORE makes re-adds of existing rungs no-ops
          ExecuteNonQuery (conn, @"INSERT OR IGNORE INTO ""Rungs"" (""OrderIdx"", ""GenreId"") VALUES (@p0, @p1)",
            b => { b.Add (rung.OrderIdx); b.Add (rung.GenreId); }, tx);
          if (!rung.Ladders.Contains (ladder))
            rung.Ladders.Add (ladder);
          ExecuteNonQuery (conn, @"INSERT OR IGNORE INTO ""LadderRung"" (""LaddersId"", ""RungsOrderIdx"", ""RungsGenreId"") VALUES (@p0, @p1, @p2)",
            b => { b.Add (ladder.Id); b.Add (rung.OrderIdx); b.Add (rung.GenreId); }, tx);
        }

        ExecuteNonQuery (conn, @"INSERT OR IGNORE INTO ""BookLadder"" (""BooksId"", ""LaddersId"") VALUES (@p0, @p1)",
          b => { b.Add (book.Id); b.Add (ladder.Id); }, tx);
      }

      // series books
      foreach (SeriesBook seriesBook in book.Series) {
        if (seriesBook.Series is Series s) {
          UpsertSeries (conn, tx, s);
          seriesBook.SeriesId = s.Id;
          if (!s.Books.Contains (seriesBook))
            s.Books.Add (seriesBook);
        }
        seriesBook.BookId = book.Id;
        seriesBook.Book = book;
        // plain INSERT: a duplicate (SeriesId, BookId) throws, matching EF
        ExecuteNonQuery (conn, InsertSeriesBookSql, b => BindSeriesBook (b, seriesBook), tx);
      }
    }

    void UpsertConversion (SqliteConnection conn, SqliteTransaction tx, Conversion conversion) {
      if (conversion.Id == 0)
        conversion.Id = (int) (long) ExecuteScalar (conn, InsertConversionSql, b => BindConversion (b, conversion), tx);
      else
        ExecuteNonQuery (conn, UpdateConversionSql, b => { BindConversion (b, conversion); b.Add (conversion.Id); }, tx);
    }

    void UpsertAuthor (SqliteConnection conn, SqliteTransaction tx, Author author) {
      if (author.Id == 0)
        author.Id = (int) (long) ExecuteScalar (conn, InsertAuthorSql, b => BindAuthor (b, author), tx);
      else
        ExecuteNonQuery (conn, UpdateAuthorSql, b => { BindAuthor (b, author); b.Add (author.Id); }, tx);
    }

    void UpsertNarrator (SqliteConnection conn, SqliteTransaction tx, Narrator narrator) {
      if (narrator.Id == 0)
        narrator.Id = (int) (long) ExecuteScalar (conn, InsertNarratorSql, b => BindNarrator (b, narrator), tx);
      else
        ExecuteNonQuery (conn, UpdateNarratorSql, b => { BindNarrator (b, narrator); b.Add (narrator.Id); }, tx);
    }

    void UpsertGenre (SqliteConnection conn, SqliteTransaction tx, Genre genre) {
      if (genre.Id == 0)
        genre.Id = (int) (long) ExecuteScalar (conn, InsertGenreSql, b => BindGenre (b, genre), tx);
      else
        ExecuteNonQuery (conn, UpdateGenreSql, b => { BindGenre (b, genre); b.Add (genre.Id); }, tx);
    }

    void UpsertCodec (SqliteConnection conn, SqliteTransaction tx, Codec codec) {
      if (codec.Id == 0)
        codec.Id = (int) (long) ExecuteScalar (conn, InsertCodecSql, b => BindCodec (b, codec), tx);
      else
        ExecuteNonQuery (conn, UpdateCodecSql, b => { BindCodec (b, codec); b.Add (codec.Id); }, tx);
    }

    void UpsertSeries (SqliteConnection conn, SqliteTransaction tx, Series s) {
      if (s.Id == 0)
        s.Id = (int) (long) ExecuteScalar (conn, InsertSeriesSql, b => BindSeries (b, s), tx);
      else
        ExecuteNonQuery (conn, UpdateSeriesSql, b => { BindSeries (b, s); b.Add (s.Id); }, tx);
    }

    // ---------------------------------------------------------------- chapter infos (GetChapters / addChapters parity)

    /// <summary>Loads the book's ChapterInfo (if any) with its FULL chapter tree wired
    /// (ChapterInfo.Chapters top level via ChapterInfoId; descendants via ParentChapterId per
    /// node — the original's recursive Collection.Load replacement). Sets book.ChapterInfo (null
    /// when absent — the original then NREs on the next dereference; parity) and info.Book.</summary>
    public ChapterInfo LoadChapterInfoForBook (Book book) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        ChapterInfo info = QuerySingle (conn, @"SELECT * FROM ""ChapterInfos"" WHERE ""BookId"" = @p0", MapChapterInfo, b => b.Add (book.Id));
        book.ChapterInfo = info;
        if (info is not null) {
          info.Book = book;
          LoadChapterTree (conn, info);
        }
        return info;
      }
    }

    /// <summary>Component counterpart of LoadChapterInfoForBook.</summary>
    public ChapterInfo LoadChapterInfoForComponent (Component component) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        ChapterInfo info = QuerySingle (conn, @"SELECT * FROM ""ChapterInfos"" WHERE ""ComponentId"" = @p0", MapChapterInfo, b => b.Add (component.Id));
        component.ChapterInfo = info;
        if (info is not null) {
          info.Component = component;
          LoadChapterTree (conn, info);
        }
        return info;
      }
    }

    static void LoadChapterTree (SqliteConnection conn, ChapterInfo info) {
      foreach (Chapter ch in Query (conn, @"SELECT * FROM ""Chapters"" WHERE ""ChapterInfoId"" = @p0", MapChapter, b => b.Add (info.Id))) {
        ch.ChapterInfo = info;
        info.Chapters.Add (ch);
        LoadChapterChildren (conn, ch);
      }
    }

    static void LoadChapterChildren (SqliteConnection conn, Chapter parent) {
      foreach (Chapter ch in Query (conn, @"SELECT * FROM ""Chapters"" WHERE ""ParentChapterId"" = @p0", MapChapter, b => b.Add (parent.Id))) {
        ch.ParentChapter = parent;
        parent.Chapters.Add (ch);
        LoadChapterChildren (conn, ch);
      }
    }

    /// <summary>Replaces the book's ChapterInfo (addChapters parity): deletes the existing
    /// ChapterInfo row (its chapters cascade via FK), inserts <paramref name="info"/> and its
    /// in-memory chapter tree, and wires book.ChapterInfo / info.Book. The caller (Task 10) builds
    /// the info + tree in memory first, exactly as the original addChapters did.</summary>
    public void ReplaceChapterInfo (Book book, ChapterInfo info) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        using var tx = conn.BeginTransaction ();
        try {
          ExecuteNonQuery (conn, @"DELETE FROM ""ChapterInfos"" WHERE ""BookId"" = @p0", b => b.Add (book.Id), tx);
          InsertChapterInfo (conn, tx, info, book.Id, null);
          InsertChapterTree (conn, tx, info);
          book.ChapterInfo = info;
          info.Book = book;
          tx.Commit ();
        } catch {
          tx.Rollback ();
          throw;
        }
      }
    }

    /// <summary>Component counterpart of ReplaceChapterInfo.</summary>
    public void ReplaceChapterInfo (Component component, ChapterInfo info) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        using var tx = conn.BeginTransaction ();
        try {
          ExecuteNonQuery (conn, @"DELETE FROM ""ChapterInfos"" WHERE ""ComponentId"" = @p0", b => b.Add (component.Id), tx);
          InsertChapterInfo (conn, tx, info, null, component.Id);
          InsertChapterTree (conn, tx, info);
          component.ChapterInfo = info;
          info.Component = component;
          tx.Commit ();
        } catch {
          tx.Rollback ();
          throw;
        }
      }
    }

    static void InsertChapterInfo (SqliteConnection conn, SqliteTransaction tx, ChapterInfo info, int? bookId, int? componentId) {
      info.BookId = bookId;
      info.ComponentId = componentId;
      info.Id = (int) (long) ExecuteScalar (conn, InsertChapterInfoSql, b => BindChapterInfo (b, info), tx);
    }

    static void InsertChapterTree (SqliteConnection conn, SqliteTransaction tx, ChapterInfo info) {
      foreach (Chapter top in info.Chapters)
        InsertChapter (conn, tx, top, info, null);
    }

    // addChapters semantics: top-level chapters carry ChapterInfoId (ParentChapterId NULL);
    // nested chapters carry ParentChapterId (ChapterInfoId NULL).
    static void InsertChapter (SqliteConnection conn, SqliteTransaction tx, Chapter ch, ChapterInfo info, Chapter parent) {
      if (parent is null) {
        ch.ChapterInfoId = info.Id;
        ch.ParentChapterId = null;
        ch.ChapterInfo = info;
      } else {
        ch.ChapterInfoId = null;
        ch.ParentChapterId = parent.Id;
        ch.ParentChapter = parent;
      }
      ch.Id = (int) (long) ExecuteScalar (conn, InsertChapterSql, b => BindChapter (b, ch), tx);

      foreach (Chapter child in ch.Chapters)
        InsertChapter (conn, tx, child, info, ch);
    }

    // ---------------------------------------------------------------- SQL text + binders (AOT: no reflection, hand-written SQL)

    static string Q (string identifier) => "\"" + identifier + "\"";
    static string QList (string[] names) => string.Join (", ", names.Select (Q));

    static string InsertSql (string table, string[] payloadColumns, bool returningId) =>
      "INSERT INTO " + Q (table) + " (" + QList (payloadColumns) + ") VALUES ("
      + string.Join (", ", payloadColumns.Select ((c, i) => $"@p{i}"))
      + (returningId ? ") RETURNING \"Id\"" : ")");

    static string UpdateSql (string table, string[] payloadColumns) =>
      "UPDATE " + Q (table) + " SET "
      + string.Join (", ", payloadColumns.Select ((c, i) => Q (c) + " = @p" + i))
      + " WHERE \"Id\" = @p" + payloadColumns.Length;

    // payload column order == bind order == @p0.. (Id excluded; it is the WHERE key or generated)

    static readonly string[] BookColumns = {
      "Asin", "Title", "Subtitle", "PublisherName", "PublisherSummary", "MerchandisingSummary",
      "AverageRating", "RunTimeLengthSeconds", "FileSizeBytes", "SampleRate", "BitRate",
      "DownloadQuality", "FileCodec", "DeliveryType", "Unabridged", "AdultProduct",
      "PurchaseDate", "ReleaseDate", "Language", "CoverImageUrl", "CoverImageFile",
      "Sku", "SkuLite", "LicenseKey", "LicenseIv", "Deleted",
    };

    static readonly string[] ComponentColumns = {
      "Asin", "Title", "PartNumber", "RunTimeLengthSeconds", "FileSizeBytes", "SampleRate",
      "BitRate", "DownloadQuality", "FileCodec", "Sku", "SkuLite", "LicenseKey", "LicenseIv", "BookId",
    };

    static readonly string[] ConversionColumns = {
      "State", "LastUpdate", "DownloadFileName", "DestDirectory", "ConvMode", "ConvFormat",
      "Mp4AAudio", "AveTrackLengthMinutes", "NamedChapters", "ChapterMarkAdjusting",
      "PreferEmbChapMarks", "VariableBitRate", "ReducedBitRate", "ShortChapDurSeconds",
      "VeryShortChapDurSeconds", "AccountId", "Region", "BookId", "ComponentId",
    };

    static readonly string[] AuthorColumns = { "Asin", "Name" };
    static readonly string[] SeriesColumns = { "Asin", "Title", "Sku", "SkuLite" };
    static readonly string[] SeriesBookColumns = { "SeriesId", "BookId", "BookNumber", "SubNumber", "Sequence", "Sort" };
    static readonly string[] GenreColumns = { "ExternalId", "Name" };
    static readonly string[] CodecColumns = { "Name" };
    static readonly string[] ChapterInfoColumns = { "BrandIntroDurationMs", "BrandOutroDurationMs", "RuntimeLengthMs", "IsAccurate", "BookId", "ComponentId" };
    static readonly string[] ChapterColumns = { "LengthMs", "StartOffsetMs", "Title", "ChapterInfoId", "ParentChapterId" };
    static readonly string[] AccountColumns = { "Alias", "AudibleId" };

    static readonly string InsertBookSql = InsertSql ("Books", BookColumns, true);
    static readonly string UpdateBookSql = UpdateSql ("Books", BookColumns);
    static readonly string InsertComponentSql = InsertSql ("Components", ComponentColumns, true);
    static readonly string UpdateComponentSql = UpdateSql ("Components", ComponentColumns);
    static readonly string InsertConversionSql = InsertSql ("Conversions", ConversionColumns, true);
    static readonly string UpdateConversionSql = UpdateSql ("Conversions", ConversionColumns);
    static readonly string InsertAuthorSql = InsertSql ("Authors", AuthorColumns, true);
    static readonly string UpdateAuthorSql = UpdateSql ("Authors", AuthorColumns);
    static readonly string InsertNarratorSql = InsertSql ("Narrators", AuthorColumns, true);
    static readonly string UpdateNarratorSql = UpdateSql ("Narrators", AuthorColumns);
    static readonly string InsertSeriesSql = InsertSql ("Series", SeriesColumns, true);
    static readonly string UpdateSeriesSql = UpdateSql ("Series", SeriesColumns);
    static readonly string InsertSeriesBookSql = InsertSql ("SeriesBooks", SeriesBookColumns, false);
    static readonly string InsertGenreSql = InsertSql ("Genres", GenreColumns, true);
    static readonly string UpdateGenreSql = UpdateSql ("Genres", GenreColumns);
    static readonly string InsertCodecSql = InsertSql ("Codecs", CodecColumns, true);
    static readonly string UpdateCodecSql = UpdateSql ("Codecs", CodecColumns);
    static readonly string InsertChapterInfoSql = InsertSql ("ChapterInfos", ChapterInfoColumns, true);
    static readonly string InsertChapterSql = InsertSql ("Chapters", ChapterColumns, true);
    static readonly string InsertAccountSql = InsertSql ("Accounts", AccountColumns, true);
    static readonly string UpdateAccountSql = UpdateSql ("Accounts", AccountColumns);

    static void BindBook (Binder b, Book e) {
      b.Add (e.Asin);
      b.Add (e.Title);
      b.Add (e.Subtitle);
      b.Add (e.PublisherName);
      b.Add (e.PublisherSummary);
      b.Add (e.MerchandisingSummary);
      b.Add (e.AverageRating);
      b.Add (e.RunTimeLengthSeconds);
      b.Add (e.FileSizeBytes);
      b.Add (e.SampleRate);
      b.Add (e.BitRate);
      b.Add (e.DownloadQuality);
      b.Add (e.FileCodec);
      b.Add (e.DeliveryType);
      b.Add (e.Unabridged);
      b.Add (e.AdultProduct);
      b.Add (e.PurchaseDate);
      b.Add (e.ReleaseDate);
      b.Add (e.Language);
      b.Add (e.CoverImageUrl);
      b.Add (e.CoverImageFile);
      b.Add (e.Sku);
      b.Add (e.SkuLite);
      b.Add (e.LicenseKey);
      b.Add (e.LicenseIv);
      b.Add (e.Deleted);
    }

    static void BindComponent (Binder b, Component e) {
      b.Add (e.Asin);
      b.Add (e.Title);
      b.Add (e.PartNumber);
      b.Add (e.RunTimeLengthSeconds);
      b.Add (e.FileSizeBytes);
      b.Add (e.SampleRate);
      b.Add (e.BitRate);
      b.Add (e.DownloadQuality);
      b.Add (e.FileCodec);
      b.Add (e.Sku);
      b.Add (e.SkuLite);
      b.Add (e.LicenseKey);
      b.Add (e.LicenseIv);
      b.Add (e.BookId);
    }

    static void BindConversion (Binder b, Conversion e) {
      b.Add (e.State);
      b.Add (e.LastUpdate);
      b.Add (e.DownloadFileName);
      b.Add (e.DestDirectory);
      b.Add (e.ConvMode);
      b.Add (e.ConvFormat);
      b.Add (e.Mp4AAudio);
      b.Add (e.AveTrackLengthMinutes);
      b.Add (e.NamedChapters);
      b.Add (e.ChapterMarkAdjusting);
      b.Add (e.PreferEmbChapMarks);
      b.Add (e.VariableBitRate);
      b.Add (e.ReducedBitRate);
      b.Add (e.ShortChapDurSeconds);
      b.Add (e.VeryShortChapDurSeconds);
      b.Add (e.AccountId);
      b.Add (e.Region);
      b.Add (e.BookId);
      b.Add (e.ComponentId);
    }

    static void BindAuthor (Binder b, Author e) {
      b.Add (e.Asin);
      b.Add (e.Name);
    }

    static void BindNarrator (Binder b, Narrator e) {
      b.Add (e.Asin);
      b.Add (e.Name);
    }

    static void BindSeries (Binder b, Series e) {
      b.Add (e.Asin);
      b.Add (e.Title);
      b.Add (e.Sku);
      b.Add (e.SkuLite);
    }

    static void BindSeriesBook (Binder b, SeriesBook e) {
      b.Add (e.SeriesId);
      b.Add (e.BookId);
      b.Add (e.BookNumber);
      b.Add (e.SubNumber);
      b.Add (e.Sequence);
      b.Add (e.Sort);
    }

    static void BindGenre (Binder b, Genre e) {
      b.Add (e.ExternalId);
      b.Add (e.Name);
    }

    static void BindCodec (Binder b, Codec e) {
      b.Add (e.Name);
    }

    static void BindChapterInfo (Binder b, ChapterInfo e) {
      b.Add (e.BrandIntroDurationMs);
      b.Add (e.BrandOutroDurationMs);
      b.Add (e.RuntimeLengthMs);
      b.Add (e.IsAccurate);
      b.Add (e.BookId);
      b.Add (e.ComponentId);
    }

    static void BindChapter (Binder b, Chapter e) {
      b.Add (e.LengthMs);
      b.Add (e.StartOffsetMs);
      b.Add (e.Title);
      b.Add (e.ChapterInfoId);
      b.Add (e.ParentChapterId);
    }

    static void BindAccount (Binder b, Account e) {
      b.Add (e.Alias);
      b.Add (e.AudibleId);
    }

    // ---------------------------------------------------------------- row mappers

    static Book MapBook (SqliteDataReader rdr) => new Book {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      Asin = ReadString (rdr, "Asin"),
      Title = ReadString (rdr, "Title"),
      Subtitle = ReadString (rdr, "Subtitle"),
      PublisherName = ReadString (rdr, "PublisherName"),
      PublisherSummary = ReadString (rdr, "PublisherSummary"),
      MerchandisingSummary = ReadString (rdr, "MerchandisingSummary"),
      AverageRating = ReadNullableFloat (rdr, "AverageRating"),
      RunTimeLengthSeconds = ReadNullableInt (rdr, "RunTimeLengthSeconds"),
      FileSizeBytes = ReadNullableLong (rdr, "FileSizeBytes"),
      SampleRate = ReadNullableInt (rdr, "SampleRate"),
      BitRate = ReadNullableInt (rdr, "BitRate"),
      DownloadQuality = ReadNullableDownloadQuality (rdr, "DownloadQuality"),
      FileCodec = ReadNullableCodec (rdr, "FileCodec"),
      DeliveryType = ReadNullableDeliveryType (rdr, "DeliveryType"),
      Unabridged = ReadNullableBool (rdr, "Unabridged"),
      AdultProduct = ReadNullableBool (rdr, "AdultProduct"),
      PurchaseDate = ReadNullableDate (rdr, "PurchaseDate"),
      ReleaseDate = ReadNullableDate (rdr, "ReleaseDate"),
      Language = ReadString (rdr, "Language"),
      CoverImageUrl = ReadString (rdr, "CoverImageUrl"),
      CoverImageFile = ReadString (rdr, "CoverImageFile"),
      Sku = ReadString (rdr, "Sku"),
      SkuLite = ReadString (rdr, "SkuLite"),
      LicenseKey = ReadString (rdr, "LicenseKey"),
      LicenseIv = ReadString (rdr, "LicenseIv"),
      Deleted = ReadNullableBool (rdr, "Deleted"),
    };

    static Component MapComponent (SqliteDataReader rdr) => new Component {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      Asin = ReadString (rdr, "Asin"),
      Title = ReadString (rdr, "Title"),
      PartNumber = rdr.GetInt32 (rdr.GetOrdinal ("PartNumber")),
      RunTimeLengthSeconds = ReadNullableInt (rdr, "RunTimeLengthSeconds"),
      FileSizeBytes = ReadNullableLong (rdr, "FileSizeBytes"),
      SampleRate = ReadNullableInt (rdr, "SampleRate"),
      BitRate = ReadNullableInt (rdr, "BitRate"),
      DownloadQuality = ReadNullableDownloadQuality (rdr, "DownloadQuality"),
      FileCodec = ReadNullableCodec (rdr, "FileCodec"),
      Sku = ReadString (rdr, "Sku"),
      SkuLite = ReadString (rdr, "SkuLite"),
      LicenseKey = ReadString (rdr, "LicenseKey"),
      LicenseIv = ReadString (rdr, "LicenseIv"),
      BookId = rdr.GetInt32 (rdr.GetOrdinal ("BookId")),
    };

    static Conversion MapConversion (SqliteDataReader rdr) => new Conversion {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      State = ReadConversionState (rdr, "State"),
      LastUpdate = ReadDate (rdr, "LastUpdate"),
      DownloadFileName = ReadString (rdr, "DownloadFileName"),
      DestDirectory = ReadString (rdr, "DestDirectory"),
      ConvMode = ReadNullableInt (rdr, "ConvMode"),
      ConvFormat = ReadNullableInt (rdr, "ConvFormat"),
      Mp4AAudio = ReadNullableInt (rdr, "Mp4AAudio"),
      AveTrackLengthMinutes = ReadNullableInt (rdr, "AveTrackLengthMinutes"),
      NamedChapters = ReadNullableBool (rdr, "NamedChapters"),
      ChapterMarkAdjusting = ReadNullableBool (rdr, "ChapterMarkAdjusting"),
      PreferEmbChapMarks = ReadNullableBool (rdr, "PreferEmbChapMarks"),
      VariableBitRate = ReadNullableBool (rdr, "VariableBitRate"),
      ReducedBitRate = ReadNullableInt (rdr, "ReducedBitRate"),
      ShortChapDurSeconds = ReadNullableInt (rdr, "ShortChapDurSeconds"),
      VeryShortChapDurSeconds = ReadNullableInt (rdr, "VeryShortChapDurSeconds"),
      AccountId = rdr.GetInt32 (rdr.GetOrdinal ("AccountId")),
      Region = ReadRegion (rdr, "Region"),
      BookId = ReadNullableInt (rdr, "BookId"),
      ComponentId = ReadNullableInt (rdr, "ComponentId"),
    };

    static Author MapAuthor (SqliteDataReader rdr) => new Author {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      Asin = ReadString (rdr, "Asin"),
      Name = ReadString (rdr, "Name"),
    };

    static Narrator MapNarrator (SqliteDataReader rdr) => new Narrator {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      Asin = ReadString (rdr, "Asin"),
      Name = ReadString (rdr, "Name"),
    };

    static Series MapSeries (SqliteDataReader rdr) => new Series {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      Asin = ReadString (rdr, "Asin"),
      Title = ReadString (rdr, "Title"),
      Sku = ReadString (rdr, "Sku"),
      SkuLite = ReadString (rdr, "SkuLite"),
    };

    static SeriesBook MapSeriesBook (SqliteDataReader rdr) => new SeriesBook {
      SeriesId = rdr.GetInt32 (rdr.GetOrdinal ("SeriesId")),
      BookId = rdr.GetInt32 (rdr.GetOrdinal ("BookId")),
      BookNumber = rdr.GetInt32 (rdr.GetOrdinal ("BookNumber")),
      SubNumber = ReadNullableInt (rdr, "SubNumber"),
      Sequence = ReadString (rdr, "Sequence"),
      Sort = ReadNullableInt (rdr, "Sort"),
    };

    static Genre MapGenre (SqliteDataReader rdr) => new Genre {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      ExternalId = rdr.GetInt64 (rdr.GetOrdinal ("ExternalId")),
      Name = ReadString (rdr, "Name"),
    };

    static Ladder MapLadder (SqliteDataReader rdr) => new Ladder {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
    };

    static Rung MapRung (SqliteDataReader rdr) => new Rung {
      OrderIdx = rdr.GetInt32 (rdr.GetOrdinal ("OrderIdx")),
      GenreId = rdr.GetInt32 (rdr.GetOrdinal ("GenreId")),
    };

    static Codec MapCodec (SqliteDataReader rdr) => new Codec {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      Name = ReadCodec (rdr, "Name"),
    };

    static ChapterInfo MapChapterInfo (SqliteDataReader rdr) => new ChapterInfo {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      BrandIntroDurationMs = rdr.GetInt32 (rdr.GetOrdinal ("BrandIntroDurationMs")),
      BrandOutroDurationMs = rdr.GetInt32 (rdr.GetOrdinal ("BrandOutroDurationMs")),
      RuntimeLengthMs = rdr.GetInt32 (rdr.GetOrdinal ("RuntimeLengthMs")),
      IsAccurate = ReadNullableBool (rdr, "IsAccurate"),
      BookId = ReadNullableInt (rdr, "BookId"),
      ComponentId = ReadNullableInt (rdr, "ComponentId"),
    };

    static Chapter MapChapter (SqliteDataReader rdr) => new Chapter {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      LengthMs = rdr.GetInt32 (rdr.GetOrdinal ("LengthMs")),
      StartOffsetMs = rdr.GetInt32 (rdr.GetOrdinal ("StartOffsetMs")),
      Title = ReadString (rdr, "Title"),
      ChapterInfoId = ReadNullableInt (rdr, "ChapterInfoId"),
      ParentChapterId = ReadNullableInt (rdr, "ParentChapterId"),
    };

    static Account MapAccount (SqliteDataReader rdr) => new Account {
      Id = rdr.GetInt32 (rdr.GetOrdinal ("Id")),
      Alias = ReadString (rdr, "Alias"),
      AudibleId = ReadString (rdr, "AudibleId"),
    };

    readonly struct Pair {
      public int First { get; init; }
      public int Second { get; init; }
    }

    readonly struct Triple {
      public int First { get; init; }
      public int Second { get; init; }
      public int Third { get; init; }
    }

    static Pair MapPair (SqliteDataReader rdr) => new Pair {
      First = rdr.GetInt32 (0),
      Second = rdr.GetInt32 (1),
    };

    static Triple MapTriple (SqliteDataReader rdr) => new Triple {
      First = rdr.GetInt32 (0),
      Second = rdr.GetInt32 (1),
      Third = rdr.GetInt32 (2),
    };

    // ---------------------------------------------------------------- read helpers (EF SQLite type formats, see schema header)

    static readonly string DT_FORMAT = "yyyy-MM-dd HH:mm:ss.FFFFFFF";

    static string ReadString (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? null : rdr.GetString (i);
    }

    static int? ReadNullableInt (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? (int?) null : rdr.GetInt32 (i);
    }

    static long? ReadNullableLong (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? (long?) null : rdr.GetInt64 (i);
    }

    static bool? ReadNullableBool (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? (bool?) null : rdr.GetInt64 (i) != 0;
    }

    static float? ReadNullableFloat (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? (float?) null : (float) rdr.GetDouble (i);
    }

    static DateTime ReadDate (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return DateTime.Parse (rdr.GetString (i), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces);
    }

    static DateTime? ReadNullableDate (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? (DateTime?) null : ReadDate (rdr, column);
    }

    static ECodec? ReadNullableCodec (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? (ECodec?) null : (ECodec) rdr.GetInt64 (i);
    }

    static ECodec ReadCodec (SqliteDataReader rdr, string column) => (ECodec) rdr.GetInt64 (rdr.GetOrdinal (column));

    static EDeliveryType? ReadNullableDeliveryType (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? (EDeliveryType?) null : (EDeliveryType) rdr.GetInt64 (i);
    }

    static EDownloadQuality? ReadNullableDownloadQuality (SqliteDataReader rdr, string column) {
      int i = rdr.GetOrdinal (column);
      return rdr.IsDBNull (i) ? (EDownloadQuality?) null : (EDownloadQuality) rdr.GetInt64 (i);
    }

    static EConversionState ReadConversionState (SqliteDataReader rdr, string column) =>
      (EConversionState) rdr.GetInt64 (rdr.GetOrdinal (column));

    static ERegion ReadRegion (SqliteDataReader rdr, string column) =>
      (ERegion) rdr.GetInt64 (rdr.GetOrdinal (column));

    // ---------------------------------------------------------------- exec helpers

    void ExecNonQuery (string sql, Action<Binder> bind = null) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        ExecuteNonQuery (conn, sql, bind);
      }
    }

    object ExecScalar (string sql, Action<Binder> bind = null) {
      lock (_syncRoot) {
        using var conn = OpenConnection ();
        return ExecuteScalar (conn, sql, bind);
      }
    }

    static void ExecuteNonQuery (SqliteConnection conn, string sql, Action<Binder> bind, SqliteTransaction tx = null) {
      using var cmd = conn.CreateCommand ();
      if (tx is not null)
        cmd.Transaction = tx;
      cmd.CommandText = sql;
      bind?.Invoke (new Binder (cmd));
      cmd.ExecuteNonQuery ();
    }

    static void ExecuteStatement (SqliteConnection conn, SqliteTransaction tx, string sql, int[] intParams = null) {
      using var cmd = conn.CreateCommand ();
      if (tx is not null)
        cmd.Transaction = tx;
      cmd.CommandText = sql;
      if (intParams is not null) {
        for (int i = 0; i < intParams.Length; i++)
          cmd.Parameters.AddWithValue ($"@p{i}", intParams[i]);
      }
      cmd.ExecuteNonQuery ();
    }

    static object ExecuteScalar (SqliteConnection conn, string sql, Action<Binder> bind, SqliteTransaction tx = null) {
      using var cmd = conn.CreateCommand ();
      if (tx is not null)
        cmd.Transaction = tx;
      cmd.CommandText = sql;
      bind?.Invoke (new Binder (cmd));
      return cmd.ExecuteScalar ();
    }

    static void ExecutePragma (SqliteConnection conn, string pragma) {
      using var cmd = conn.CreateCommand ();
      cmd.CommandText = pragma;
      cmd.ExecuteScalar ();
    }

    static List<T> Query<T> (SqliteConnection conn, string sql, Func<SqliteDataReader, T> map, Action<Binder> bind = null) {
      using var cmd = conn.CreateCommand ();
      cmd.CommandText = sql;
      bind?.Invoke (new Binder (cmd));
      using var rdr = cmd.ExecuteReader ();
      var list = new List<T> ();
      while (rdr.Read ())
        list.Add (map (rdr));
      return list;
    }

    static T QuerySingle<T> (SqliteConnection conn, string sql, Func<SqliteDataReader, T> map, Action<Binder> bind = null) {
      using var cmd = conn.CreateCommand ();
      cmd.CommandText = sql;
      bind?.Invoke (new Binder (cmd));
      using var rdr = cmd.ExecuteReader ();
      return rdr.Read () ? map (rdr) : default;
    }

    // ---------------------------------------------------------------- parameter binder (EF SQLite storage formats)

    sealed class Binder {
      readonly SqliteCommand _cmd;
      int _idx;

      public Binder (SqliteCommand cmd) => _cmd = cmd;

      // One boxed-value entry point; the switch keeps this AOT-safe (no reflection). Storage
      // formats match the EF SQLite provider (schema header item 4): DateTime -> TEXT
      // "yyyy-MM-dd HH:mm:ss.FFFFFFF" invariant, bool -> INTEGER 1/0, float -> REAL (via the
      // float->double expansion), enums -> INTEGER (0-based), null -> NULL.
      public void Add (object value) {
        string name = $"@p{_idx++}";
        switch (value) {
          case null:
            _cmd.Parameters.AddWithValue (name, DBNull.Value);
            break;
          case string s:
            _cmd.Parameters.AddWithValue (name, s);
            break;
          case int i:
            _cmd.Parameters.AddWithValue (name, i);
            break;
          case long l:
            _cmd.Parameters.AddWithValue (name, l);
            break;
          case bool b:
            _cmd.Parameters.AddWithValue (name, b ? 1L : 0L);
            break;
          case float f:
            _cmd.Parameters.AddWithValue (name, (double) f);
            break;
          case DateTime dt:
            _cmd.Parameters.AddWithValue (name, dt.ToString (DT_FORMAT, CultureInfo.InvariantCulture));
            break;
          case Enum e:
            _cmd.Parameters.AddWithValue (name, Convert.ChangeType (e, Enum.GetUnderlyingType (e.GetType ())));
            break;
          default:
            throw new ArgumentException ($"unsupported parameter type {value.GetType ()}");
        }
      }
    }
  }
}