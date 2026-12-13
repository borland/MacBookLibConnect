// New file (plan Task 11, 2026-12-12) — no original counterpart: the mblc_* facade's
// process-wide state — initialization, the profile/op handle tables, the event callback registration
// and event firing. Internal; the exports in MblcApi.cs are the only public surface.
//
// THREADING MODEL (plan Section 2.3 / Task 11 brief):
// - The C caller may invoke exports from any thread; the facade serializes state-table access
//   with monitors (MblcState.Sync / ErrorLock / EventLock).
// - Async core calls are bridged synchronously (MblcMarshal.RunSync) or run as background
//   operations (StartOp -> Task.Run). Events (state change / progress / log / completion) are
//   fired FROM WORKER THREADS; the Swift side marshals to its main actor.
// - The event callback is invoked SERIALLY (EventLock; the monitor is re-entrant per thread,
//   so a handler that logs re-entrantly on the same thread is tolerated — the Logging.LineSink
//   ThreadStatic guard suppresses that nested notification anyway). A handler must NOT block:
//   it runs on a core worker thread and holds the serialization lock; enqueue/marshal only.
//   A handler may safely call mblc_string_free / mblc_last_error / mblc_version (non-blocking,
//   no core-state locks); any other core call from a handler risks deadlock/starvation.
// - RULE ENFORCED THROUGHOUT: FireEvent is never called while holding any other lock
//   (no lock-ordering cycles between Sync and EventLock).
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using core.audiamus.aux;
using core.audiamus.booksdb;
using core.audiamus.connect;

namespace MacBookLibConnect.Interop {

  internal static unsafe class MblcState {

    #region locks + init state

    /// <summary>Guards the handle tables + init fields.</summary>
    internal static readonly object Sync = new ();

    /// <summary>Guards the last-error string.</summary>
    internal static readonly object ErrorLock = new ();

    /// <summary>Guards event-callback registration AND serializes callback invocations.</summary>
    internal static readonly object EventLock = new ();

    internal static bool Initialized;
    internal static string LastError;

    internal static MblcUserSettings Settings;
    internal static AudibleClient Client;

    /// <summary>
    /// The dbDir passed to mblc_init (null = the core's default location) — retained so
    /// synchronous maintenance exports (mblc_state_rescan) can open the same BookDatabase
    /// the client uses. Set once in mblc_init under Sync.
    /// </summary>
    internal static string DbDir;

    #endregion locks + init state

    #region profile handles

    /// <summary>
    /// The single current profile (mirrors AudibleClient's single Profile slot — the original
    /// app has exactly one current profile; selecting another replaces it). A NEW handle is
    /// allocated on every successful select; the previous handle becomes stale (subsequent use
    /// returns MBLC_ERR_NOT_FOUND — the caller must re-select).
    /// </summary>
    internal sealed class ProfileState {
      internal int Handle;
      internal uint ConfigId;
      internal int Region;          // ERegion ordinal
      internal string AccountId;
    }

    internal static int NextProfileHandle = 1;
    internal static ProfileState CurrentProfile;

    #endregion profile handles

    #region op handles

    internal sealed class OpState {
      internal int Handle;
      internal string Kind;            // "library_sync" / "convert"
      internal int ProfileHandle;      // the profile the op runs under (0 = none)
      internal CancellationTokenSource Cts;
      internal Task Task;
      internal MblcStatus Status = MblcStatus.MBLC_RUNNING;
      internal long CompletedSeq;      // completion order (bounded retention)
    }

    internal static int NextOpHandle = 1;
    internal static long NextCompletedSeq;
    internal static readonly Dictionary<int, OpState> Ops = new ();

    /// <summary>
    /// Completed op handles stay queryable (mblc_op_status) and event-correlatable; the table
    /// is bounded — beyond this many completed ops the oldest are dropped (running ops are
    /// never dropped). A dropped handle reports MBLC_ERR_NOT_FOUND.
    /// </summary>
    internal const int CompletedRetention = 256;

    /// <summary>
    /// Lets a work lambda reference its own op handle (assigned by StartOp BEFORE the task
    /// starts, so callbacks firing during the op see the final value).
    /// </summary>
    internal sealed class OpHandleHolder {
      internal int Handle;
    }

    #endregion op handles

    #region event callback

    // AOT-safe: a raw function pointer, NOT a managed delegate (the brief forbids managed
    // delegates across the C boundary). The C side passes `void (*)(const MblcEvent*, void*)`
    // with CallConvCdecl — matching this function-pointer type.
    internal static delegate* unmanaged[Cdecl]<MblcEvent*, void*, void> EventCallback;
    internal static void* EventUserData;

    #endregion event callback

    #region lifecycle helpers

    internal static bool EnsureInit () {
      lock (Sync)
        return Initialized;
    }

    /// <summary>
    /// Resolves a profile handle to its state + the live IAudibleApi; null when the handle is
    /// unknown/stale or no profile is selected (or the client's Api is unavailable).
    /// </summary>
    internal static (ProfileState Profile, IAudibleApi Api) ResolveProfile (int profileHandle) {
      lock (Sync) {
        ProfileState profile = CurrentProfile;
        if (profile is null || profile.Handle != profileHandle)
          return (null, null);
        IAudibleApi api = Client?.Api;
        return api is null ? (null, null) : (profile, api);
      }
    }

    #endregion lifecycle helpers

    #region op lifecycle

    /// <summary>
    /// Registers an op, assigns its handle (via <paramref name="holder"/> so work lambdas can
    /// reference it), and starts <paramref name="work"/> on the thread pool. The returned
    /// handle is positive; completion is reported by setting OpState.Status and firing an
    /// OPERATION_COMPLETED event (never while holding Sync).
    /// </summary>
    internal static int StartOp (
      string kind,
      int profileHandle,
      CancellationTokenSource cts,
      OpHandleHolder holder,
      Func<Task> work
    ) {
      OpState op;
      lock (Sync) {
        int handle = NextOpHandle++;
        op = new OpState {
          Handle = handle,
          Kind = kind,
          ProfileHandle = profileHandle,
          Cts = cts,
        };
        Ops[handle] = op;
        holder.Handle = handle;
        RetainBounded ();
      }

      // The async body lives in MblcOps (a SAFE class): C#'s "updated memory safety rules"
      // (CS8652, preview-gated since C# 13) reject `await` inside unsafe contexts, and
      // MblcState is unsafe (function-pointer fields) — so the awaitable work is factored out.
      op.Task = Task.Run (() => MblcOps.RunOpAsync (op, work));

      return op.Handle;
    }

    /// <summary>Cancels a running op (no-op + MBLC_OK when already terminal; NOT_FOUND unknown).</summary>
    internal static MblcStatus CancelOp (int opHandle) {
      lock (Sync) {
        if (!Ops.TryGetValue (opHandle, out OpState op))
          return MblcStatus.MBLC_ERR_NOT_FOUND;
        if (op.Status != MblcStatus.MBLC_RUNNING)
          return MblcStatus.MBLC_OK; // already terminal — cancellation is a no-op
        op.Cts?.Cancel ();
        return MblcStatus.MBLC_OK;
      }
    }

    /// <summary>
    /// Polls an op's status (false = unknown/stale handle). NOTE: cancelling a LIBRARY_SYNC
    /// op is best-effort — the core's GetLibraryAsync has no cancellation seam, so the sync
    /// runs to completion and the op then reports its real outcome (convert ops honour
    /// cancellation via the job's token).
    /// </summary>
    internal static bool TryGetOpStatus (int opHandle, out MblcStatus status) {
      lock (Sync) {
        if (Ops.TryGetValue (opHandle, out OpState op)) {
          status = op.Status;
          return true;
        }
        status = default;
        return false;
      }
    }

    /// <summary>
    /// Drops the oldest COMPLETED ops beyond <see cref="CompletedRetention"/> (call under Sync).
    /// </summary>
    private static void RetainBounded () {
      List<OpState> completed = Ops.Values
        .Where (o => o.Status != MblcStatus.MBLC_RUNNING)
        .OrderBy (o => o.CompletedSeq)
        .ToList ();
      int excess = completed.Count - CompletedRetention;
      for (int i = 0; i < excess; i++)
        Ops.Remove (completed[i].Handle);
    }

    #endregion op lifecycle

    #region event firing

    /// <summary>
    /// Builds and (when a callback is registered) invokes the C event callback synchronously
    /// on the calling thread. `message` is copied to core-allocated UTF-8; the callback owns
    /// it (must mblc_string_free). Never call while holding another lock.
    /// </summary>
    internal static void FireEvent (
      MblcEventKind kind,
      MblcStatus status,
      int opHandle,
      int profileHandle,
      int itemId,
      int state,
      int progressTotal,
      int progressDone,
      int progressPermille,
      string message
    ) {
      delegate* unmanaged[Cdecl]<MblcEvent*, void*, void> callback;
      void* userData;
      lock (EventLock) {
        callback = EventCallback;
        userData = EventUserData;
      }
      if (callback is null)
        return;

      MblcEvent evt = new () {
        kind = (int)kind,
        status = (int)status,
        opHandle = opHandle,
        profileHandle = profileHandle,
        itemId = itemId,
        state = state,
        progressTotal = progressTotal,
        progressDone = progressDone,
        progressPermille = progressPermille,
        message = MblcMarshal.StrToUtf8 (message),
      };

      // Serial invocation (see file header). The struct lives on this thread's stack for the
      // duration of the call — the callback must not retain the POINTER, only copies of what
      // it needs (and free evt.message via mblc_string_free).
      lock (EventLock)
        callback (&evt, userData);
    }

    /// <summary>Fires a STATE_CHANGED event for a conversion (asin = the row key).</summary>
    internal static void FireConversionState (int opHandle, int profileHandle, Conversion conversion) {
      if (conversion is null)
        return;
      FireEvent (
        MblcEventKind.STATE_CHANGED, MblcStatus.MBLC_OK, opHandle, profileHandle,
        conversion.Id, (int)conversion.State, 0, 0, 0, conversion.Asin);
    }

    /// <summary>
    /// Logging.LineSink subscription (wired in mblc_init): turns every level-filtered log
    /// line into an MBLC_EVENT_LOG. Runs on whichever thread logged.
    /// </summary>
    internal static void OnLogLine (string line) => FireEvent (
      MblcEventKind.LOG, MblcStatus.MBLC_OK, 0, 0, 0, -1, 0, 0, 0, line);

    #endregion event firing
  }

  /// <summary>
  /// The async work bodies of the facade operations (op runner + the two operation kinds).
  /// Deliberately a SAFE class: `await` is preview-gated (CS8652, "updated memory safety
  /// rules") inside unsafe contexts, and the facade types that hold function pointers
  /// (MblcState, MblcApi) are unsafe — so every awaitable body is factored out here. No
  /// pointers; internal; invoked only via StartOp's work delegate / the operation exports.
  /// </summary>
  internal static class MblcOps {

    /// <summary>
    /// Runs one op's work (the StartOp lambda body): awaits, maps the outcome to a status,
    /// stores it under Sync, then fires OPERATION_COMPLETED OUTSIDE the lock (rule: never
    /// FireEvent while holding another lock).
    /// </summary>
    internal static async Task RunOpAsync (MblcState.OpState op, Func<Task> work) {
      MblcStatus status;
      string message = null;
      try {
        await work ().ConfigureAwait (false);
        status = MblcStatus.MBLC_OK;
      } catch (OperationCanceledException) {
        status = MblcStatus.MBLC_ERR_CANCELLED;
        message = "operation cancelled";
      } catch (Exception exc) {
        MblcMarshal.SetError ($"{op.Kind} failed: {exc.Message}");
        status = MblcMarshal.ClassifyError (exc);
        message = exc.Message;
      }

      lock (MblcState.Sync)
        op.Status = status;
      MblcState.FireEvent (
        MblcEventKind.OPERATION_COMPLETED, status, op.Handle, op.ProfileHandle,
        0, -1, 0, 0, 0, message);
    }

    /// <summary>
    /// The library-sync work body (mblc_library_sync): GetLibraryAsync(resync) then cover
    /// images — the original BookLibForm resync flow. A null library = network failure
    /// (GetLibraryAsync swallows its exceptions and returns null — faithful core behavior).
    /// </summary>
    internal static async Task LibrarySyncWorkAsync (IAudibleApi api, bool resync) {
      core.audiamus.adb.json.LibraryResponse lib = await api.GetLibraryAsync (resync);
      if (lib is null)
        throw new MblcCoreException (
          MblcStatus.MBLC_ERR_NETWORK,
          "library fetch failed (network error or HTTP client unavailable)");
      await api.DownloadCoverImagesAsync ();
    }

    /// <summary>
    /// The convert work body (mblc_convert_start): progress reporter + cancellation context +
    /// per-op exporter + DownloadDecryptJob — mirroring the original MainForm convertAction
    /// flow (export only when ExportToAax is on). The job awaits every license/download/
    /// decrypt/convert task before returning (verified: per-conversion loop + final
    /// Task.WhenAll drain) — OPERATION_COMPLETED therefore means ALL work finished.
    /// </summary>
    internal static async Task ConvertWorkAsync (
      MblcState.OpHandleHolder holder,
      int profileHandle,
      IAudibleApi api,
      MblcConvertSettings opSettings,
      List<Conversion> conversions,
      CancellationTokenSource cts
    ) {
      int opHandle = holder.Handle; // assigned by StartOp BEFORE this body runs
      MblcProgressReporter progress = new (opHandle, profileHandle);
      MblcConvertContext context = new (progress, cts.Token);

      // Per-op exporter honoring the per-call multiPart parameter (documented deviation:
      // the original constructed ONE exporter with the global settings — a per-call override
      // would otherwise be meaningless for the export step).
      AaxExporter exporter = new (MblcState.Settings.ExportSettings, opSettings) {
        BookLibrary = MblcState.Client.BookLibraryExcerpt,
      };

      // Mirrors the original MainForm convertAction: export only when ExportToAax is on.
      ConvertDelegate<MblcConvertContext> convertAction = (book, ctx, onNewState) => {
        if (!(MblcState.Settings.ExportSettings.ExportToAax ?? false))
          return;
        exporter.Export (
          book, new SimpleConversionContext (ctx.Progress, ctx.CancellationToken), onNewState);
      };

      using DownloadDecryptJob<MblcConvertContext> job = new (
        api, opSettings, conv => MblcState.FireConversionState (opHandle, profileHandle, conv));

      await job.DownloadDecryptAndConvertAsync (conversions, progress, context, convertAction);
    }
  }
}