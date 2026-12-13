// New file (2026-12-13, round-5 user request) — no original counterpart: the original WinForms
// app had the same stale-state behavior (Conversions.State is only written by the convert flow;
// deleting files on disk behind the app's back left the grid claiming downloads). The macOS port
// adds an explicit disk-state rescan (mblc_state_rescan) because manual file management is a
// normal part of the library workflow on a desktop OS.
//
// Demotion rules (see DemotedState):
// - A conversion whose state claims a decrypted file (local_unlocked, exported, converting,
//   converted, converted_unknown) or an in-flight decrypt (unlocking, unlocking_failed) but whose
//   decrypted file is GONE is demoted to local_locked (encrypted file present) or remote (no
//   local files at all).
// - local_locked with neither file demotes to remote.
// - A stuck transient `downloading` (app killed mid-download) re-derives from the files.
// - States that claim no local file (unknown, remote, download, license_granted, license_denied,
//   download_error) are left untouched — they are already honest.
// - Conversions with an empty DownloadFileName are skipped (files cannot be verified).
// - The exported (AAX) copy in the export directory is NOT checked: a converted book whose
//   decrypted file was deleted resets even if its exported copy remains — the convert flow
//   re-creates/overwrites the export, and the decrypted artifact is what DownloadDecryptJob
//   checks when deciding to re-download / re-decrypt.
//
// File checks mirror DownloadDecryptJob.getLicenseAndDownloadAsync: DownloadFileName +
// FileExts.EncryptedFileExt / .DecryptedFileExt, AsUncIfLong-guarded (identity on macOS).
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using core.audiamus.aux.ex;
using core.audiamus.booksdb;
using core.audiamus.booksdb.sqlite;
using MacBookLibConnect.Resources;

namespace MacBookLibConnect.Interop {

  /// <summary>
  /// Re-derives Conversions.State from the files present on disk; returns the number of
  /// conversions whose state changed. Called by the mblc_state_rescan facade export.
  /// </summary>
  internal static class MblcStateRescan {

    internal static int Run (string dbDir) {
      var db = new BookDatabase (dbDir);
      List<Conversion> changed = new ();

      foreach (Conversion conv in db.GetAllConversions ()) {
        EConversionState target = DemotedState (conv);
        if (target != conv.State) {
          conv.State = target;
          changed.Add (conv);
        }
      }

      if (changed.Count > 0)
        db.UpdateConversions (changed); // one transaction (the batched SaveChanges equivalent)

      return changed.Count;
    }

    /// <summary>
    /// Returns conv.State unchanged when the files on disk support it, else the highest state
    /// the files justify.
    /// </summary>
    private static EConversionState DemotedState (Conversion conv) {
      EConversionState s = conv.State;
      switch (s) {
        case EConversionState.downloading:
          // Stuck transient (app killed mid-download): re-derive from the files.
        case EConversionState.local_locked:
        case EConversionState.unlocking:
        case EConversionState.unlocking_failed:
        case EConversionState.local_unlocked:
        case EConversionState.exported:
        case EConversionState.converting:
        case EConversionState.converted:
        case EConversionState.converted_unknown:
          // States claiming local artifacts — verify them.
          break;
        default:
          // No local-file claim (unknown, remote, download, license_granted, license_denied,
          // download_error) — leave untouched.
          return s;
      }

      if (string.IsNullOrWhiteSpace (conv.DownloadFileName))
        return s; // cannot verify files — leave as-is

      bool hasLocked = File.Exists ((conv.DownloadFileName + FileExts.EncryptedFileExt).AsUncIfLong ());
      bool hasUnlocked = File.Exists ((conv.DownloadFileName + FileExts.DecryptedFileExt).AsUncIfLong ());

      bool claimsUnlocked =
        s is EConversionState.unlocking or EConversionState.unlocking_failed
          or EConversionState.local_unlocked or EConversionState.exported
          or EConversionState.converting or EConversionState.converted
          or EConversionState.converted_unknown;

      if (claimsUnlocked && !hasUnlocked)
        return hasLocked ? EConversionState.local_locked : EConversionState.remote;

      if (s == EConversionState.local_locked && !hasLocked && !hasUnlocked)
        return EConversionState.remote;

      if (s == EConversionState.downloading)
        return hasUnlocked ? EConversionState.local_unlocked
             : hasLocked ? EConversionState.local_locked
             : EConversionState.remote;

      return s; // files support the current state
    }
  }
}