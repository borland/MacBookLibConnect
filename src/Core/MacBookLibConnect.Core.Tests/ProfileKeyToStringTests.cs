// Plan Task 12 — Records.cs ProfileKey/ProfileKeyEx ToString fidelity, including the
// supervisor's KEEP decision on the upstream Checksum32 bug (2026-12-12, plan Task 12):
// the buggy output is asserted as ACTUAL behavior and documented as INTENTIONAL fidelity —
// do NOT "fix" the port to make this test print a checksum; the test would then be wrong.
using core.audiamus.aux.ex;
using core.audiamus.common;
using core.audiamus.connect;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class ProfileKeyToStringTests {

  // Independent CRC-32 anchor for the checksums these ToStrings embed: the ISO/IEC 3309
  // check value for the string "123456789" is 0xCBF43926 (reflected polynomial 0xEDB88320,
  // init/xorout 0xFFFFFFFF) — exactly the Crc32 configuration ported verbatim from
  // src/AuxLib.core/crc.cs (Checksum32(string) hashes the ASCII bytes via GetBytes()).
  [Fact]
  public void Checksum32_MatchesIso3309CheckValue () {
    Assert.Equal (0xCBF43926u, "123456789".Checksum32 ());
  }

  [Fact]
  public void ProfileKey_ToString_PrintsChecksummedAccountId () {
    var key = new ProfileKey (7, ERegion.uk, "ACC-1");

    // ProfileKey.ToString (original Records.cs:35 — ported verbatim): the AccountId hole
    // DOES invoke Checksum32(), so it prints the real checksum.
    Assert.Equal (
        $"ProfileKey Id=7, Region=uk, AccountId=#<{("ACC-1").Checksum32 ()}>",
        key.ToString ());
  }

  [Fact]
  public void ProfileKeyEx_ToString_AccountNameHolePrintsDelegateTypeName_UPSTREAMBUG_KEPT_FOR_FIDELITY () {
    // INTENTIONAL fidelity to an upstream bug (supervisor decision 2026-12-12, plan Task 12):
    // the ORIGINAL src/Connect.lib.core/Records.cs:40 writes
    //     $"{base.ToString()}, {nameof (AccountName)}=#<{AccountName.Checksum32}>, ..."
    // — AccountName.Checksum32 is referenced WITHOUT invocation parentheses. Under the C# 10+
    // method-group natural-type conversion the interpolation hole evaluates to a Func<uint>
    // delegate, so the field prints the delegate's type name ("System.Func`1[System.UInt32]")
    // instead of the checksum. The ported Core/ConnectLib/Records.cs:51 keeps this
    // byte-identically (its file header documents the bug, Task 7 note). Rationale for KEEPING
    // it (binding): the acceptance bar is fidelity to the original's observable behavior; this
    // is a debug-only ToString not on a critical path; fixing it would introduce an
    // unvalidatable deviation. The AccountId field (via base ProfileKey.ToString) and the
    // DeviceName field DO call Checksum32() correctly and must print real checksums.
    var key = new ProfileKeyEx (7, ERegion.uk, "Account One", "ACC-1", "Device X");
    string s = key.ToString ();

    // THE BUG, asserted as actual behavior: the AccountName hole prints the delegate type name
    Assert.Contains ("AccountName=#<System.Func`1[System.UInt32]>", s);
    // ... and NOT the checksum the fixed code would print
    Assert.DoesNotContain ("AccountName=#<" + "Account One".Checksum32 () + ">", s);

    // the rest of the record formats faithfully (base ProfileKey part + DeviceName checksum)
    Assert.StartsWith ($"ProfileKeyEx Id=7, Region=uk, AccountId=#<{("ACC-1").Checksum32 ()}>", s);
    Assert.EndsWith ($", DeviceName=#<{("Device X").Checksum32 ()}>", s);
  }
}