// Ported from src/AuxLib.core/ChainPunctuation.cs — verbatim (plus "#nullable disable"; original
// BOM not carried over). Ported despite the plan's drop hint ("likely drop ChainPunctuation ... if
// UI-only"): EnumUtil.ToDisplayString's TPunct generic constraint requires IChainPunctuation and
// EnumUtil.cs is listed unconditionally in Task 3; the file is pure/non-UI (interface + abstract
// class; no subclasses exist anywhere in the original solution).
#nullable disable
namespace core.audiamus.aux {
  public interface IChainPunctuation {
    string Prefix { get; }
    string Suffix { get; }
    string[] Infix { get; }
    //string[] Punctuation { get; }
  }

  public abstract class ChainPunctuation : IChainPunctuation {
    public abstract string Prefix { get; }
    public abstract string Suffix { get; }
    public abstract string[] Infix { get; }
    //public string[] Punctuation => new string[] { Prefix, Suffix, Infix };
  }
}
