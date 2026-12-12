// New file (plan Task 8, 2026-12-12) — no original counterpart AS A SEPARATE FILE: this is the
// original AudibleClient.getConfigurationToken logic (src/Connect.lib.core/AudibleClient.cs:
// 230-254) lifted out of AudibleClient — which is Task 10 (not yet ported) — so Task 8's
// Authorize/Configuration config-encryption path is complete and testable now.
//
// The token-provider seam is unchanged: Authorize takes a ConfigTokenDelegate (Delegates.cs,
// Task 7) as a constructor argument, exactly as the original did (AudibleClient.cs:59 passes
// its getConfigurationToken method group).
//
// DEVIATION / WIRING NOTE (for Task 10): the original getConfigurationToken captured the
// AudibleClient.ConfigSettings property; this standalone version takes the settings as an
// IConfigSettings parameter (ConfigSettings implements IConfigSettings). Task 10's AudibleClient
// should call this helper — e.g.
//   Authorize = new Authorize (enforce => ConfigTokenProvider.getConfigurationToken (ConfigSettings, enforce), authSettings);
// — rather than duplicating the logic; or keep its own private copy of the identical body.
//
// Hardware token (plan Q2 / Task 4): HardwareId.GetCpuId()/GetMotherboardId() are the macOS
// IOPlatformUUID-based replacements for the original's WMI CPU/board IDs (SystemMgmt port);
// MotherboardInfo.PNPDeviceID is the empty-string fallback (Task 4 deviation). Logic is
// otherwise byte-identical to the original, including the "weak token" semantics: empty
// hardware IDs mark the result Weak (and are omitted from the token string), and
// EncryptConfiguration=false without enforce yields no token (null result — Authorize then
// reads/writes the configuration unencrypted).
#nullable disable
using System.Text;
using core.audiamus.aux;
using core.audiamus.aux.ex;
using core.audiamus.sysmgmt;

namespace core.audiamus.connect {
  static class ConfigTokenProvider {

    // Original: private method AudibleClient.getConfigurationToken (AudibleClient.cs:230-254).
    internal static ConfigurationTokenResult getConfigurationToken (IConfigSettings configSettings, bool enforce = false) {
      if (!(configSettings?.EncryptConfiguration ?? false) && !enforce)
        return default;
      bool weak = false;
      var sb = new StringBuilder ();

      string uid = ApplEnv.UserName.Rot13 ();
      sb.Append (uid);

      string cid = HardwareId.GetCpuId ();
      if (cid.IsNullOrWhiteSpace ())
        weak = true;
      else
        sb.Append (cid);

      string mbId = HardwareId.GetMotherboardId ();
      if (mbId.IsNullOrWhiteSpace ())
        mbId = MotherboardInfo.PNPDeviceID;
      if (mbId.IsNullOrWhiteSpace ())
        weak = true;
      else
        sb.Append (mbId);

      return new (sb.ToString (), weak);
    }
  }
}