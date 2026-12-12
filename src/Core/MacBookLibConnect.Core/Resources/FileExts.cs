// New file (plan Task 2 / Section 5 Q6 default): replaces the WinForms-generated
// Connect.lib.core Properties/Resources.resx lookups (R.EncryptedFileExt /
// R.DecryptedFileExt / R.ExportedFileExt) with plain constants. Values verified
// against src/Connect.lib.core/Properties/Resources.resx in the original BookLibConnect
// repo on 2026-12-12: DecryptedFileExt=".m4b", EncryptedFileExt=".aaxc",
// ExportedFileExt=".aax". Deviation from the original mechanism: public const string
// instead of the resx-generated internal string properties (AOT/trim-friendly, no
// ResourceManager needed); call sites in the ConnectLib port use these constants.
namespace MacBookLibConnect.Resources {
  public static class FileExts {
    public const string EncryptedFileExt = ".aaxc";
    public const string DecryptedFileExt = ".m4b";
    public const string ExportedFileExt = ".aax";
  }
}