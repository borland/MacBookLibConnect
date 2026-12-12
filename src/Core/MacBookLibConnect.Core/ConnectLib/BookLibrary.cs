// Ported from src/Connect.lib.core/BookLibrary.cs — the EF Core data access is REPLACED by the
// hand-rolled SQLite repository core.audiamus.booksdb.sqlite.BookDatabase (plan Section 5 Q1:
// EF Core is banned under Native AOT), following the EF-call-site -> repository-method mapping
// table in the BookDatabase.cs header (every EF call site in this file is covered by it).
// Deviations (all behavior-preserving at the call-site level; see also BookDatabase.cs deviations
// 1-7, which this port relies on):
//   1. EF -> repository per the mapping table: GetBooks Include-chain -> GetBooksWithGraphs;
//      AddCoverImages -> GetAllBooks + UpdateBooks; account CRUD -> GetAccounts/
//      FindAccountByAudibleId/FindAccountById/AddAccount/UpdateAccount/DeleteAccount;
//      SaveFileNameSuffix/SavePersistentState/RestorePersistentState/GetPersistentState ->
//      UpdateConversion/FindConversionById; UpdateComponentProduct -> UpdateComponents;
//      GetChapters recursive Collection.Load -> LoadChapterInfoForBook/LoadChapterInfoForComponent
//      (the repository loads the FULL chapter tree eagerly, so the private recursive
//      getChapters(BookDbContext, ICollection<Chapter>) helper is gone);
//      UpdateLicenseAndChapters -> UpdateConversion + UpdateBook/UpdateComponent +
//      ReplaceChapterInfo (BookDatabase deviation 5: the original's ONE SaveChanges becomes
//      separate atomic repository calls, in the order documented there);
//      CheckUpdateFilesAndState -> GetAllConversions + UpdateConversions;
//      addRemBooks BookCompositeLists construction -> GetBookAsins/GetAllConversions/
//      GetAllComponents/GetSeries/GetSeriesBooks/GetAuthors/GetNarrators/GetGenres/GetLadders/
//      GetRungs/GetCodecs; addPageBooks (one SaveChanges per page) -> AddBookGraphs (one
//      transaction per page); addPersons pseudo ASINs -> GetNextPseudoAsin;
//      readd/removeBooks -> UpdateBook + UpdateConversion(s);
//      sinceLatestPurchaseDate -> GetLatestPurchaseDate;
//      cleanupDuplicateAuthors -> GetAuthorsWithBooks + ReplaceAuthorLinks + DeleteAuthor
//      (the original's in-memory book.Authors Remove/Add surgery is kept, per the mapping table).
//   2. EAGER loading replaces EF lazy loading: GetAllConversions wires conv.Book/conv.Component
//      (both sides), book.Components and comp.Conversion — everything checkRemoved/readd/
//      removeBooks dereference; GetBooksWithGraphs wires the original Include chain. Navigations
//      NOT loaded stay null (call sites below do not dereference them beyond what the original
//      did). Consequence for addGenres (BookDatabase deviation 6): genre comparisons use the
//      public ExternalId instead of reference equality, because GetGenres/GetRungs/GetLadders
//      load Genre instances per call (cross-call reference identity is not guaranteed).
//   3. `using R = core.audiamus.connect.Properties.Resources;` -> `using MacBookLibConnect.
//      Resources;` + FileExts.EncryptedFileExt/.DecryptedFileExt/.ExportedFileExt (Task 2 /
//      Section 5 Q6; values identical to the resx).
//   4. RegexOptions.Compiled dropped on _regexSeries (Q9 — AOT-hostile; the flag is a no-op
//      under Native AOT anyway).
//   5. addPageBooks' `catch (DbUpdateException)` (an EF type) -> `catch (SqliteException)` from
//      Microsoft.Data.Sqlite (what the repository throws on constraint/update failures); same
//      log-then-rethrow, and the generic catch after it is unchanged.
//   6. Update* repository methods write ALL scalar columns (BookDatabase deviation 3). Every
//      entity passed to them was loaded from this repository (or is freshly built by this file),
//      so unmodified rows are rewritten with identical values — the final database state matches
//      the original's modified-column-only SaveChanges. Specifically:
//      - SaveFileNameSuffix: original Attached the caller's conversion and saved only the
//        modified DownloadFileName; the port mutates then calls UpdateConversion (the conversion
//        comes from the GetBooks graph, so its scalars are current).
//      - CheckUpdateFilesAndState: the original persisted only tracked-modified conversions;
//        the port calls UpdateConversions on the profile's conversions (all of them) — final
//        state identical, more rows rewritten.
//      - removeBooks/readd: the original deferred everything to the page's SaveChanges;
//        readd now appends the re-added book to the page's book list and AddBookGraphs persists
//        it (Id != 0 -> UPDATE, BookDatabase deviation 4), preserving one-transaction-per-page;
//        removeBooks persists per marked book (UpdateBook + UpdateConversion(s)).
//      - AddCoverImagesAsync: tracks the books whose CoverImageFile was actually set and calls
//        UpdateBooks on them (the original's SaveChanges persisted the same set).
//   7. addBook no longer takes a data context (there is no DbContext.Add; AddBookGraphs does the
//      insert); addPersons takes the BookDatabase for GetNextPseudoAsin; the recursive
//      addChapters overload no longer takes a context (chapter-tree building is pure in-memory;
//      only the top-level addChapters persists, via ReplaceChapterInfo, which also performs the
//      original's "remove the old ChapterInfo" step — it deletes the existing row by FK).
//   8. GetChapters when the item has NO ChapterInfo row: the original threw ArgumentNullException
//      from EF's Entry(null); the port throws NullReferenceException at item.ChapterInfo.Chapters.
//      Both are inside the try — logged at level 1 and rethrown (same observable behavior).
//   9. _syncContext.Send marshaling is kept AS-IS (carry-forward (d) / Q7): SaveFileNameSuffix and
//      SavePersistentState still channel through the captured SynchronizationContext (null context
//      -> the SyncContextExtensions execute the delegate directly). The repository's per-file
//      in-process lock (Q7) serializes the actual SQLite writes; BookLibrary manages no locking.
//  10. The commented-out `ResourceGuard (LazyLoadingEnabled)` line in GetBooks is dropped (EF
//      ChangeTracker concept; it was commented out in the original).
//  11. "#nullable disable" added (the original project compiles nullable-oblivious; the ported
//      solution builds with Nullable=enable). Original BOM not carried over.
//  12. The original's `using var dbContext = new BookDbContext(...)` becomes a plain
//      `var db = new BookDatabase(_dbDir)` — the repository is NOT IDisposable (it opens one
//      pooled connection per operation and holds no long-lived state; BookDatabase.cs header
//      deviation 7), so there is nothing to dispose. Entity graphs may be held across operations.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using core.audiamus.aux;
using core.audiamus.aux.ex;
using core.audiamus.booksdb;
using core.audiamus.booksdb.ex;
using core.audiamus.booksdb.sqlite;
using core.audiamus.connect.ex;

using MacBookLibConnect.Resources;

using Microsoft.Data.Sqlite;

using static core.audiamus.aux.Logging;

namespace core.audiamus.connect {
  class BookLibrary : IBookLibrary {
    const int PAGE_SIZE = 200;

    public readonly string _dbDir = null;
    public readonly string IMG_DIR = Path.Combine (ApplEnv.LocalApplDirectory, "img");

    public readonly Dictionary<ProfileId, IEnumerable<Book>> _bookCache =
      new Dictionary<ProfileId, IEnumerable<Book>> ();

    private SynchronizationContext _syncContext;

    public BookLibrary (string dbDir = null) {
      _dbDir = dbDir;
      _syncContext = SynchronizationContext.Current;
    }

    public async Task<DateTime> SinceLatestPurchaseDateAsync (ProfileId profileId, bool resync) {
      return await Task.Run (() => sinceLatestPurchaseDate (profileId, resync));
    }

    public async Task AddRemBooksAsync (List<adb.json.Product> libProducts, ProfileId profileId, bool resync) {
      using var _ = new LogGuard (3, this, () => $"#items={libProducts.Count}, resync={resync}");
      await Task.Run (() => addRemBooks (libProducts, profileId, resync));
      await Task.Run (() => cleanupDuplicateAuthors ());
    }

    public async Task AddCoverImagesAsync (Func<string, Task<byte[]>> downloadFunc) {
      using var _ = new LogGuard (3, this);

      Directory.CreateDirectory (IMG_DIR);

      var db = new BookDatabase (_dbDir);
      var files = Directory.GetFiles (IMG_DIR);

      var books = db.GetAllBooks ()
        .Where (c => c.CoverImageFile is null || !files.Contains (c.CoverImageFile))
        .ToList ();

      Log (3, this, () => $"#img={books.Count}");
      // deviation 6: track the books actually changed; UpdateBooks is the SaveChanges equivalent
      var updated = new List<Book> ();
      foreach (Book book in books) {
        Log (3, this, () => book.ToString ());
        string url = book.CoverImageUrl;
        if (url is null)
          continue;
        byte[] img = await downloadFunc (url);
        if (img is null)
          continue;

        string ext = img.FindImageFormat ();
        if (ext is null)
          continue;
        string filename = $"{book.Asin}{ext}";
        string path = Path.Combine (IMG_DIR, filename);
        try {
          await File.WriteAllBytesAsync (path, img);

          book.CoverImageFile = path;
          updated.Add (book);
        } catch (Exception) { }
      }

      db.UpdateBooks (updated);
    }

    public IEnumerable<Book> GetBooks (ProfileId profileId) {
      using var _ = new LogGuard (3, this, () => profileId.ToString ());

      lock (_bookCache) {
        bool succ = _bookCache.TryGetValue (profileId, out var cached);
        if (succ) {
          Log (3, this, () => $"from cache, #books={cached.Count ()}");
          return cached;
        }
      }

      var db = new BookDatabase (_dbDir);

      // deviation 1/2: the original Include chain is the repository's eager-loading graph
      IEnumerable<Book> books = db.GetBooksWithGraphs ();

      var booksByProfile = books
        .Where (b => b.Conversion.AccountId == profileId.AccountId && b.Conversion.Region == profileId.Region)
        .ToList ();

      lock (_bookCache)
        _bookCache[profileId] = booksByProfile;

      Log (3, this, () => $"from DB, #books={booksByProfile.Count ()}");

      return booksByProfile;
    }

    public IEnumerable<AccountAlias> GetAccountAliases () {
      using var _ = new LogGuard (3, this);
      var db = new BookDatabase (_dbDir);
      var accounts = db.GetAccounts ();
      var contexts = accounts
        .Select (a => new AccountAlias (a.AudibleId, a.Alias))
        .ToList ();
      Log (3, this, () => $"#contexts={contexts.Count}");
      return contexts;
    }

    public AccountAliasContext GetAccountId (IProfile profile, bool newAlias) {
      using var _ = new LogGuard (3, this);
      var db = new BookDatabase (_dbDir);

      string accountId = profile.CustomerInfo.AccountId;
      var account = db.FindAccountByAudibleId (accountId);
      if (account is null) {
        List<uint> hashes = getAliasHashes ();
        account = new Account {
          AudibleId = accountId
        };
        db.AddAccount (account);
        return new AccountAliasContext (account.Id, profile.CustomerInfo.Name, hashes);
      } else {
        if (account.Alias.IsNullOrWhiteSpace () || newAlias) {
          if (newAlias)
            return new AccountAliasContext (account.Id, profile.CustomerInfo.Name, getAliasHashes ()) {
              Alias = account.Alias
            };
          else
            return new AccountAliasContext (account.Id, profile.CustomerInfo.Name, getAliasHashes ());
        } else
          return new AccountAliasContext (account.Id, null, null) {
            Alias = account.Alias
          };
      }

      List<uint> getAliasHashes () {
        return db.GetAccounts ()
          .ToList ()
          .Where (a => !a.Alias.IsNullOrWhiteSpace ())
          .Select (a => a.Alias.Checksum32 ())
          .ToList ();
      }
    }

    public bool RemoveAccountId (IProfileKey key) {
      using var _ = new LogGuard (3, this, () => $"id = {key.Id}");
      var db = new BookDatabase (_dbDir);
      string accountId = key.AccountId;
      var account = db.FindAccountByAudibleId (accountId);
      if (account == null)
        return false;
      db.DeleteAccount (account);
      return true;
    }


    public void SetAccountAlias (IProfileKey key, string alias) =>
      setAccountAlias ((int)key.Id, alias);

    public void SetAccountAlias (AccountAliasContext ctxt) =>
      setAccountAlias (ctxt.LocalId, ctxt.Alias);


    private void setAccountAlias (int id, string alias) {
      using var _ = new LogGuard (3, this, () => $"id = {id}, alias = \"{alias}\"" );
      if (alias.IsNullOrWhiteSpace ())
        return;
      var db = new BookDatabase (_dbDir);
      var account = db.FindAccountById (id);
      if (account is null)
        return;
      account.Alias = alias;
      db.UpdateAccount (account);
    }

    public void SaveFileNameSuffix (Conversion conversion, string suffix) {
      // run in main thread, to channel repository write invocations (deviation 9 / Q7)
      _syncContext.Send (saveFileNameSuffix, conversion, suffix);

      void saveFileNameSuffix (Conversion conversion, string suffix) {
        using var _ = new LogGuard (4, this);
        var db = new BookDatabase (_dbDir);
        // deviation 6: the original Attached the conversion and saved the modified
        // DownloadFileName only; UpdateConversion writes all current scalars
        conversion.DownloadFileName += suffix;
        db.UpdateConversion (conversion);
      }
    }

    public void SavePersistentState (Conversion conversion, EConversionState state) {
      // run in main thread, to channel repository write invocations (deviation 9 / Q7)
      _syncContext.Send (savePersistentState, conversion, state);

      void savePersistentState (Conversion conversion, EConversionState state) {
        using var _ = new LogGuard (4, this);
        var db = new BookDatabase (_dbDir);
        var conv = db.FindConversionById (conversion.Id);
        if (conv is null)
          return;
        updateState (conv, state, conversion);
        db.UpdateConversion (conv);
      }
    }

    public void RestorePersistentState (Conversion conversion) {
      using var _ = new LogGuard (4, this);
      var db = new BookDatabase (_dbDir);
      Conversion saved = db.FindConversionById (conversion.Id);
      if (saved is not null)
        conversion.State = saved.State;
    }

    public EConversionState GetPersistentState (Conversion conversion) {
      using var _ = new LogGuard (4, this);
      var db = new BookDatabase (_dbDir);
      Conversion saved = db.FindConversionById (conversion.Id);
      return saved?.State ?? EConversionState.unknown;
    }

    public void UpdateComponentProduct (IEnumerable<ProductComponentPair> componentPairs) {
      using var _ = new LogGuard (3, this);
      lock (this) {
        var db = new BookDatabase (_dbDir);
        // deviation 6: collect the touched components; UpdateComponents is the batched
        // SaveChanges equivalent (one transaction)
        var comps = new List<Component> ();
        foreach (var (item, comp) in componentPairs) {
          comp.RunTimeLengthSeconds = item.runtime_length_min * 60;
          comp.Title = item.title;
          comps.Add (comp);
        }
        db.UpdateComponents (comps);
      }
    }

    public void GetChapters (IBookCommon item) {
      if (item.ChapterInfo?.Chapters?.Count > 0)
        return;

      using var _ = new LogGuard (3, this, () => item.ToString ());

      try {
        var db = new BookDatabase (_dbDir);
        // deviation 1/2: LoadChapterInfoForBook/Component load the ChapterInfo reference AND the
        // full chapter tree eagerly (the original's recursive per-node Collection.Load helper is
        // gone); they also set item.ChapterInfo (null when absent — deviation 8)
        if (item is Book book)
          db.LoadChapterInfoForBook (book);
        else if (item is Component comp)
          db.LoadChapterInfoForComponent (comp);

        sortChapters (item.ChapterInfo.Chapters);

      } catch (Exception exc) {
        Log (1, this, () =>
          $"{item}, throwing{Environment.NewLine}" +
          $"{exc.Summary ()})");
        throw;
      }

    }

    public IEnumerable<Chapter> GetChaptersFlattened (IBookCommon item, List<List<ChapterExtract>> accuChapters) {
      GetChapters (item);

      var flattened = new List<Chapter> ();

      getChaptersFlattened (item.ChapterInfo?.Chapters, flattened, accuChapters, -1);

      return flattened;
    }


    public AudioQuality UpdateLicenseAndChapters (
      adb.json.ContentLicense license,
      Conversion conversion,
      EDownloadQuality downloadQuality
    ) {
      using var _ = new LogGuard (3, this, () => conversion.ToString ());
      try {
        var db = new BookDatabase (_dbDir);

        conversion.DownloadUrl = license.content_metadata.content_url.offline_url;

        var product = conversion.BookCommon;

        var voucher = license.voucher;

        // Key and IV
        product.LicenseKey = voucher?.key;
        product.LicenseIv = voucher?.iv;

        var aq = setDownloadFilenameAndCodec (license, conversion, downloadQuality);

        // file size
        product.FileSizeBytes = license.content_metadata?.content_reference?.content_size_in_bytes;

        // duration
        int? runtime = license.content_metadata?.chapter_info?.runtime_length_sec;
        if (runtime.HasValue)
          product.RunTimeLengthSeconds = runtime;

        updateState (conversion, EConversionState.license_granted);

        // deviation 1/6 (BookDatabase deviation 5): the original's ONE SaveChanges becomes
        // separate atomic repository calls, in the order documented in the BookDatabase header:
        // conversion update, book/component update, then the chapters (ReplaceChapterInfo —
        // which also performs the original's "remove the old ChapterInfo" step)
        db.UpdateConversion (conversion);

        if (product is Component comp)
          db.UpdateComponent (comp);
        else if (product is Book book)
          db.UpdateBook (book);

        addChapters (db, license, conversion);

        return aq;
      } catch (Exception exc) {
        Log (1, this, () =>
          $"{conversion}, throwing{Environment.NewLine}" +
          $"{exc.Summary ()})");
        throw;
      }

    }

    private static bool __checkUpdateAnswered;
    private static bool? __checkUpdateAnswer;

    public void CheckUpdateFilesAndState (
      ProfileId profileId,
      IDownloadSettings downloadSettings,
      IExportSettings exportSettings,
      Action<IConversion> callbackRefConversion,
      IInteractionCallback<InteractionMessage<BookLibInteract>, bool?> interactCallback
    ) {

      using var lg = new LogGuard (3, this);
      var db = new BookDatabase (_dbDir);

      var collectedCallbacks = new List<IConversion> ();

      // deviation 2: GetAllConversions eagerly wires conv.Book / book.Components / comp.Conversion
      // (what the original's lazy loading provided here)
      var conversions = db.GetAllConversions ();

      conversions = conversions
        .Where (c => c.AccountId == profileId.AccountId && c.Region == profileId.Region)
        .ToList ();

      var dnlddir = downloadSettings.DownloadDirectory;
      foreach (var conv in conversions) {
        var _ = conv.State switch {
          EConversionState.local_locked => checkLocalLocked (conv, callback, dnlddir),
          EConversionState.local_unlocked => checkLocalUnlocked (conv, callback, dnlddir),
          EConversionState.exported => checkExported (conv, callback, dnlddir, exportSettings?.ExportDirectory),
          EConversionState.converted => checkConverted (conv, callback, dnlddir),
          _ => false
        };
        checkRemoved (conv, callback);
      }

      if (collectedCallbacks.Any ()) {
        if (!__checkUpdateAnswered && interactCallback is not null) {
          __checkUpdateAnswer = interactCallback.Interact (
            new InteractionMessage<BookLibInteract> (
              ECallbackType.question3,
              null,
              new (EBookLibInteract.checkFile)));
          __checkUpdateAnswered = true;
        }

        Log (3, this, () => $"Interact response={__checkUpdateAnswer}");

        if (!__checkUpdateAnswer.HasValue)
          return;

        collectedCallbacks.ForEach (c => callbackRefConversion (c));

        if (__checkUpdateAnswer.HasValue && __checkUpdateAnswer.Value)
          // deviation 6: the original persisted only tracked-modified conversions; the port
          // rewrites the profile's conversions (final state identical)
          db.UpdateConversions (conversions);
      }

      void callback (IConversion conv) {
        collectedCallbacks.Add (conv);
      }
    }

    private void checkRemoved (Conversion conv, Action<IConversion> callback) {
      var book = conv.Book;
      if (book?.Deleted is null)
        return;
      bool removed = book.Deleted.Value;
      if (removed) {
        if (conv.State > EConversionState.unknown && conv.State < EConversionState.local_locked) {
          updateState (conv, EConversionState.unknown);
          callback (conv);
          Log (3, this, () => $"removed: {conv}");
        }
        foreach (var comp in book.Components) {
          var cconv = comp.Conversion;
          if (cconv.State > EConversionState.unknown && cconv.State < EConversionState.local_locked) {
            updateState (cconv, EConversionState.unknown);
            callback (cconv);
            Log (3, this, () => $"removed: {cconv}");
          }
        }
      } else {
        if (conv.State == EConversionState.unknown) {
          updateState (conv, EConversionState.remote);
          callback (conv);
          Log (3, this, () => $"re-added: {conv}");
        }
        foreach (var comp in book.Components) {
          var cconv = comp.Conversion;
          if (cconv.State == EConversionState.unknown) {
            updateState (cconv, EConversionState.remote);
            callback (cconv);
            Log (3, this, () => $"re-added: {cconv}");
          }
        }
      }
    }

    private bool checkLocalLocked (Conversion conv, Action<IConversion> callback, string downloadDirectory) =>
      checkFile (conv, FileExts.EncryptedFileExt, callback, downloadDirectory,
        EConversionState.remote, ECheckFile.deleteIfMissing | ECheckFile.relocatable);


    private bool checkLocalUnlocked (Conversion conv, Action<IConversion> callback, string downloadDirectory) {
      return checkLocal (conv, callback, downloadDirectory);
    }

    private bool checkLocal (
      Conversion conv,
      Action<IConversion> callback,
      string downloadDirectory,
      EConversionState? transientfallback = null
    ) {
      bool succ = checkFile (conv, FileExts.DecryptedFileExt, callback, downloadDirectory,
        EConversionState.local_locked, ECheckFile.relocatable, transientfallback);
      if (!succ)
        succ = checkFile (conv, FileExts.EncryptedFileExt, callback, downloadDirectory,
          EConversionState.remote, ECheckFile.deleteIfMissing | ECheckFile.relocatable, transientfallback);
      return succ;
    }

    private bool checkExported (
      Conversion conv, Action<IConversion> callback,
      string downloadDirectory, string exportDirectory
    ) {
      bool succ = checkFile (conv, FileExts.ExportedFileExt, callback, exportDirectory,
        EConversionState.local_unlocked, ECheckFile.none, EConversionState.converted_unknown);
      if (!succ)
        succ = checkLocal (conv, callback, downloadDirectory, EConversionState.converted_unknown);
      return succ;
    }

    static readonly IEnumerable<string> __extensions = new string[] { ".m3u", ".mp3", ".m4a", ".m4b" };

    private bool checkConverted (Conversion conv, Action<IConversion> callback, string downloadDirectory) {
      bool succ = checkConvertedFiles (conv, callback);
      if (!succ)
        succ = checkLocal (conv, callback, downloadDirectory, EConversionState.converted_unknown);
      return succ;
    }

    private bool checkConvertedFiles (Conversion conv, Action<IConversion> callback) {
      string dir = conv.DestDirectory.AsUncIfLong ();
      bool exists = false;
      if (Directory.Exists (dir)) {
        string[] files = Directory.GetFiles (dir);
        exists = files
          .Select (f => Path.GetExtension (f).ToLower ())
          .Where (e => __extensions.Contains (e))
          .Any ();
      }

      if (exists)
        return true;
      else {
        Log (3, this, () => $"not found: \"{conv.DownloadFileName.GetDownloadFileNameWithoutExtension()}\"");
        conv.State = EConversionState.converted_unknown;
        callback?.Invoke (conv);
        return false;
      }
    }

    private bool checkFile (
      Conversion conv,
      string ext,
      Action<IConversion> callback,
      string downloadDirectory,
      EConversionState fallback,
      ECheckFile flags,
      EConversionState? transientfallback = null
    ) {

      if (flags.HasFlag (ECheckFile.relocatable)) {
        if (downloadDirectory is null)
          return false;
        string path = (conv.DownloadFileName + ext).AsUncIfLong ();
        if (File.Exists (path))
          return true;

        if (conv.DownloadFileName is not null) {
          string filename = conv.DownloadFileName.GetDownloadFileNameWithoutExtension();
          string pathStub = Path.Combine (downloadDirectory, filename);
          path = (pathStub + ext).AsUncIfLong ();

          if (File.Exists (path)) {
            conv.DownloadFileName = pathStub;
            return true;
          }
        }
      } else {
        string filename = conv.DownloadFileName.GetDownloadFileNameWithoutExtension ();
        string pathStub = Path.Combine (downloadDirectory, filename);
        string path = (pathStub + ext).AsUncIfLong ();
        if (File.Exists (path))
          return true;
      }

      Log (3, this, () => $"not found \"{ext}\": \"{conv.DownloadFileName.GetDownloadFileNameWithoutExtension ()}\"");

      if (flags.HasFlag (ECheckFile.deleteIfMissing))
        conv.DownloadFileName = null;

      if (transientfallback.HasValue) {
        var tmp = conv.Copy ();
        tmp.State = transientfallback.Value;
        callback?.Invoke (tmp);
      }

      updateState (conv, fallback);
      if (!transientfallback.HasValue)
        callback?.Invoke (conv);

      return false;
    }

    private static void updateState (Conversion conversion, EConversionState state, Conversion original = null) {
      conversion.State = state;
      conversion.LastUpdate = DateTime.UtcNow;
      if (original is not null) {
        original.State = conversion.State;
        original.LastUpdate = conversion.LastUpdate;
        original.PersistState = conversion.State;
      }
    }

    private static AudioQuality setDownloadFilenameAndCodec (
      adb.json.ContentLicense license,
      Conversion conversion,
      EDownloadQuality downloadQuality
    ) {
      var product = conversion.BookCommon;

      product.DownloadQuality = downloadQuality;

      // download destination
      string dir = conversion.DownloadFileName;

      var sb = new StringBuilder ();

      // title plus asin plus codec.aaxc.m4b
      string title = product.Title.Prune ();
      title = title.Substring (0, Math.Min (20, title.Length));
      sb.Append (title);

      string asin = product.Asin;
      sb.Append ($"_{asin}_LC");

      AudioQuality aq = null;
      string format = license.content_metadata?.content_reference?.content_format?.ToLower ();
      bool succ = Enum.TryParse<ECodec> (format, out ECodec codec);
      if (succ) {
        product.FileCodec = codec;
        aq = codec.ToQuality ();
        if (aq is not null) {
          product.BitRate = aq.BitRate;
          product.SampleRate = aq.SampleRate;
          if (aq.BitRate.HasValue)
            sb.Append ($"_{aq.BitRate.Value}");
          if (aq.SampleRate.HasValue)
            sb.Append ($"_{aq.SampleRate.Value}");
        }
      }

      string filename = sb.ToString ();// + ".aaxc.m4b";
      string path = Path.Combine (dir, filename);
      conversion.DownloadFileName = path;
      return aq;
    }

    // internal instead of private for testing only
    // deviation 7: no DbContext — the chapter tree is built in memory (as the original did) and
    // persisted by ReplaceChapterInfo at the end (which deletes any existing ChapterInfo row,
    // matching the original's Entry(...).Reference(...).Load() + Remove of the old info)
    internal static void addChapters (BookDatabase db, adb.json.ContentLicense license, Conversion conversion) {
      var source = license?.content_metadata?.chapter_info;
      if (source is null)
        return;

      var product = conversion.BookCommon;

      ChapterInfo chapterInfo = new ChapterInfo ();
      if (product is Book book)
        book.ChapterInfo = chapterInfo;
      else if (product is Component comp)
        comp.ChapterInfo = chapterInfo;

      chapterInfo.BrandIntroDurationMs = source.brandIntroDurationMs ?? 0;
      chapterInfo.BrandOutroDurationMs = source.brandOutroDurationMs ?? 0;
      chapterInfo.IsAccurate = source.is_accurate;
      chapterInfo.RuntimeLengthMs = source.runtime_length_ms ?? 0;

      // the original returned early here, but the (empty) ChapterInfo was already added to the
      // context and linked — so it was persisted; the port persists it via ReplaceChapterInfo below
      if (!source.chapters.IsNullOrEmpty ()) {
        foreach (var ch in source.chapters) {
          Chapter chapter = new Chapter ();
          chapterInfo.Chapters.Add (chapter);

          setChapter (ch, chapter);

          if (!ch.chapters.IsNullOrEmpty ())
            addChapters (ch, chapter);
        }
      }

      if (product is Book b)
        db.ReplaceChapterInfo (b, chapterInfo);
      else if (product is Component c)
        db.ReplaceChapterInfo (c, chapterInfo);
    }

    private static void setChapter (adb.json.Chapter src, Chapter chapter) {
      chapter.LengthMs = src.length_ms ?? 0;
      chapter.StartOffsetMs = src.start_offset_ms ?? 0;
      chapter.Title = src.title;
    }

    // deviation 7: pure in-memory recursion (the original took a BookDbContext only to Add the
    // chapters; AddBookGraphs/ReplaceChapterInfo own persistence now)
    private static void addChapters (adb.json.Chapter source, Chapter parent) {
      foreach (var ch in source.chapters) {
        Chapter chapter = new Chapter ();

        parent.Chapters.Add (chapter);

        setChapter (ch, chapter);

        if (!ch.chapters.IsNullOrEmpty ())
          addChapters (ch, chapter);
      }
    }

    private void addRemBooks (List<adb.json.Product> libProducts, ProfileId profileId, bool resync) {
      lock (_bookCache)
        _bookCache.Remove (profileId);

      var db = new BookDatabase (_dbDir);

      // deviation 1: the BookCompositeLists material comes from the repository's flat getters
      // (GetAllConversions eagerly wires conv.Book/conv.Component/book.Components/comp.Conversion)
      var bcl = new BookCompositeLists (
        db.GetBookAsins (),
        db.GetAllConversions (),
        db.GetAllComponents (),
        db.GetSeries (),
        db.GetSeriesBooks (),
        db.GetAuthors (),
        db.GetNarrators (),
        db.GetGenres (),
        db.GetLadders (),
        db.GetRungs (),
        db.GetCodecs ()
      );


      int page = 0;
      int remaining = libProducts.Count;
      while (remaining > 0) {
        int count = Math.Min (remaining, PAGE_SIZE);
        int start = page * PAGE_SIZE;
        page++;
        remaining -= count;
        var subrange = libProducts.GetRange (start, count);
        addPageBooks (db, bcl, subrange, profileId, resync);
      }

      if (resync)
        removeBooks (db, bcl, libProducts, profileId);
    }


    private DateTime sinceLatestPurchaseDate (ProfileId profileId, bool resync) {
      DateTime dt = new DateTime (1970, 1, 1);
      if (resync)
        return dt;

      var db = new BookDatabase (_dbDir);

      // deviation 1: the repository reproduces the original's filter (PurchaseDate non-null AND
      // conversion account/region) and max; the epoch default and +1ms adjustment stay here
      DateTime? latest = db.GetLatestPurchaseDate (profileId.AccountId, profileId.Region);
      if (latest.HasValue && latest.Value != default)
        dt = latest.Value + TimeSpan.FromMilliseconds (1);

      return dt;
    }

    private void cleanupDuplicateAuthors () {
      var db = new BookDatabase (_dbDir);

      // deviation 1: GetAuthorsWithBooks wires author.Books/book.Authors (lazy-loading parity)
      var authors = db.GetAuthorsWithBooks ();

      var duplicates = authors
        .ToList ()
        .GroupBy (x => x.Name)
        .Where (g => g.Count () > 1)
        .ToList ();

      const int PseudoKeyLength = 7;
      foreach (var d in duplicates) {
        var asinAuthor = d.FirstOrDefault (d => d.Asin.Length > PseudoKeyLength);
        if (asinAuthor is null)
          continue;
        foreach (var author in d) {
          if (author == asinAuthor)
            continue;

          // the original's in-memory navigation surgery is kept (mapping table note):
          foreach (var book in author.Books) {
            book.Authors.Remove (author);
            book.Authors.Add (asinAuthor);
          }
          // deviation 1: the DB-side work the original's authors.Remove + SaveChanges did is
          // ReplaceAuthorLinks (re-point the AuthorBook rows) + DeleteAuthor (remove the row)
          db.ReplaceAuthorLinks (author, asinAuthor);
          db.DeleteAuthor (author);

        }
      }
    }

    private void addPageBooks (BookDatabase db, BookCompositeLists bcl, IEnumerable<adb.json.Product> products, ProfileId profileId, bool resync) {
      try {
        using var _ = new LogGuard (3, this, () => $"#items={products.Count ()}");

        // deviation 6: one list per page — new books AND re-added existing books (readd appends
        // them); AddBookGraphs persists the whole page in one transaction (Id == 0 -> INSERT,
        // Id != 0 -> UPDATE), matching the original's one SaveChanges per page
        var pageBooks = new List<Book> ();

        foreach (var product in products) {
          try {

            if (readd (bcl, product, profileId, resync, pageBooks))
              continue;

            Book book = addBook (product);

            addComponents (book, bcl.Components, product.relationships);

            addConversions (book, bcl.Conversions, profileId);

            addSeries (book, bcl.Series, bcl.SeriesBooks, product.relationships);

            addPersons (db, book, bcl.Authors, product.authors, b => b.Authors);
            addPersons (db, book, bcl.Narrators, product.narrators, b => b.Narrators);

            addGenres (book, bcl.Genres, bcl.Ladders, bcl.Rungs, product.category_ladders);

            addCodecs (book, bcl.Codecs, product.available_codecs);

            pageBooks.Add (book);

            Log (3, this, () => $"added: {book}");
          } catch (Exception exc) {
            Log (1, this, () =>
              $"asin={product.asin}, \"{product.title}\", throwing{Environment.NewLine}" +
              $"{exc.Summary ()})");
            throw;
          }
        }

        db.AddBookGraphs (pageBooks);
      } catch (SqliteException exc) {
        // deviation 5: SqliteException is the repository's DbUpdateException equivalent
        Log (1, this, () => exc.ToString());
        throw;
      } catch (Exception exc) {
        Log (1, this, () => exc.Summary ());
        throw;
      }
    }

    private bool readd (BookCompositeLists bcl, adb.json.Product product, ProfileId profileId, bool resync, List<Book> pageBooks) {
      if (bcl.BookAsins.Contains (product.asin)) {
        if (!resync)
          return true;

        // deviation 2: conv.Book / bk.Components / comp.Conversion are eagerly wired by
        // GetAllConversions (no lazy loading here)
        var bk = bcl.Conversions
          .FirstOrDefault (conv => string.Equals (conv.Book?.Asin, product.asin))?.Book;
        if (!(bk?.Deleted ?? false))
          return true;

        bk.Deleted = false;
        bk.Conversion.AccountId = profileId.AccountId;
        bk.Conversion.Region = profileId.Region;
        if (bk.Conversion.State < EConversionState.local_locked)
          updateState (bk.Conversion, EConversionState.remote);

        foreach (var comp in bk.Components) {
          if (comp.Conversion.State < EConversionState.local_locked)
            updateState (comp.Conversion, EConversionState.remote);
          comp.Conversion.AccountId = profileId.AccountId;
          comp.Conversion.Region = profileId.Region;
        }

        // deviation 6: persisted by the page's AddBookGraphs (Id != 0 -> UPDATE), like the
        // original's deferred page SaveChanges
        pageBooks.Add (bk);

        Log (3, this, () => $"readded: {bk}");

        return true;
      } else
        return false;
    }

    // deviation 7: no data-context parameter — there is no DbContext.Add; the book joins the
    // page's list in addPageBooks and AddBookGraphs inserts it
    private static Book addBook (adb.json.Product product) {
      Book book = new Book {
        Asin = product.asin,
        Title = product.title,
        Subtitle = product.subtitle,
        PublisherName = product.publisher_name,
        PublisherSummary = product.publisher_summary,
        MerchandisingSummary = product.merchandising_summary,
        AverageRating = product.rating?.overall_distribution?.average_rating,
        RunTimeLengthSeconds = product.runtime_length_min.HasValue ? product.runtime_length_min.Value * 60 : null,
        AdultProduct = product.is_adult_product,
        PurchaseDate = product.purchase_date,
        ReleaseDate = product.release_date ?? product.issue_date,
        Language = product.language,
        CoverImageUrl = product.product_images?._500,
        Sku = product.sku,
        SkuLite = product.sku_lite
      };

      bool succ = Enum.TryParse<EDeliveryType> (product.content_delivery_type, out var deltype);
      if (succ)
        book.DeliveryType = deltype;

      if (!product.format_type.IsNullOrEmpty ())
        book.Unabridged = product.format_type == "unabridged";

      return book;
    }

    private static void addComponents (Book book, ICollection<Component> components, IEnumerable<adb.json.Relationship> itmRelations) {
      var relations = itmRelations?
        .Where (r => r.relationship_to_product == "child" && r.relationship_type == "component")
        .ToList ();

      if (relations.IsNullOrEmpty ())
        return;

      foreach (var rel in relations) {
        int.TryParse (rel.sort, out int partNum);
        var component = new Component {
          Asin = rel.asin,
          Title = rel.title,
          Sku = rel.sku,
          SkuLite = rel.sku_lite,
          PartNumber = partNum
        };

        components.Add (component);
        book.Components.Add (component);
      }
    }

    const string REGEX_SERIES = @"(\d+)(\.(\d+))?";
    // deviation 4 (Q9): RegexOptions.Compiled dropped — unsupported under Native AOT
    static readonly Regex _regexSeries = new Regex (REGEX_SERIES);

    private static void addSeries (Book book, ICollection<Series> series, ICollection<SeriesBook> seriesBooks, IEnumerable<adb.json.Relationship> itmRelations) {
      if (itmRelations is null)
        return;

      var itmSeries = itmRelations.Where (r => r.relationship_to_product == "parent" && r.relationship_type == "series").ToList ();

      foreach (var itmSerie in itmSeries) {
        var serie = series.FirstOrDefault (s => s.Asin == itmSerie.asin);
        if (serie is null) {
          serie = new Series {
            Asin = itmSerie.asin,
            Title = itmSerie.title,
            Sku = itmSerie.sku,
            SkuLite = itmSerie.sku_lite
          };
          series.Add (serie);
        }

        var seriesBook = new SeriesBook {
          Book = book,
          Series = serie,
          Sequence = itmSerie.sequence
        };

        bool succ = int.TryParse (itmSerie.sort, out int sort);
        if (succ)
          seriesBook.Sort = sort;

        Match match = _regexSeries.Match (itmSerie.sequence);
        if (match.Success) {

          int n = match.Groups.Count;
          if (n >= 2) {

            string major = match.Groups[1].Value;
            succ = int.TryParse (major, out int num);
            if (succ) {
              seriesBook.BookNumber = num;

              if (n >= 3) {
                string minor = match.Groups[3].Value;
                succ = int.TryParse (minor, out int subnum);
                if (succ)
                  seriesBook.SubNumber = int.Parse (minor);
              }
            }
          }
        }

        seriesBooks.Add (seriesBook);
        book.Series.Add (seriesBook);
      }
    }

    // deviation 7: takes the BookDatabase for GetNextPseudoAsin (the original used the DbContext)
    private static void addPersons<TPerson> (
      BookDatabase db,
      Book book,
      ICollection<TPerson> persons,
      IEnumerable<adb.json.IPerson> itmPersons,
      Func<Book, ICollection<TPerson>> getBookPersons
    )
      where TPerson : class, IPerson, new() {
      if (itmPersons is null)
        return;

      foreach (var itmPerson in itmPersons) {
        TPerson person = null;
        if (itmPerson.asin is null) {
          person = persons.FirstOrDefault (a => a.Name == itmPerson.name);
          if (person is null)
            itmPerson.asin = db.GetNextPseudoAsin (typeof (TPerson));
        }
        if (person is null)
          person = persons.FirstOrDefault (a => a.Asin == itmPerson.asin);

        if (person is null) {
          person = new TPerson {
            Asin = itmPerson.asin,
            Name = itmPerson.name
          };

          persons.Add (person);

        }
        person.Books.Add (book);
        getBookPersons (book).Add (person);
      }
    }


    private static void addGenres (Book book, ICollection<Genre> genres, ICollection<Ladder> ladders, ICollection<Rung> rungs, IEnumerable<adb.json.Category> itmCategories) {
      if (itmCategories is null)
        return;

      var categories = itmCategories.Where (c => c.root == "Genres").ToList ();

      foreach (var category in categories) {
        var ladder = new Ladder ();

        for (int i = 0; i < category.ladder.Length; i++) {
          var itmLadder = category.ladder[i];
          int idx = i + 1;
          bool succ = long.TryParse (itmLadder.id, out long id);
          if (!succ)
            continue;

          var genre = genres.FirstOrDefault (g => g.ExternalId == id);
          if (genre is null) {
            genre = new Genre {
              ExternalId = id,
              Name = itmLadder.name
            };
            genres.Add (genre);
          }

          book.Genres.Add (genre);

          // deviation 2 (BookDatabase deviation 6): the original compared rung.Genre == genre by
          // reference (EF identity map); the repository loads Genre instances per call, so the
          // comparison is by the public ExternalId instead — same rows, same outcome
          var rung = rungs.FirstOrDefault (r => r.OrderIdx == idx && r.Genre?.ExternalId == genre.ExternalId);
          if (rung is null) {
            rung = new Rung {
              OrderIdx = idx,
              Genre = genre
            };
            rungs.Add (rung);
          }

          ladder.Rungs.Add (rung);

        }

        var existingLadder = ladders.FirstOrDefault (l => equals (l, ladder));

        if (existingLadder is null)
          ladders.Add (ladder);
        else
          ladder = existingLadder;

        book.Ladders.Add (ladder);

      }

      // local function
      static bool equals (Ladder oldLadder, Ladder newLadder) {
        if (newLadder.Rungs.Count != oldLadder.Rungs.Count)
          return false;
        var rungs = oldLadder.Rungs.OrderBy (r => r.OrderIdx);
        var iter1 = newLadder.Rungs.GetEnumerator ();
        var iter2 = rungs.GetEnumerator ();
        while (iter1.MoveNext ()) {
          iter2.MoveNext ();
          var r1 = iter1.Current;
          var r2 = iter2.Current;
          // deviation 2 (BookDatabase deviation 6): ExternalId comparison instead of reference
          if (r1.Genre?.ExternalId != r2.Genre?.ExternalId)
            return false;
        }
        return true;
      }
    }


    private static void addCodecs (Book book, ICollection<Codec> codecList, IEnumerable<adb.json.Codec> itmCodecs) {
      if (itmCodecs is null)
        return;

      foreach (var itmCodec in itmCodecs) {
        bool succ = Enum.TryParse<ECodec> (itmCodec.name, out var codecName);
        if (!succ)
          continue;

        var codec = codecList.FirstOrDefault (c => c.Name == codecName);
        if (codec is null) {
          codec = new Codec {
            Name = codecName
          };

          codecList.Add (codec);
        }

        book.Codecs.Add (codec);
      }
    }

    private static void addConversions (Book book, ICollection<Conversion> conversions, ProfileId profileId) {
      // default
      {
        var conversion = new Conversion {
          AccountId = profileId.AccountId,
          Region = profileId.Region
        };
        updateState (conversion, EConversionState.remote);
        book.Conversion = conversion;
        conversions.Add (conversion);
      }

      // components
      foreach (var component in book.Components) {
        if (component.Conversion is not null)
          continue;

        var conversion = new Conversion {
          State = EConversionState.remote,
          AccountId = profileId.AccountId,
          Region = profileId.Region
        };
        component.Conversion = conversion;
        conversions.Add (conversion);
      }

    }

    private void removeBooks (
      BookDatabase db,
      BookCompositeLists bcl,
      IEnumerable<adb.json.Product> products,
      ProfileId profileId
    ) {
      try {
        using var _ = new LogGuard (3, this, () => $"#items={products.Count ()}");

        var currentAsins = products.Select ( p=> p.asin).ToList ();
        var removeAsins = bcl.BookAsins.Except (currentAsins).ToList ();
        if (!removeAsins.Any ())
          return;

        Log (3, this, () => $"# to be removed={removeAsins.Count} (not yet filtered by profile)");

        int nRemoved = 0;
        foreach (string asin in removeAsins) {

          var book = bcl.Conversions.FirstOrDefault (conv => string.Equals (conv.Book?.Asin, asin))?.Book;
          if (book is null)
            continue;

          if (book.Conversion.AccountId != profileId.AccountId || book.Conversion.Region != profileId.Region) {
            Log (3, this, () => $"different profile, ignored: {asin}");
            continue;
          }

          book.Deleted = true;
          if (book.Conversion.State < EConversionState.local_locked)
            updateState (book.Conversion, EConversionState.unknown);
          foreach (var comp in book.Components) {
            if (comp.Conversion.State < EConversionState.local_locked)
              updateState (comp.Conversion, EConversionState.unknown);
          }
          Log (3, this, () => $"marked as removed: {book}");

          // deviation 6: the original's single deferred SaveChanges becomes per-book atomic
          // updates (book + its conversion + component conversions); unmodified rows are
          // rewritten with identical values, so the final state matches
          db.UpdateBook (book);
          db.UpdateConversion (book.Conversion);
          foreach (var comp in book.Components)
            db.UpdateConversion (comp.Conversion);

          nRemoved++;
        }

        Log (3, this, () => $"# actually marked as removed={nRemoved}");
      } catch (Exception exc) {
        Log (1, this, () => exc.Summary ());
        throw;
      }

    }

    private void getChaptersFlattened (IEnumerable<Chapter> source, List<Chapter> dest, List<List<ChapterExtract>> accuChapters, int level) {
      if (source.IsNullOrEmpty ())
        return;

      using var rg = new ResourceGuard (x => { if (x) level++; else level--; });
      if (accuChapters?.Count < level + 1)
        accuChapters?.Add (new List<ChapterExtract> ());
      var accu = accuChapters?[level];
      foreach (var ch in source) {
        dest.Add (new Chapter(ch));
        accu?.Add (new ChapterExtract (ch.Title, ch.LengthMs));
        getChaptersFlattened (ch.Chapters, dest, accuChapters, level);
      }
    }

    // deviation 1: the original's recursive getChapters (BookDbContext, ICollection<Chapter>)
    // helper is gone — LoadChapterInfoForBook/Component load the full chapter tree eagerly

    private void sortChapters (ICollection<Chapter> chapters) {
      if (chapters.IsNullOrEmpty ())
        return;
      if (chapters is List<Chapter> list)
        list.Sort ((x, y) => x.StartOffsetMs.CompareTo (y.StartOffsetMs));

      chapters.ForEach (ch => sortChapters (ch.Chapters));
    }



  }

}