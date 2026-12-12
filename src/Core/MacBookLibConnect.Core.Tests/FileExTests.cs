using core.audiamus.util;

namespace MacBookLibConnect.Core.Tests;

/// <summary>
/// Plan Task 5 acceptance test: FileEx.Copy — reimplemented with managed FileStream
/// (WinFileIO kernel32 P/Invoke deleted) — must copy a temp file byte-exactly and
/// preserve the original's contract: true/false return values, the cancel check before
/// every block, the 50 ms progress-report cadence with ThreadProgressPerMille
/// saturating at exactly 1000, the per-full-buffer IFileCopyCallout cadence with
/// global offsets, and CREATE_ALWAYS/CREATE_NEW overwrite semantics.
/// </summary>
public class FileExTests : IDisposable
{
    // FileEx.BUFSIZ is 10 * 1000 * 1000 bytes (decimal megabytes).
    private const int BufSize = 10 * 1000 * 1000;

    private readonly string _dir =
        Path.Combine (Path.GetTempPath (), "mblc-fileex-" + Guid.NewGuid ().ToString ("N"));

    public void Dispose ()
    {
        try { Directory.Delete (_dir, true); } catch (Exception) { /* best effort */ }
    }

    private string MakeSource (byte[] content)
    {
        Directory.CreateDirectory (_dir);
        string path = Path.Combine (_dir, "source.bin");
        File.WriteAllBytes (path, content);
        return path;
    }

    private string MakeDest () => Path.Combine (_dir, "dest.bin");

    [Fact]
    public void Copy_PreservesBytes_AndReturnsTrue ()
    {
        byte[] content = new byte[12345];
        new Random (42).NextBytes (content);
        string src = MakeSource (content);
        string dst = MakeDest ();

        bool succ = FileEx.Copy (src, dst, true);

        Assert.True (succ);
        Assert.Equal (content, File.ReadAllBytes (dst));
    }

    [Fact]
    public void Copy_ReportsProgress_PerMilleSaturatingAt1000 ()
    {
        byte[] content = new byte[2 * 1024 * 1024]; // single block
        new Random (7).NextBytes (content);
        string src = MakeSource (content);

        var messages = new List<ProgressMessage>();
        bool succ = FileEx.Copy (src, MakeDest (), true, report: messages.Add);

        Assert.True (succ);
        // ThreadProgressPerMille contract: every message carries only IncStepsPerMille;
        // increments are positive and saturate at exactly 1000 (Dispose emits the remainder).
        Assert.NotEmpty (messages);
        Assert.All (messages, m =>
        {
            Assert.Null (m.ItemCount);
            Assert.Null (m.IncItem);
            Assert.Null (m.IncStepsPerCent);
            Assert.NotNull (m.IncStepsPerMille);
            Assert.InRange (m.IncStepsPerMille.Value, 1, 1000);
        });
        Assert.Equal (1000, messages.Sum (m => m.IncStepsPerMille!.Value));
    }

    [Fact]
    public void Copy_MultiBlock_CalloutPerFullBuffer_WithGlobalOffsets ()
    {
        byte[] content = new byte[23 * BufSize / 10]; // 23 MB -> blocks of 10M, 10M, 3M
        new Random (11).NextBytes (content);
        string src = MakeSource (content);

        var calls = new List<(int size, long offset, byte[] data)>();
        var messages = new List<ProgressMessage>();

        bool succ = FileEx.Copy (src, MakeDest (), true, new Callout (calls), report: messages.Add);

        Assert.True (succ);
        Assert.Equal (new (int, long)[] { (BufSize, 0), (BufSize, BufSize), (3 * BufSize / 10, 2 * BufSize) },
            calls.Select (c => (c.size, c.offset)).ToArray ());
        foreach (var (size, offset, data) in calls)
            Assert.Equal (content.AsSpan ((int)offset, size).ToArray (), data);
        Assert.Equal (1000, messages.Sum (m => m.IncStepsPerMille!.Value));
        Assert.Equal (content, File.ReadAllBytes (MakeDest ()));
    }

    [Fact]
    public void Copy_CancelBeforeFirstBlock_ReturnsFalse_LeavesDestEmpty ()
    {
        byte[] content = new byte[1024];
        string src = MakeSource (content);
        string dst = MakeDest ();

        // The original checks cancel at the top of every iteration, before the first read;
        // the destination has already been created/truncated (CREATE_ALWAYS semantics) —
        // the port must behave identically.
        bool succ = FileEx.Copy (src, dst, true, cancel: () => true);

        Assert.False (succ);
        Assert.True (File.Exists (dst));
        Assert.Equal (0, new FileInfo (dst).Length);
    }

    [Fact]
    public void Copy_OverwriteFalse_ExistingDestination_ThrowsIOException ()
    {
        byte[] content = new byte[10];
        string src = MakeSource (content);
        string dst = MakeDest ();
        File.WriteAllBytes (dst, new byte[3]); // existing destination

        // Original: WinFileIO.OpenForWriting (CREATE_NEW) threw IOException; the port's
        // FileMode.CreateNew throws IOException — same exception family (documented deviation:
        // different message text).
        Assert.Throws<IOException> (() => FileEx.Copy (src, dst, false));
    }

    private sealed class Callout : IFileCopyCallout
    {
        private readonly List<(int size, long offset, byte[] data)> _calls;

        public Callout (List<(int size, long offset, byte[] data)> calls) => _calls = calls;

        public void ProcessBuffer (byte[] buffer, int size, long globalOffset) =>
            _calls.Add ((size, globalOffset, buffer.AsSpan (0, size).ToArray ()));
    }
}