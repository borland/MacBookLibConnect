// Plan Task 12 — ExImage.FindImageFormat fidelity tests (checklist: "ExImage.FindImageFormat
// magic-byte sniffing on tiny generated fixtures"). The original (src/AuxLib.core/ExtensionsVarious.cs)
// used System.Drawing.Bitmap (unusable on macOS — package dropped in Task 3); the port sniffs
// magic bytes instead and returns the SAME five extensions (.jpg/.png/.gif/.bmp/.tif). These
// tiny header fixtures pin every sniffing branch of the ported implementation, including its
// documented quirks: "BM" is checked with only 2 bytes (truncated BMP headers still sniff),
// anything shorter than 4 bytes is null (after the BMP check), and GIF requires exactly
// "GIF87a"/"GIF89a" (GIF88a is NOT a real GIF version and must return null).
using System.Text;
using core.audiamus.aux.ex;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class ExImageTests {

  [Fact]
  public void FindImageFormat_SniffsAllFiveFormats () {
    // JPEG: FF D8 FF
    Assert.Equal (".jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x00 }.FindImageFormat ());
    // PNG: 89 50 4E 47 0D 0A 1A 0A
    Assert.Equal (".png", new byte [] {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.FindImageFormat ());
    // GIF: "GIF89a" / "GIF87a"
    Assert.Equal (".gif", Encoding.ASCII.GetBytes ("GIF89a").FindImageFormat ());
    Assert.Equal (".gif", Encoding.ASCII.GetBytes ("GIF87a").FindImageFormat ());
    // BMP: "BM" (2-byte magic, checked first so truncated headers still sniff)
    Assert.Equal (".bmp", new byte[] { (byte) 'B', (byte) 'M', 0x36, 0x00, 0x00, 0x00 }.FindImageFormat ());
    Assert.Equal (".bmp", new byte[] { (byte) 'B', (byte) 'M' }.FindImageFormat ());
    // TIFF: "II*\0" little-endian / "MM\0*" big-endian
    Assert.Equal (".tif", new byte [] {
        (byte) 'I', (byte) 'I', 0x2A, 0x00, 0x08, 0x00 }.FindImageFormat ());
    Assert.Equal (".tif", new byte [] {
        (byte) 'M', (byte) 'M', 0x00, 0x2A, 0x00, 0x00 }.FindImageFormat ());
  }

  [Fact]
  public void FindImageFormat_NullEmptyShortOrUnknown_ReturnsNull () {
    Assert.Null (((byte[]) null!).FindImageFormat ());
    Assert.Null (System.Array.Empty<byte> ().FindImageFormat ());
    // truncated JPEG (FF D8 only): 2 bytes — past the BMP check but below the 4-byte floor
    Assert.Null (new byte[] { 0xFF, 0xD8 }.FindImageFormat ());
    // unknown magic
    Assert.Null (new byte [] {
        0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A }.FindImageFormat ());
    // "GIF88a" — version digit 8 is not a real GIF release (7/9 only)
    Assert.Null (Encoding.ASCII.GetBytes ("GIF88a").FindImageFormat ());
    // truncated PNG (first 7 of the 8 magic bytes)
    Assert.Null (new byte [] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A }.FindImageFormat ());
  }
}