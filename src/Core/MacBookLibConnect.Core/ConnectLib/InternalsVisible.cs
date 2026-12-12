// Ported from src/Connect.lib.core/InternalsVisible.cs — the original granted internals to
// "audiamus.connect.test.core" and "audiamus.connect.app.console.core" (neither assembly exists
// in this repo); both grants are kept for fidelity. Added: MacBookLibConnect.Core.Tests, so the
// fidelity tests can reach `internal` members of the ConnectLib port — Task 8's Login/Authorize
// internals (buildDeviceSerial/buildClientId/createCodeVerifier/...) are the main consumers
// (Task 8 acceptance). Same pattern as BooksDatabase/InternalsVisible.cs (Task 6); the duplicate
// Tests grant there is harmless (InternalsVisibleToAttribute allows multiples).
// Plus original BOM not carried over.
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo ("audiamus.connect.test.core")]
[assembly: InternalsVisibleTo ("audiamus.connect.app.console.core")]
[assembly: InternalsVisibleTo ("MacBookLibConnect.Core.Tests")]
