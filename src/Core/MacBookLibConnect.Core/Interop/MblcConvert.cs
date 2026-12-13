// New file (plan Task 11, 2026-12-12) — no original counterpart: the convert-operation
// support types for the mblc_* facade — the ICancellation context, the per-op settings
// adapter, the conversion-selection rule and the aggregate progress reporter.
//
// Fidelity sources (read-only reference repo):
// - MblcConvertSelect.Select mirrors ConvertDGVControl.getDownloadConversions exactly:
//   per book — `multiPart && DeliveryType == MultiPartBook && Components.Any()` -> all
//   component Conversions sorted by Component.PartNumber; else the book's own Conversion.
//   Added null-guards (the original assumed non-null) — documented deviation.
// - MblcConvertContext mirrors the original ConversionContext usage: DownloadDecryptJob<T>
//   needs ICancellation; the ported SimpleConversionContext (Records.cs) does NOT implement
//   it, so the facade supplies its own (the original app had its own ConversionContext type
//   in Connect.app.gui.core — also not ported, GUI layer).
// - MblcConvertSettings adapts the LIVE DownloadSettings with per-call overrides
//   (quality / multiPart / keepEncrypted) — the original had no per-call overrides (the grid
//   used the global settings); the contract's convert_start parameters make them per-op.
//   The adapter never mutates the user's settings.
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using core.audiamus.booksdb;
using core.audiamus.connect;
using core.audiamus.util;

namespace MacBookLibConnect.Interop {

  /// <summary>
  /// The ICancellation context for DownloadDecryptJob&lt;T&gt; (the original app's
  /// ConversionContext equivalent). Carries the progress sink + the op's cancellation token.
  /// </summary>
  internal sealed class MblcConvertContext : ICancellation {
    public IProgress<ProgressMessage> Progress { get; }
    public CancellationToken CancellationToken { get; }

    public MblcConvertContext (IProgress<ProgressMessage> progress, CancellationToken cancellationToken) {
      Progress = progress;
      CancellationToken = cancellationToken;
    }
  }

  /// <summary>
  /// Per-op IDownloadSettings adapter: DownloadDirectory / AutoRefresh / AutoUpdateLibrary /
  /// AutoOpenDownloadDialog / IncludeAdultProducts / HideUnavailableProducts / InitialSorting
  /// delegate to the LIVE user settings; DownloadQuality / MultiPartDownload / KeepEncrypted
  /// Files are overridden by the convert_start call parameters. ChangedSettings is a no-op
  /// (a per-op copy is never mutated; the live settings own persistence).
  /// </summary>
  internal sealed class MblcConvertSettings : IDownloadSettings {
    private readonly IDownloadSettings _live;
    private readonly EDownloadQuality _quality;
    private readonly bool _multiPart;
    private readonly bool _keepEncrypted;

    public event EventHandler ChangedSettings {
      add { }
      remove { }
    }

    public MblcConvertSettings (
      IDownloadSettings live,
      EDownloadQuality quality,
      bool multiPart,
      bool keepEncrypted
    ) {
      _live = live;
      _quality = quality;
      _multiPart = multiPart;
      _keepEncrypted = keepEncrypted;
    }

    public bool AutoRefresh => _live.AutoRefresh;
    public bool AutoUpdateLibrary => _live.AutoUpdateLibrary;
    public bool AutoOpenDownloadDialog => _live.AutoOpenDownloadDialog;
    public bool IncludeAdultProducts => _live.IncludeAdultProducts;
    public bool HideUnavailableProducts => _live.HideUnavailableProducts;
    public string DownloadDirectory => _live.DownloadDirectory;
    public EInitialSorting InitialSorting => _live.InitialSorting;

    public EDownloadQuality DownloadQuality => _quality;
    public bool MultiPartDownload => _multiPart;
    public bool KeepEncryptedFiles => _keepEncrypted;
  }

  /// <summary>
  /// Resolves the ASIN list of a convert_start call to Conversions — the original
  /// getDownloadConversions rule (see file header). Missing ASINs are collected so the caller
  /// can report MBLC_ERR_NOT_FOUND with details. ASIN matching is case-insensitive
  /// (paste-tolerant; the original matched exact grid selections).
  /// </summary>
  internal static class MblcConvertSelect {

    internal static (List<Conversion> Conversions, List<string> Missing) Select (
      IReadOnlyList<Book> books,
      IReadOnlyList<string> asins,
      bool multiPart
    ) {
      List<Conversion> conversions = new ();
      List<string> missing = new ();

      foreach (string asin in asins) {
        Book book = books.FirstOrDefault (b =>
          string.Equals (b.Asin, asin, StringComparison.OrdinalIgnoreCase));
        if (book is null) {
          missing.Add (asin);
          continue;
        }

        if (multiPart && book.DeliveryType == EDeliveryType.MultiPartBook && book.Components.Any ()) {
          conversions.AddRange (book.Components
            .Where (c => c.Conversion is not null)
            .OrderBy (c => c.PartNumber)
            .Select (c => c.Conversion));
        } else if (book.Conversion is not null) {
          conversions.Add (book.Conversion);
        }
      }

      return (conversions, missing);
    }
  }

  /// <summary>
  /// IProgress&lt;ProgressMessage&gt; that accumulates the core's delta-only progress records
  /// into BATCH-AGGREGATE counters and fires PROGRESS events (see MblcEvent docs — the core's
  /// ProgressMessage carries deltas and no item identity; the original GUI showed three bars —
  /// an aggregate convert bar, a per-item download bar and a decrypt bar — while the facade
  /// has a single permille field, so it reports the aggregate, extended to count every step
  /// type: download + convert-copy per-mille steps and decrypt per-cent steps (×10)).
  ///
  /// Why aggregate rather than per-item (round-5 fix, 2026-12-13): DownloadDecryptJob runs
  /// decrypt (line 141) and conversion (line 215) as BACKGROUND tasks — while item N+1
  /// downloads, item N decrypts. "Current item" progress therefore cannot be tracked from
  /// identity-free deltas: the previous item's decrypt per-cent events (up to 1000 permille
  /// on their own) and convert-copy per-mille events pin any per-item accumulator at its cap
  /// almost immediately after each IncItem reset (observed in the field: the bar sat at 100%
  /// for the whole batch after the first item). The aggregate is monotonic and moves whenever
  /// any work is in flight; per-item position stays visible via progressDone/progressTotal.
  ///
  /// Estimated total work = items × 3000 steps (download ≤1000 per-mille + decrypt ≤100
  /// per-cent ×10 + convert copies ≤1000 per-mille per item — single-part books; multi-part
  /// component copies can exceed it and the cap engages, as the original's N×1000 aggregate
  /// cap did). Items that need no work (files already present) contribute nothing, so the bar
  /// can finish below 100% — the operation-completion event is the authoritative end signal.
  ///
  /// Thread-safe: Report is called from multiple conversion worker threads. A record with
  /// ItemCount starts a new batch (counters reset). FireEvent runs under _lockable to keep
  /// event ORDER consistent with counter updates; the lock order (_lockable -> EventLock) is
  /// one-way — no code path takes EventLock then _lockable, so there is no cycle (FireEvent
  /// itself never touches reporter state).
  /// </summary>
  internal sealed class MblcProgressReporter : IProgress<ProgressMessage> {
    private readonly object _lockable = new ();
    private readonly int _opHandle;
    private readonly int _profileHandle;
    private int _total;
    private int _done;
    private int _permille;

    internal MblcProgressReporter (int opHandle, int profileHandle) {
      _opHandle = opHandle;
      _profileHandle = profileHandle;
    }

    public void Report (ProgressMessage value) {
      lock (_lockable) {
        if (value.ItemCount is int total) {
          _total = total;
          _done = 0;
          _permille = 0;
        }
        // IncItem = an item STARTED (the job reports it before each item's download). It
        // advances _done only — no per-item permille reset: see the class doc (background
        // decrypt/convert of earlier items make per-item attribution impossible).
        if (value.IncItem is int incItem)
          _done += incItem;
        if (value.IncStepsPerCent is int cent)
          _permille += cent * 10;   // decrypt step (per-cent → permille)
        if (value.IncStepsPerMille is int mille)
          _permille += mille;       // download / convert-copy step
        int max = _total > 0 ? _total * 3000 : 0;
        if (_permille > max)
          _permille = max;
        // Normalize the batch aggregate onto the wire's 0..1000 permille field.
        int shown = max > 0 ? (int)((long)_permille * 1000 / max) : 0;

        MblcState.FireEvent (
          MblcEventKind.PROGRESS, MblcStatus.MBLC_OK, _opHandle, _profileHandle,
          0, -1, _total, _done, shown, null);
      }
    }
  }
}