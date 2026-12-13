// New file (plan Task 11, 2026-12-12) — no original counterpart: the C-ABI facade exports
// (plan Section 2.3). A static class of [UnmanagedCallersOnly(CallConvCdecl)] methods — the
// first REAL Native-AOT roots of the core (gate-integrity note, plan Section 3): from this
// task on the publish is non-vacuous and every Verify gate must confirm the mblc_* symbols
// via `nm -gU` on the dylib.
//
// AOT EXPORT MECHANISM (verified empirically 2026-12-12, SDKs 10.0.404 + 11.0.100):
// Native AOT only roots/exports [UnmanagedCallersOnly] methods that carry an EXPLICIT
// EntryPoint = "name" — without it, ILC's UnmanagedEntryPointsRootProvider yields no export
// name, the method is not a trimming root, and the entire facade is trimmed away (symptom:
// a ~1 MB dylib exporting a single symbol). Hence every export below sets
// EntryPoint = "<method name>". Signature shapes verified on osx-arm64 (publish + ctypes
// round-trip): byte* params/returns, enum params, struct-pointer out params, void*, and
// `delegate* unmanaged[Cdecl]` function-pointer params (the event-callback case).
//
// DESIGN (per the Task 11 brief):
// - Synchronous + handle-based. NO async Task crosses the boundary: async core calls are
//   bridged synchronously (MblcMarshal.RunSync — call the blocking exports from a background
//   queue!) or started as background operations (MblcState.StartOp -> Task.Run) whose
//   completion is reported via OPERATION_COMPLETED events + mblc_op_status polling.
// - NO managed delegates cross the boundary: the event callback is a raw
//   `delegate* unmanaged[Cdecl]<MblcEvent*, void*, void>` function pointer (AOT-safe).
// - Events fire FROM WORKER THREADS (the Swift side marshals to its main actor); callback
//   invocations are serialized (MblcState.EventLock) and handlers must not block.
// - AllowUnsafeBlocks: the Core csproj sets `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`
//   project-wide (the minimal-change option, documented in the csproj comment — the facade is
//   pointer-heavy, so per-class marking would touch nearly every member anyway); `unsafe`
//   itself appears only in the Interop files (grep-verified at Task 11 verification).
// - Bools cross the boundary as int (0/non-zero) on BOTH sides — C `_Bool` (1 byte) vs the
//   CLR's bool marshaling is ambiguous under [UnmanagedCallersOnly]; int is unambiguous.
//   mblc.h declares them as int accordingly.
// - String ownership: see MblcTypes.cs header (core-allocated UTF-8 via NativeMemory, released
//   exclusively via mblc_string_free / mblc_profile_list_free / mblc_book_list_free; caller
//   strings are borrowed for the call duration only).
//
// FIDELITY: the facade wraps the ported core (Tasks 7-10) without altering it; the flows it
// mirrors are the original GUI's (read-only reference repo): NewProfileForm (login),
// ManageProfilesForm (select/remove), BookLibForm (resync), MainForm (init + convertAction +
// post-select settings persistence), ConvertDGVControl.getDownloadConversions (selection).
// Deviations are documented per-method below and in the plan's Task 11 state note.
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using core.audiamus.aux;
using core.audiamus.booksdb;
using core.audiamus.booksdb.sqlite;
using core.audiamus.common;
using core.audiamus.connect;

namespace MacBookLibConnect.Interop {

  /// <summary>
  /// The mblc_* C-ABI surface (plan Section 2.3). Mirrored declaration-by-declaration in
  /// macos/Interop/include/mblc.h (module MBLC). Every export is [UnmanagedCallersOnly] with
  /// CallConvCdecl; none may be called re-entrantly from an event-callback handler except
  /// mblc_string_free / mblc_last_error / mblc_version (see MblcState.cs header).
  /// </summary>
  public static unsafe class MblcApi {

    #region init

    /// <summary>
    /// One-time core setup: log level, DB schema startup (the original app-startup call —
    /// MainForm init: BookDbContextLazyLoad.StartupAsync), settings load, AudibleClient
    /// construction, log-line event wiring.
    /// </summary>
    /// <param name="dataDir">
    /// UTF-8 directory for the BOOK DATABASE (redirects the SQLite file location only —
    /// config/img/settings/log directories stay at the ApplEnv defaults under
    /// ~/Library/Application Support/audiamus/MacBookLibConnect). NULL = core default.
    /// Documented deviation/limit: dataDir does NOT relocate the other directories.
    /// </param>
    /// <param name="logLevel">
    /// Logging level (core semantics: 0..4+, higher = more; negative = logging disabled).
    /// </param>
    /// <returns>MblcStatus. Idempotent: a second call is a no-op returning MBLC_OK
    /// (first call wins — documented).</returns>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_init")]
    internal static int mblc_init (byte* dataDir, int logLevel) {
      lock (MblcState.Sync) {
        if (MblcState.Initialized)
          return (int)MblcStatus.MBLC_OK;

        try {
          MblcMarshal.ClearError ();
          Logging.Level = logLevel;

          string dbDir = MblcMarshal.StrFromUtf8 (dataDir); // borrowed; null = core default
          MblcState.DbDir = dbDir; // retained for mblc_state_rescan (same DB the client uses)

          MblcState.Settings = SettingsManager.GetUserSettings<MblcUserSettings> ();

          // DB schema startup — mirrors the original app-startup call; local + fast (a no-op
          // when the schema already exists). RunSync: the C contract is synchronous.
          bool dbReady = MblcMarshal.RunSync (() => BookDatabase.StartupAsync (dbDir));
          if (!dbReady)
            throw new MblcCoreException (
              MblcStatus.MBLC_ERR_IO, "database startup failed (cannot connect)");

          // Construct on a pool thread so BookLibrary captures a NULL SynchronizationContext
          // (Q7: the repository's per-file locks serialize DB writes; a C host has no UI
          // context anyway — this just makes the guarantee structural).
          MblcState.Client = Task.Run (() => new AudibleClient (
            MblcState.Settings.ConfigSettings,
            MblcState.Settings.DownloadSettings,
            dbDir)).GetAwaiter ().GetResult ();

          Logging.LineSink += MblcState.OnLogLine;
          MblcState.Initialized = true;
          return (int)MblcStatus.MBLC_OK;
        } catch (Exception exc) {
          MblcMarshal.SetError ($"init failed: {exc.Message}");
          return (int)MblcMarshal.ClassifyError (exc);
        }
      }
    }

    /// <summary>
    /// Core version string (e.g. "MacBookLibConnect.Core 0.14.1"). Core-allocated UTF-8 —
    /// release with mblc_string_free. For smoke tests (plan Task 13).
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_version")]
    internal static byte* mblc_version () =>
      MblcMarshal.StrToUtf8 ($"{ApplEnv.ApplName}.Core {ApplEnv.AssemblyVersion}");

    #endregion init

    #region settings

    /// <summary>
    /// Gets an int-valued setting (see MblcSettingsKey for the int-key list). Uninitialized or
    /// wrong-kind key = MBLC_ERR_INVALID_ARG / MBLC_ERR_NOT_INITIALIZED.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_settings_get_int")]
    internal static int mblc_settings_get_int (MblcSettingsKey key, int* outValue) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      if (outValue is null)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      if (!MblcSettingsMap.TryGetInt (MblcState.Settings, key, out int value))
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      *outValue = value;
      return (int)MblcStatus.MBLC_OK;
    }

    /// <summary>
    /// Sets an int-valued setting and persists it (auto-save via the ChangedSettings wiring,
    /// mirroring the original UI's OnChange-after-edit flow). Invalid value / wrong-kind key
    /// = MBLC_ERR_INVALID_ARG (settings unchanged).
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_settings_set_int")]
    internal static int mblc_settings_set_int (MblcSettingsKey key, int value) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      try {
        if (!MblcSettingsMap.TrySetInt (MblcState.Settings, key, value)) {
          MblcMarshal.SetError ($"setting {key} rejected value {value} (wrong kind or out of range)");
          return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
        }
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"settings_set_int failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>
    /// Gets a string-valued setting (DOWNLOAD_DIR / EXPORT_DIR). MBLC_OK with *outValue = NULL
    /// means "not set". Core-allocated UTF-8 — release with mblc_string_free.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_settings_get_string")]
    internal static int mblc_settings_get_string (MblcSettingsKey key, byte** outValue) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      if (outValue is null)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      if (!MblcSettingsMap.TryGetString (MblcState.Settings, key, out string value))
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      *outValue = MblcMarshal.StrToUtf8 (value); // NULL when unset
      return (int)MblcStatus.MBLC_OK;
    }

    /// <summary>
    /// Sets a string-valued setting and persists it. NULL value = unset. The pointer is
    /// borrowed for the call duration only.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_settings_set_string")]
    internal static int mblc_settings_set_string (MblcSettingsKey key, byte* value) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      try {
        string text = MblcMarshal.StrFromUtf8 (value); // borrowed; null = unset
        if (!MblcSettingsMap.TrySetString (MblcState.Settings, key, text)) {
          MblcMarshal.SetError ($"setting {key} is not string-valued");
          return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
        }
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"settings_set_string failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>
    /// Explicit settings save (the auto-save wiring usually makes this unnecessary — exposed
    /// per the Section 2.3 contract). MBLC_ERR_IO on write failure.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_settings_save")]
    internal static int mblc_settings_save () {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      try {
        bool saved = MblcState.Settings.Save ();
        if (!saved) {
          MblcMarshal.SetError ("settings save failed (IO)");
          return (int)MblcStatus.MBLC_ERR_IO;
        }
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"settings_save failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    #endregion settings

    #region login + profiles

    /// <summary>
    /// Starts the login flow: returns the authorization URL the caller must open in a browser
    /// (the original NewProfileForm flow). MUST precede mblc_login_complete (the PKCE state
    /// lives in the client's login session). Returns core-allocated UTF-8 (mblc_string_free)
    /// or NULL on failure (details via mblc_last_error).
    /// </summary>
    /// <param name="region">ERegion ordinal (0 = de, 1 = us, 2 = uk, ...).</param>
    /// <param name="withPreAmazonUsername">
    /// int bool — only valid for de/uk/us (the core throws otherwise — mapped to
    /// MBLC_ERR_INVALID_ARG via mblc_last_error).
    /// </param>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_login_begin")]
    internal static byte* mblc_login_begin (int region, int withPreAmazonUsername) {
      if (!MblcState.EnsureInit ()) {
        MblcMarshal.SetError ("not initialized — call mblc_init first");
        return null;
      }
      MblcMarshal.ClearError ();
      if (!Enum.IsDefined (typeof (ERegion), region)) {
        MblcMarshal.SetError ($"invalid region {region}");
        return null;
      }
      try {
        Uri uri = MblcState.Client.ConfigBuildNewLoginUri (
          (ERegion)region, withPreAmazonUsername != 0);
        return MblcMarshal.StrToUtf8 (uri.ToString ());
      } catch (Exception exc) {
        MblcMarshal.SetError ($"login_begin failed: {exc.Message}");
        return null;
      }
    }

    /// <summary>
    /// Completes the login flow with the URL the browser landed on (the pasted/redirect URL —
    /// the original NewProfileForm flow). BLOCKING (live HTTP device registration; up to
    /// MblcMarshal.SyncTimeoutMs) — call from a background queue.
    /// </summary>
    /// <returns>
    /// MBLC_OK on success (includes the core's deregistrationFailed outcome — a previous
    /// device profile existed; the original UI treats it as informational success, see
    /// MblcMarshal.MapAuthorizeResult); MBLC_ERR_INVALID_ARG (unparseable URL / login_begin
    /// not called first), MBLC_ERR_AUTH (authorization/registration failed), or a timeout /
    /// operation error. Details via mblc_last_error.
    /// </returns>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_login_complete")]
    internal static int mblc_login_complete (byte* pastedUrl) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();

      string urlText = MblcMarshal.StrFromUtf8 (pastedUrl); // borrowed
      if (string.IsNullOrWhiteSpace (urlText) ||
          !Uri.TryCreate (urlText, UriKind.Absolute, out Uri uri)) {
        MblcMarshal.SetError ("invalid pasted URL (must be an absolute URI)");
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      }

      try {
        // The ported ConfigParseExternalLoginResponseAsync does not use its Callbacks
        // argument (the deregister-confirm call site is a faithful TODO stub from the
        // original); the original NewProfileForm passed UI callbacks — none apply here.
        RegisterResult result = MblcMarshal.RunSync (() =>
          MblcState.Client.ConfigParseExternalLoginResponseAsync (uri, new Callbacks ()));

        if (result is null) {
          MblcMarshal.SetError ("login complete returned no result");
          return (int)MblcStatus.MBLC_ERR_AUTH;
        }

        MblcStatus status = MblcMarshal.MapAuthorizeResult (result.Result);
        if (status != MblcStatus.MBLC_OK)
          MblcMarshal.SetError ($"login failed: {result.Result}");
        return (int)status;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"login_complete failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>
    /// Lists the registered profiles (the original ManageProfilesForm list). BLOCKING (reads
    /// the local Configuration.json). The raw AccountId is NOT exposed (the original UI
    /// masked it); selection works on (id, region).
    /// </summary>
    /// <param name="outList">
    /// Receives a core-allocated descriptor array — release the WHOLE thing with
    /// mblc_profile_list_free (the list struct itself is caller memory and is not freed).
    /// </param>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_profiles_list")]
    internal static int mblc_profiles_list (MblcProfileList* outList) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      if (outList is null)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;

      try {
        IEnumerable<IProfileKeyEx> profiles =
          MblcMarshal.RunSync (() => MblcState.Client.GetProfilesAsync ());
        if (profiles is null) {
          // A null profile list means the config could not be read. Distinguish a FRESH INSTALL
          // (no Configuration.json yet — not a failure: report an empty list so the UI shows its
          // "no profiles" state with no error banner) from a config that IS present but
          // unreadable (a genuine failure). ReadJsonFileAsync returns null for both, so the only
          // reliable signal is whether the file exists on disk.
          if (!Configuration.ConfigFileExists) {
            *outList = new MblcProfileList { count = 0, items = null };
            return (int)MblcStatus.MBLC_OK;
          }
          MblcMarshal.SetError ("could not read registered profiles");
          return (int)MblcStatus.MBLC_ERR_OPERATION;
        }

        List<IProfileKeyEx> list = profiles.ToList ();
        MblcState.ProfileState current;
        lock (MblcState.Sync)
          current = MblcState.CurrentProfile;

        MblcProfileDesc* items = list.Count == 0
          ? null
          : (MblcProfileDesc*)NativeMemory.Alloc (
              (nuint)list.Count * (nuint)sizeof (MblcProfileDesc));

        for (int i = 0; i < list.Count; i++) {
          IProfileKeyEx p = list[i];
          items[i] = new MblcProfileDesc {
            id = p.Id,
            region = (int)p.Region,
            accountName = MblcMarshal.StrToUtf8 (p.AccountName),
            deviceName = MblcMarshal.StrToUtf8 (p.DeviceName),
            current = current is not null &&
              current.ConfigId == p.Id && current.Region == (int)p.Region ? 1 : 0,
          };
        }

        *outList = new MblcProfileList { count = list.Count, items = items };
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"profiles_list failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>
    /// Releases a mblc_profiles_list result (each string + the array). The list struct itself
    /// (caller memory) is zeroed defensively so a double free is a no-op.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_profile_list_free")]
    internal static void mblc_profile_list_free (MblcProfileList* list) {
      if (list is null)
        return;
      MblcProfileDesc* items = list->items;
      if (items is not null) {
        for (int i = 0; i < list->count; i++) {
          MblcMarshal.FreeUtf8 (items[i].accountName);
          MblcMarshal.FreeUtf8 (items[i].deviceName);
        }
        NativeMemory.Free (items); // void* parameter; the typed pointer converts implicitly
      }
      list->count = 0;
      list->items = null;
    }

    /// <summary>
    /// Selects a profile (the original ManageProfilesForm btnOK flow: ChangeProfileAsync +
    /// persist the selection to DownloadSettings.Profile). BLOCKING (local config read +
    /// possible token refresh). Each successful select allocates a NEW handle; the previous
    /// handle becomes stale (MBLC_ERR_NOT_FOUND — re-select).
    /// </summary>
    /// <param name="configId">Profile Id from mblc_profiles_list.</param>
    /// <param name="region">ERegion ordinal from mblc_profiles_list.</param>
    /// <param name="outHandle">Receives the positive profile handle (for the library/convert
    /// exports). On MBLC_OK + a non-OK last_error note, the selection succeeded but
    /// persisting it failed.</param>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_profile_select")]
    internal static int mblc_profile_select (int configId, int region, int* outHandle) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      if (outHandle is null || configId < 0)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      if (!Enum.IsDefined (typeof (ERegion), region)) {
        MblcMarshal.SetError ($"invalid region {region}");
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      }

      try {
        IEnumerable<IProfileKeyEx> profiles =
          MblcMarshal.RunSync (() => MblcState.Client.GetProfilesAsync ());
        if (profiles is null) {
          MblcMarshal.SetError ("could not read registered profiles");
          return (int)MblcStatus.MBLC_ERR_OPERATION;
        }

        IProfileKeyEx match = profiles.FirstOrDefault (p =>
          p.Id == (uint)configId && p.Region == (ERegion)region);
        if (match is null) {
          MblcMarshal.SetError ($"profile {configId}/{region} not found");
          return (int)MblcStatus.MBLC_ERR_NOT_FOUND;
        }

        // aliasChanged = false — account-alias management is not part of the Task 11 surface
        // (documented deviation; the original ManageProfilesForm passed its dialog's flag).
        bool? changed = MblcMarshal.RunSync (() => MblcState.Client.ChangeProfileAsync (
          new ProfileKey ((uint)configId, (ERegion)region, match.AccountId), false));

        if (changed is null) {
          MblcMarshal.SetError ("profile select failed (config unreadable or profile vanished)");
          return (int)MblcStatus.MBLC_ERR_OPERATION;
        }

        if (changed == true) {
          // Persist the selection like the original MainForm (DownloadSettings.Profile + save).
          IProfileAliasKey aliasKey = MblcState.Client.ProfileAliasKey;
          if (aliasKey is not null) {
            MblcState.Settings.DownloadSettings.Profile = new ProfileAliasKey (aliasKey);
            if (!MblcState.Settings.Save ())
              MblcMarshal.SetError ("profile selected, but persisting the selection failed");
          }
        }

        if (MblcState.Client.Api is null) {
          // Defensive: a successful select always leaves a live Api (Profile set -> lazy
          // construct). Null here means core state went away mid-call.
          MblcMarshal.SetError ("profile selected but the API client is unavailable");
          return (int)MblcStatus.MBLC_ERR_INTERNAL;
        }

        lock (MblcState.Sync) {
          MblcState.CurrentProfile = new MblcState.ProfileState {
            Handle = MblcState.NextProfileHandle++,
            ConfigId = (uint)configId,
            Region = region,
            AccountId = match.AccountId,
          };
          *outHandle = MblcState.CurrentProfile.Handle;
        }
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        // NOTE: a token-refresh failure after setProfile leaves the profile current in the
        // core but this call reports an error — retry the select (documented).
        MblcMarshal.SetError ($"profile_select failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>
    /// Removes a registered profile by (configId, region) — identity by VALUE, not handle, so
    /// any profile can be removed (the original ManageProfilesForm removed list entries).
    /// BLOCKING (local config + DB). On success the core clears the current profile (faithful
    /// original behavior: RemoveProfileAsync always calls setProfile(null)) — the facade
    /// invalidates the current handle and clears the persisted selection (MainForm flow).
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_profile_remove")]
    internal static int mblc_profile_remove (int configId, int region) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      if (configId < 0)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      if (!Enum.IsDefined (typeof (ERegion), region)) {
        MblcMarshal.SetError ($"invalid region {region}");
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      }

      try {
        IEnumerable<IProfileKeyEx> profiles =
          MblcMarshal.RunSync (() => MblcState.Client.GetProfilesAsync ());
        IProfileKeyEx match = profiles?.FirstOrDefault (p =>
          p.Id == (uint)configId && p.Region == (ERegion)region);
        if (match is null) {
          MblcMarshal.SetError ($"profile {configId}/{region} not found");
          return (int)MblcStatus.MBLC_ERR_NOT_FOUND;
        }

        EAuthorizeResult result = MblcMarshal.RunSync (() => MblcState.Client.RemoveProfileAsync (
          new ProfileKey ((uint)configId, (ERegion)region, match.AccountId)));

        // Mirror the core's own success condition (`result >= succ` — RemoveProfileAsync
        // applies the removal for succ and the two higher enum values).
        if (result >= EAuthorizeResult.succ) {
          lock (MblcState.Sync) {
            MblcState.CurrentProfile = null; // handle stale — the core cleared Profile/Api
            if (MblcState.Settings.DownloadSettings.Profile is not null) {
              MblcState.Settings.DownloadSettings.Profile = null;
              if (!MblcState.Settings.Save ())
                MblcMarshal.SetError ("profile removed, but clearing the persisted selection failed");
            }
          }
          return (int)MblcStatus.MBLC_OK;
        }

        MblcMarshal.SetError ($"profile remove failed: {result}");
        return (int)MblcStatus.MBLC_ERR_AUTH;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"profile_remove failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    #endregion login + profiles

    #region library

    /// <summary>
    /// Starts a background library sync (the original BookLibForm resync flow:
    /// GetLibraryAsync(resync) then DownloadCoverImagesAsync). Returns a POSITIVE op handle,
    /// or a negative MblcStatus error code. Completion arrives as an OPERATION_COMPLETED
    /// event; poll with mblc_op_status. Cancellation is BEST-EFFORT: the core's
    /// GetLibraryAsync has no cancellation seam, so mblc_convert_cancel lets the sync run to
    /// completion (documented).
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_library_sync")]
    internal static int mblc_library_sync (int profileHandle, int resync) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();

      (MblcState.ProfileState profile, IAudibleApi api) = MblcState.ResolveProfile (profileHandle);
      if (api is null)
        return NoProfileError ();

      CancellationTokenSource cts = new ();
      MblcState.OpHandleHolder holder = new ();
      // Work body in MblcOps (safe class — `await` is preview-gated inside unsafe contexts).
      return MblcState.StartOp ("library_sync", profile.Handle, cts, holder,
        () => MblcOps.LibrarySyncWorkAsync (api, resync != 0));
    }

    /// <summary>
    /// Number of books in the selected profile's library (synchronous — reads the already
    /// synced BookLibrary). Invalid/stale handle = MBLC_ERR_NOT_FOUND (re-select).
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_books_count")]
    internal static int mblc_books_count (int profileHandle, int* outCount) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      if (outCount is null)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;

      (MblcState.ProfileState profile, IAudibleApi api) = MblcState.ResolveProfile (profileHandle);
      if (api is null)
        return NoProfileError ();

      try {
        *outCount = api.GetBooks ().Count ();
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"books_count failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>
    /// Book descriptor at `index` (the order of BookLibrary.GetBooks — the same order the
    /// original grid listed after sorting was applied by the UI; the facade does not sort).
    /// The STRUCT is caller memory; its string fields are core-allocated — free EACH with
    /// mblc_string_free. Out-of-range index = MBLC_ERR_NOT_FOUND.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_book_at")]
    internal static int mblc_book_at (int profileHandle, int index, MblcBookDesc* outBook) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      if (outBook is null)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;

      (MblcState.ProfileState profile, IAudibleApi api) = MblcState.ResolveProfile (profileHandle);
      if (api is null)
        return NoProfileError ();

      try {
        List<Book> books = api.GetBooks ().ToList ();
        if (index < 0 || index >= books.Count) {
          MblcMarshal.SetError ($"book index {index} out of range (0..{books.Count - 1})");
          return (int)MblcStatus.MBLC_ERR_NOT_FOUND;
        }
        *outBook = BookDescFromBook (books[index]);
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"book_at failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>
    /// The parts (components) of a multipart book at `bookIndex` — core-allocated array;
    /// release the WHOLE thing with mblc_book_list_free. Non-multipart books yield count = 0.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_book_components")]
    internal static int mblc_book_components (int profileHandle, int bookIndex, MblcBookList* outList) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      if (outList is null)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;

      (MblcState.ProfileState profile, IAudibleApi api) = MblcState.ResolveProfile (profileHandle);
      if (api is null)
        return NoProfileError ();

      try {
        List<Book> books = api.GetBooks ().ToList ();
        if (bookIndex < 0 || bookIndex >= books.Count) {
          MblcMarshal.SetError ($"book index {bookIndex} out of range (0..{books.Count - 1})");
          return (int)MblcStatus.MBLC_ERR_NOT_FOUND;
        }

        Book book = books[bookIndex];
        List<Component> components = book.Components?.ToList () ?? new List<Component> ();

        MblcBookDesc* items = components.Count == 0
          ? null
          : (MblcBookDesc*)NativeMemory.Alloc (
              (nuint)components.Count * (nuint)sizeof (MblcBookDesc));

        for (int i = 0; i < components.Count; i++)
          items[i] = BookDescFromComponent (components[i], book);

        *outList = new MblcBookList { count = components.Count, items = items };
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"book_components failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>Releases a mblc_book_components result (each string + the array); zeroes the
    /// caller's list struct defensively (double free = no-op).</summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_book_list_free")]
    internal static void mblc_book_list_free (MblcBookList* list) {
      if (list is null)
        return;
      MblcBookDesc* items = list->items;
      if (items is not null) {
        for (int i = 0; i < list->count; i++) {
          MblcMarshal.FreeUtf8 (items[i].asin);
          MblcMarshal.FreeUtf8 (items[i].title);
          MblcMarshal.FreeUtf8 (items[i].author);
          MblcMarshal.FreeUtf8 (items[i].narrator);
        }
        NativeMemory.Free (items); // void* parameter; the typed pointer converts implicitly
      }
      list->count = 0;
      list->items = null;
    }

    /// <summary>
    /// Library-state maintenance (mblc.h doc): re-derives every conversion's download state
    /// from the files present on disk and demotes conversions whose claimed files are gone
    /// (MblcStateRescan). Returns the number of conversions reset via outResets. Synchronous —
    /// one pass over the conversions table + File.Exists checks (fast; no op handle). Needs a
    /// valid profile handle like the other library exports (the DB is global, but this keeps
    /// init/handle validation consistent and the UI only offers the action with a selection).
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_state_rescan")]
    internal static int mblc_state_rescan (int profileHandle, int* outResets) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      if (outResets is null)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;

      (_, IAudibleApi api) = MblcState.ResolveProfile (profileHandle);
      if (api is null)
        return NoProfileError ();

      try {
        *outResets = MblcStateRescan.Run (MblcState.DbDir);
        return (int)MblcStatus.MBLC_OK;
      } catch (Exception exc) {
        MblcMarshal.SetError ($"state_rescan failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    private static int NoProfileError () {
      MblcMarshal.SetError ("no valid profile selected — call mblc_profile_select first (stale handles require re-select)");
      return (int)MblcStatus.MBLC_ERR_NOT_FOUND;
    }

    private static MblcBookDesc BookDescFromBook (Book book) => new () {
      dbId = book.Id,
      conversionId = book.Conversion?.Id ?? -1,
      asin = MblcMarshal.StrToUtf8 (book.Asin),
      title = MblcMarshal.StrToUtf8 (book.Title),
      author = MblcMarshal.StrToUtf8 (book.MultiAuthors),
      narrator = MblcMarshal.StrToUtf8 (book.MultiNarrators),
      state = (int)(book.Conversion?.State ?? EConversionState.unknown),
      sizeBytes = book.FileSizeBytes ?? -1,
      runtimeSeconds = book.RunTimeLengthSeconds ?? -1,
      partNumber = 0,
      isComponent = 0,
      deleted = book.Deleted is bool d ? (d ? 1 : 0) : -1,
    };

    private static MblcBookDesc BookDescFromComponent (Component component, Book book) => new () {
      dbId = component.Id,
      conversionId = component.Conversion?.Id ?? -1,
      asin = MblcMarshal.StrToUtf8 (component.Asin),
      title = MblcMarshal.StrToUtf8 (component.Title),
      // A component's author/narrator come from its parent book (Component.Meta == Book).
      author = MblcMarshal.StrToUtf8 (book.MultiAuthors),
      narrator = MblcMarshal.StrToUtf8 (book.MultiNarrators),
      state = (int)(component.Conversion?.State ?? EConversionState.unknown),
      sizeBytes = component.FileSizeBytes ?? -1,
      runtimeSeconds = component.RunTimeLengthSeconds ?? -1,
      partNumber = component.PartNumber,
      isComponent = 1,
      deleted = book.Deleted is bool d ? (d ? 1 : 0) : -1,
    };

    #endregion library

    #region convert

    /// <summary>
    /// Starts a background download/decrypt/convert operation for the given ASINs (the
    /// original MainForm convert flow: DownloadDecryptJob + AaxExporter when ExportToAax is
    /// enabled). Returns a POSITIVE op handle, or a negative MblcStatus error code (unknown
    /// ASINs = MBLC_ERR_NOT_FOUND with the list in mblc_last_error).
    /// </summary>
    /// <param name="profileHandle">Handle from mblc_profile_select.</param>
    /// <param name="asins">Core-borrowed array of NUL-terminated UTF-8 ASIN strings
    /// (count = asinCount; never retained beyond the call).</param>
    /// <param name="quality">Reduced choices: 0 = Normal, 1 = High (mapped to full
    /// EDownloadQuality internally — the UI-level choice set, like the original combo box).
    /// </param>
    /// <param name="multiPart">int bool — multipart selection rule (getDownloadConversions)
    /// AND per-op AaxExporter multipart behavior.</param>
    /// <param name="keepEncrypted">int bool — keep the encrypted .aaxc after decryption.</param>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_convert_start")]
    internal static int mblc_convert_start (
      int profileHandle,
      byte** asins,
      int asinCount,
      int quality,
      int multiPart,
      int keepEncrypted
    ) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();

      if (asins is null || asinCount <= 0) {
        MblcMarshal.SetError ("asins array required (asinCount > 0)");
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      }
      if (quality is < 0 or > 1) {
        MblcMarshal.SetError ("quality must be 0 (Normal) or 1 (High)");
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
      }

      (MblcState.ProfileState profile, IAudibleApi api) = MblcState.ResolveProfile (profileHandle);
      if (api is null)
        return NoProfileError ();

      try {
        List<string> asinList = new (asinCount);
        for (int i = 0; i < asinCount; i++) {
          string asin = MblcMarshal.StrFromUtf8 (asins[i]); // borrowed
          if (string.IsNullOrWhiteSpace (asin)) {
            MblcMarshal.SetError ($"asins[{i}] is null or empty");
            return (int)MblcStatus.MBLC_ERR_INVALID_ARG;
          }
          asinList.Add (asin);
        }

        List<Book> books = api.GetBooks ().ToList ();
        (List<Conversion> conversions, List<string> missing) =
          MblcConvertSelect.Select (books, asinList, multiPart != 0);

        if (missing.Count > 0) {
          MblcMarshal.SetError ($"asins not found in library: {string.Join (", ", missing)}");
          return (int)MblcStatus.MBLC_ERR_NOT_FOUND;
        }
        if (conversions.Count == 0) {
          MblcMarshal.SetError ("no downloadable conversions for the given asins");
          return (int)MblcStatus.MBLC_ERR_NOT_FOUND;
        }

        EDownloadQuality fullQuality = ((EDownloadQualityReducedChoices)quality).ToFullChoices ();
        MblcConvertSettings opSettings = new (
          MblcState.Settings.DownloadSettings, fullQuality, multiPart != 0, keepEncrypted != 0);

        CancellationTokenSource cts = new ();
        MblcState.OpHandleHolder holder = new ();
        // Work body in MblcOps (safe class — `await` is preview-gated inside unsafe contexts).
        return MblcState.StartOp ("convert", profile.Handle, cts, holder,
          () => MblcOps.ConvertWorkAsync (holder, profile.Handle, api, opSettings, conversions, cts));
      } catch (Exception exc) {
        MblcMarshal.SetError ($"convert_start failed: {exc.Message}");
        return (int)MblcMarshal.ClassifyError (exc);
      }
    }

    /// <summary>
    /// Cancels a running operation (convert ops honour it via the job's cancellation token;
    /// library syncs are best-effort — see mblc_library_sync). Cancelling an already-terminal
    /// op is a no-op MBLC_OK; unknown handle = MBLC_ERR_NOT_FOUND.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_convert_cancel")]
    internal static int mblc_convert_cancel (int opHandle) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      return (int)MblcState.CancelOp (opHandle);
    }

    /// <summary>
    /// Polls an operation's status (MBLC_RUNNING while active; MBLC_OK / MBLC_ERR_CANCELLED /
    /// MBLC_ERR_* once terminal). Unknown/stale handle = MBLC_ERR_NOT_FOUND (completed handles
    /// are retained up to MblcState.CompletedRetention). The CALL's status is MBLC_OK when
    /// outStatus was written.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_op_status")]
    internal static int mblc_op_status (int opHandle, int* outStatus) {
      if (!MblcState.EnsureInit ())
        return (int)MblcStatus.MBLC_ERR_NOT_INITIALIZED;
      MblcMarshal.ClearError ();
      if (outStatus is null)
        return (int)MblcStatus.MBLC_ERR_INVALID_ARG;

      if (!MblcState.TryGetOpStatus (opHandle, out MblcStatus status)) {
        MblcMarshal.SetError ($"op handle {opHandle} not found (or retention expired)");
        return (int)MblcStatus.MBLC_ERR_NOT_FOUND;
      }
      *outStatus = (int)status;
      return (int)MblcStatus.MBLC_OK;
    }

    #endregion convert

    #region events + strings

    /// <summary>
    /// Registers (or, with callback = NULL, unregisters) the event callback. The callback is
    /// invoked SYNCHRONOUSLY on core worker threads, SERIALLY across threads; handlers must
    /// not block (enqueue/marshal to your own queue — the Swift side marshals to the main
    /// actor) and must free event.message with mblc_string_free. Re-registration replaces the
    /// previous callback; a callback unregistered mid-flight may still receive one more event.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_set_event_callback")]
    internal static void mblc_set_event_callback (
      delegate* unmanaged[Cdecl]<MblcEvent*, void*, void> callback,
      void* userData
    ) {
      lock (MblcState.EventLock) {
        MblcState.EventCallback = callback;
        MblcState.EventUserData = userData;
      }
    }

    /// <summary>
    /// Releases a core-allocated string (mblc_last_error / mblc_version / descriptor and event
    /// string fields). NULL-safe; never pass pointers you allocated, and never free() them
    /// (core-allocated memory is NOT libc malloc — see MblcTypes.cs header).
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_string_free")]
    internal static void mblc_string_free (byte* s) => MblcMarshal.FreeUtf8 (s);

    /// <summary>
    /// The last error detail (NULL when none). Core-allocated UTF-8 — release with
    /// mblc_string_free. Every failing export sets it; every entry point clears it first.
    /// </summary>
    [UnmanagedCallersOnly (CallConvs = [typeof (CallConvCdecl)], EntryPoint = "mblc_last_error")]
    internal static byte* mblc_last_error () {
      string error = MblcMarshal.GetError ();
      return error is null ? null : MblcMarshal.StrToUtf8 (error);
    }

    #endregion events + strings
  }
}