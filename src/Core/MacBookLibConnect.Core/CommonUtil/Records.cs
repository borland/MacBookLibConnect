// Ported from src/CommonUtil.lib.core/Records.cs — deviations (plan Task 5, Q5 self-update dropped):
// only ProgressMessage is kept — it is the progress payload consumed by ThreadProgress.cs, FileEx.Copy
// and (later, Task 7/9/10) Connect.lib.core. The update-related types — IPackageInfo,
// UpdateInteractionMessage, PackageInfo, PackageInfoLocal — existed solely for OnlineUpdate.cs
// (dropped per Q5) and its settings/enums (Settings.cs, enums.cs, also dropped); grep-verified
// that nothing else in the ported set references them (the original's only other consumers were
// Connect.app.gui.core UserSettings.cs / MainForm.cs, which are not ported — SwiftUI replaces them).
// (Original BOM not carried over.)
using System;

namespace core.audiamus.util {

  public record ProgressMessage (
    int? ItemCount,
    int? IncItem,
    int? IncStepsPerCent,
    int? IncStepsPerMille
  );

}