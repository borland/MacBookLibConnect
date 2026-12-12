// Reimplements src/CommonUtil.lib.core/FileEx.cs for macOS — the original FileEx.Copy drove
// WinFileIO (src/AuxWin32Lib.core/Win32FileIO.cs: kernel32 CreateFile/ReadFile/WriteFile P/Invoke);
// that dependency is deleted entirely (plan Sections 1.6/2.2) and replaced with managed FileStream
// plus the same 10 MB buffer. Preserved behavior: return values (true when the copy ran to EOF,
// false when cancelled); the cancel check at the top of every loop iteration (before the read);
// the 50 ms progress-report cadence (report only when elapsed-ms/50 advances); ThreadProgressPerMille
// saturating per-mille reporting (the remainder is emitted when the guard disposes — including on
// the cancel path and for empty files, exactly as before); the per-block IFileCopyCallout cadence
// (one call per full buffer with the global byte offset — the read loop keeps filling the buffer
// until it is full or EOF, mirroring WinFileIO.ReadBlocks); open semantics (source: OPEN_EXISTING +
// FILE_SHARE_READ -> FileMode.Open/FileAccess.Read/FileShare.Read; destination: CREATE_ALWAYS or
// CREATE_NEW + share 0 -> FileMode.Create or CreateNew/FileAccess.Write/FileShare.None). Deviation:
// WinFileIO wrapped open/read/write failures in IOException with "WinFileIO:*" messages; FileStream
// throws its own native exceptions (FileNotFoundException / UnauthorizedAccessException /
// IOException — same exception family, different messages). ("#nullable disable" keeps the
// original's nullable-oblivious signatures; original BOM not carried over.)
#nullable disable
using System;
using System.IO;

namespace core.audiamus.util {
  public interface IFileCopyCallout {
    void ProcessBuffer (byte[] buffer, int size, long globalOffset);
  }

  public static class FileEx {

    private const int BUFSIZ = 10 * 1000 * 1000; // 10 MB
    private const int IVL_MS = 50;


    public static bool Copy (string sourceFileName, string destFileName, bool overwrite,
        Action<ProgressMessage> report = null, Func<bool> cancel = null) =>
     Copy (sourceFileName, destFileName, overwrite, null, report, cancel);

    public static bool Copy (string sourceFileName, string destFileName, bool overwrite, IFileCopyCallout callout,
      Action<ProgressMessage> report = null, Func<bool> cancel = null
    ) {
      byte[] buf = new byte[BUFSIZ];

      DateTime dt0 = DateTime.Now;
      long ivlcnt = 0;

      long total = new System.IO.FileInfo (sourceFileName).Length;
      long count = 0;

      using (var threadProgress = new ThreadProgressPerMille (report)) {
        // (nested usings instead of the original's two explicit-type declarators in one using —
        // CS0819 forbids `var` with multiple declarators; disposal order is unchanged: wr, then rd)
        using (var rd = new FileStream (sourceFileName, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var wr = new FileStream (destFileName, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None)) {

          int read = 0;
          while (true) {

            if (cancel?.Invoke () ?? false)
              return false;

            // fill the buffer — mirrors WinFileIO.ReadBlocks (read until full or EOF)
            read = 0;
            while (read < BUFSIZ) {
              int got = rd.Read (buf, read, BUFSIZ - read);
              if (got <= 0)
                break;
              read += got;
            }
            if (read <= 0)
              break;

            callout?.ProcessBuffer (buf, read, count);

            wr.Write (buf, 0, read);

            count += read;
            DateTime dt = DateTime.Now;
            long tot_ms = (int)(dt - dt0).TotalMilliseconds;
            long q = tot_ms / IVL_MS;
            if (q <= ivlcnt)
              continue;

            ivlcnt = q;
            threadProgress.Report ((double)count / total);
          };
        }
      }
      return true;
    }
  }
}