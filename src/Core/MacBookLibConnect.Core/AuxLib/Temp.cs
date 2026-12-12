// Ported from src/AuxLib.core/Temp.cs — verbatim (plus "#nullable disable"; original BOM not carried over).
#nullable disable
using System;
using System.Threading;

namespace core.audiamus.aux {
  public static class Temp {
    public static string GetPseudoUniqueString () {
      long ticks = DateTime.UtcNow.Ticks;
      int thrdid = Thread.CurrentThread.ManagedThreadId;
      return $"{thrdid}_{ticks}";
    }
  }
}
