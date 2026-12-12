// Ported from src/Connect.lib.core/ConsoleExternalLoginCallback.cs — deviations (plan Task 8 /
// Q8): (1) "#nullable disable" added (Console.ReadLine returns null at EOF; the original
// project compiles nullable-oblivious); original BOM not carried over. (2) Otherwise verbatim.
// UNUSED in the port (as in the original repo — verified 2026-12-12: no callers outside this
// file; the WinForms GUI used NewProfileForm + ShellExecute, and the SwiftUI login will use its
// own paste-URL flow via the Task 11 C-ABI facade) — ported faithfully per Q8. Console-based
// paste-URL login: opens the auth URI in the shell browser, then reads URLs from stdin until
// one parses and contains the authorization code.
#nullable disable
using System;
using System.Diagnostics;
using core.audiamus.aux;

namespace core.audiamus.connect {
  public static class ConsoleExternalLogin {
    public static Uri Callback (Uri uri) {

      ShellExecute.Url (uri);

      Console.WriteLine ("Paste final URL from browser:");
      while (true) {
        string finalUrl = Console.ReadLine ();
        bool succ = Uri.TryCreate (finalUrl, UriKind.Absolute, out Uri finalUri);
        if (!succ) {
          Console.WriteLine ("Invalid URL. Try again:");
          continue;
        }
        Authorization auth = Authorization.Create (finalUri);
        if (auth is null) {
          Console.WriteLine ("URL does not contain authorization. Try again:");
          continue;
        }
        //TokenBearer token = TokenBearer.Create (finalUri);
        //if (token is null) {
        //  Console.WriteLine ("URL does not contain token. Try again:");
        //  continue;
        //}
        return finalUri;

      }
    }
  }
}