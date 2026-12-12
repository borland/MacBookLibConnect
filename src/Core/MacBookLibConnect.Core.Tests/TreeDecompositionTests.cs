#nullable disable
using System.IO;
using core.audiamus.aux;
using core.audiamus.aux.diagn;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

class DumpTarget {
  public string Name { get; set; }
  public override string ToString () => $"dump-target({Name})";
}

/// <summary>
/// Plan Task 7a: the TreeDecomposition reflection engine is stubbed (see the file
/// header of TreeDecomposition.cs — reflection over object-typed runtime types
/// cannot be made trim-safe without relocating IL2070/IL2075 warnings onto public
/// callers). Dump keeps its public API shape and writes a minimal trim-safe line
/// ("Name: ToString()") instead of the reflective tree walk. Zero production
/// callers relied on the reflective output (settings-dump logging only).
/// </summary>
public class TreeDecompositionTests {

  [Fact]
  public void Dump_Stub_WritesMinimalLine () {
    string dump = new DumpTarget { Name = "x" }.Dump ();

    Assert.Contains ("DumpTarget", dump);          // caption-or-TypeName
    Assert.Contains ("dump-target(x)", dump);      // value via ToString()
  }

  [Fact]
  public void Dump_Stub_Null_WritesNothing () {
    string dump = ((object) null).Dump ();
    Assert.Equal (string.Empty, dump);
  }

  [Fact]
  public void Dump_Stub_UsesCaption () {
    string dump = new DumpTarget ().Dump (caption: "cap");
    Assert.Contains ("cap", dump);
    Assert.DoesNotContain ("DumpTarget", dump);
  }

  [Fact]
  public void Dump_Stub_TextWriterOverload_Works () {
    using var sw = new StringWriter ();
    new DumpTarget { Name = "tw" }.Dump (sw, new Indent ());
    Assert.Contains ("dump-target(tw)", sw.ToString ());
  }

  [Fact]
  public void Dump_Stub_GenericOverload_WorksWithInternalPrimitiveTypes () {
    // NoPrimitiveTypes is internal; the test project has InternalsVisibleTo.
    string dump = new DumpTarget ().Dump<NoPrimitiveTypes> (EDumpFlags.none);
    Assert.Contains ("dump-target()", dump);
  }
}