// New file (plan Task 11, 2026-12-12) — no original counterpart: marshaling helpers for the
// mblc_* C-ABI facade (plan Section 2.3). Internal; exercised directly by the test project
// (InternalsVisibleTo) for the pure parts (string round-trip, status mapping).
//
// AOT notes: Encoding.UTF8 / NativeMemory / ExceptionDispatchInfo / Task.Run are all BCL and
// Native-AOT-safe; no reflection, no managed delegates cross the boundary (event callbacks are
// `delegate* unmanaged[Cdecl]` function pointers — see MblcState/MblcApi).
#nullable disable
using System;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using core.audiamus.connect;

namespace MacBookLibConnect.Interop {

  internal static unsafe class MblcMarshal {

    /// <summary>
    /// Timeout for the synchronous bridges of async core calls (mblc_login_complete,
    /// mblc_profiles_list, mblc_profile_select, mblc_profile_remove, mblc_init's DB startup).
    /// Generous because login_complete performs a live HTTP registration; on timeout the
    /// background work is NOT cancelled (it keeps running) — documented in mblc.h.
    /// </summary>
    internal const int SyncTimeoutMs = 120_000;

    #region UTF-8 string marshaling

    /// <summary>
    /// Reads a NUL-terminated UTF-8 string from native memory; null for a null pointer.
    /// The pointer is BORROWED (the caller keeps ownership — for caller-allocated strings).
    /// </summary>
    internal static string StrFromUtf8 (byte* s) {
      if (s is null)
        return null;
      nint len = 0;
      while (*(s + len) != 0)
        len++;
      return Encoding.UTF8.GetString (new Span<byte> (s, (int)len));
    }

    /// <summary>
    /// Copies a managed string into core-allocated NUL-terminated native memory
    /// (NativeMemory.Alloc — NOT libc malloc; see MblcTypes.cs header). Returns null for a
    /// null input. The caller MUST release the result with mblc_string_free (or the matching
    /// list-free function) and MUST NOT pass it to free().
    /// </summary>
    internal static byte* StrToUtf8 (string s) {
      if (s is null)
        return null;
      byte[] bytes = Encoding.UTF8.GetBytes (s);
      byte* ptr = (byte*)NativeMemory.Alloc ((nuint)(bytes.Length + 1));
      Marshal.Copy (bytes, 0, (IntPtr)ptr, bytes.Length);
      *(ptr + bytes.Length) = 0;
      return ptr;
    }

    /// <summary>Releases a string allocated by StrToUtf8 (null-safe; idempotent-safe).</summary>
    internal static void FreeUtf8 (byte* s) {
      if (s is not null)
        NativeMemory.Free (s); // NativeMemory.Free takes void* (byte* converts implicitly)
    }

    #endregion UTF-8 string marshaling

    #region async -> sync bridging

    /// <summary>
    /// Runs an async core call on the thread pool and blocks the calling (C) thread until it
    /// completes or <see cref="SyncTimeoutMs"/> elapses. The original GUI awaited these calls
    /// on its UI context; the C-ABI contract is synchronous, so the facade bridges via
    /// Task.Run + Wait. Callers (Swift) must invoke the blocking exports from a background
    /// queue — documented in mblc.h.
    /// </summary>
    internal static T RunSync<T> (Func<Task<T>> func) {
      Task<T> task = Task.Run (func);
      TryWait (task);
      return task.Result; // task completed (Wait returned true) — no rethrow possible
    }

    internal static void RunSync (Action action) {
      Task task = Task.Run (action);
      TryWait (task);
    }

    private static void TryWait (Task task) {
      try {
        if (!task.Wait (SyncTimeoutMs))
          throw new TimeoutException (
            $"core operation did not complete within {SyncTimeoutMs} ms (the background work keeps running)");
      } catch (AggregateException ae) when (ae.InnerException is not null) {
        // Task.Wait wraps; surface the original exception so callers see the real cause.
        ExceptionDispatchInfo.Capture (ae.InnerException).Throw ();
      }
    }

    #endregion async -> sync bridging

    #region status mapping

    /// <summary>
    /// Maps the core's EAuthorizeResult (login/registration flow) to a facade status.
    /// Faithful to the original NewProfileForm UX: `result < succ` = failure dialogs;
    /// succ AND deregistrationFailed are both treated as informational SUCCESS by the
    /// original (deregistrationFailed only means a previous device profile existed — the
    /// deregister step is a TODO stub in the ported AudibleClient.ConfigParseExternalLogin
    /// ResponseAsync, exactly as in the original). invalidUrl = the pasted URL could not be
    /// parsed as an auth redirect.
    /// </summary>
    internal static MblcStatus MapAuthorizeResult (EAuthorizeResult result) => result switch {
      EAuthorizeResult.succ => MblcStatus.MBLC_OK,
      // AudibleClient.RemoveProfileAsync's own success condition is `result >= succ` — mirror it.
      EAuthorizeResult.deregistrationFailed or EAuthorizeResult.removeProfileFailed => MblcStatus.MBLC_OK,
      EAuthorizeResult.invalidUrl => MblcStatus.MBLC_ERR_INVALID_ARG,
      _ => MblcStatus.MBLC_ERR_AUTH, // none / authorizationFailed / registrationFailed / removeFailed
    };

    /// <summary>Maps an exception escaping a facade call/op to a status (op completion events).</summary>
    internal static MblcStatus ClassifyError (Exception exc) => exc switch {
      MblcCoreException mce => mce.Status,
      TimeoutException => MblcStatus.MBLC_ERR_TIMEOUT,
      OperationCanceledException => MblcStatus.MBLC_ERR_CANCELLED,
      ArgumentException => MblcStatus.MBLC_ERR_INVALID_ARG,
      _ => MblcStatus.MBLC_ERR_OPERATION,
    };

    #endregion status mapping

    #region last error

    internal static void SetError (string message) {
      lock (MblcState.ErrorLock)
        MblcState.LastError = message;
    }

    internal static string GetError () {
      lock (MblcState.ErrorLock)
        return MblcState.LastError;
    }

    /// <summary>Clears the last-error slot (called at the start of failing-prone exports).</summary>
    internal static void ClearError () => SetError (null);

    #endregion last error
  }

  /// <summary>
  /// An exception carrying an explicit MblcStatus — thrown by facade operation bodies whose
  /// failure should map to a specific status (e.g. a null library fetch = NETWORK).
  /// </summary>
  internal sealed class MblcCoreException : Exception {
    internal MblcStatus Status { get; }

    internal MblcCoreException (MblcStatus status, string message) : base (message) =>
      Status = status;
  }
}