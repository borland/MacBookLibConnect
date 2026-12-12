// Ported from src/Audible.json.core/Voucher.cs — verbatim except:
// (1) `#nullable disable` added because the original predates nullable annotations
//     (the ported solution builds with Nullable=enable); (2) serialization of the
//     inherited Serialization<T> members now goes through the source-generated
//     AudibleJsonContext in Serialization.cs (plan Task 2, Native-AOT requirement)
//     with option semantics identical to the original.
#nullable disable
using System;

namespace core.audiamus.adb.json {

  public class Voucher : Serialization<Voucher> {
    public string key { get; set; }
    public string iv { get; set; }
    public Rule[] rules { get; set; }
  }

  public class Rule {
    public Parameter[] parameters { get; set; }
    public string name { get; set; }
  }

  public class Parameter {
    public DateTime expireDate { get; set; }
    public string type { get; set; }
  }

}