#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using core.audiamus.aux;
using core.audiamus.aux.ex;
using core.audiamus.common;
using core.audiamus.connect;
using core.audiamus.connect.ex;
using core.audiamus.sysmgmt;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

// ---------------------------------------------------------------------------
// Plan Task 8 SMOKE tests (full fidelity suite is Task 12): prove the
// internal testing-only members are reachable from this assembly via the
// InternalsVisible.cs grant, the PKCE/registration-body logic behaves as the
// original, Profile.Refresh honors the widened ITokenBearer parameter, the
// config token is wired through HardwareId (ConfigTokenProvider), and the two
// Task 7a source-gen JSON paths keep their distinct option semantics:
//   - FILE path (ConnectFileJsonContext, registered): WhenWritingNull + string
//     enums — the Configuration.json shape;
//   - BLOB path (ConnectProfileBlobJsonContext, bare/default options): numeric
//     enums, nulls written, compact — byte-identical to the original
//     reflection-default output (the encrypt/decrypt blob).
// ---------------------------------------------------------------------------
public class LoginAuthorizeProfileTests {

  // --- Login.cs internals (original: "internal instead of private for testing only") ---

  [Fact]
  public void BuildDeviceSerial_Returns40RandomAlphanumericChars () {
    var serial = AudibleLogin.buildDeviceSerial ();
    Assert.Equal (40, serial.Length);
    Assert.Matches ("^[A-Za-z0-9]{40}$", serial);
    // random per call (throttling fix: 40 alphanumerics, not a GUID)
    Assert.NotEqual (serial, AudibleLogin.buildDeviceSerial ());
  }

  [Fact]
  public void BuildClientId_IsLowercaseHexOfSerialHashDeviceType () {
    const string serial = "SERIAL123";
    // independent computation: ASCII "serial#A2CZJZGLK2JJVM" -> lowercase hex
    string expected = Convert.ToHexString (
        Encoding.ASCII.GetBytes ($"{serial}#{AudibleLogin.DEVICE_TYPE}")).ToLower ();
    Assert.Equal (expected, AudibleLogin.buildClientId (serial));
  }

  [Fact]
  public void CreateCodeVerifier_IsUrlSafeBase64Of32RandomBytes () {
    var verifier = AudibleLogin.createCodeVerifier ();
    // 32 bytes -> 44-char base64 with one '=' padding, trimmed -> 43 chars, url-safe alphabet
    Assert.Equal (43, verifier.Length);
    Assert.Matches ("^[A-Za-z0-9_-]+$", verifier);
  }

  [Fact]
  public void CreateSHA256CodeChallenge_MatchesIndependentSha256Computation () {
    const string verifier = "test-verifier-value-123";
    byte[] hash = SHA256.HashData (Encoding.ASCII.GetBytes (verifier));
    string expected = hash.ToBase64StringTrimmed ().Replace ('+', '-').Replace ('/', '_');
    Assert.Equal (expected, AudibleLogin.createSHA256CodeChallenge (verifier));
  }

  [Fact]
  public void BuildAuthUri_UsRegion_ContainsPkceParamsAndDeviceClientId () {
    var login = new AudibleLogin ();
    Uri uri = login.BuildAuthUri (ERegion.us, false);
    Assert.StartsWith ("https://www.amazon.com/ap/signin?", uri.ToString ());
    var q = uri.Query;
    Assert.Contains ("openid.oa2.code_challenge_method=S256", q);
    Assert.Contains ("openid.oa2.code_challenge=" + Uri.EscapeDataString (login.CodeChallengeB64), q);
    Assert.Contains ("openid.oa2.client_id=device%3A" + login.ClientId, q);
    Assert.Contains ("marketPlaceId=AF2M0KC94RCEA", q); // us locale table
    Assert.Equal (login.CodeChallengeB64,
        AudibleLogin.createSHA256CodeChallenge (login.CodeVerifierB64));
  }

  [Fact]
  public void BuildAuthUri_PreAmazonUsername_RejectsNonDeUsUk () {
    var login = new AudibleLogin ();
    Assert.Throws<ArgumentException> (() => login.BuildAuthUri (ERegion.fr, true));
  }

  // Plan Task 12 — BuildAuthUri param set for de/uk (the us case above + the pre-Amazon
  // restriction are Task 8's; these fill the remaining checklist item "BuildAuthUri param set
  // for us/de/uk"). Param list + values verbatim from the original Login.cs:37-91 (diff-verified):
  // per-region base/return_to domains, assoc_handle, marketPlaceId from the locale table;
  // the PKCE params are region-independent. Query values are WebUtility.UrlEncode'd by
  // ToQueryString (uppercase %3A/%2F escapes — same encoder as the us test's device%3A).
  [Theory]
  [InlineData (ERegion.de, "de", "AN7V1F1VY261K", "amzn_audible_ios_de",
      "https%3A%2F%2Fwww.amazon.de%2Fap%2Fmaplanding")]
  [InlineData (ERegion.uk, "co.uk", "A2I9A3Q2GNFNGQ", "amzn_audible_ios_uk",
      "https%3A%2F%2Fwww.amazon.co.uk%2Fap%2Fmaplanding")]
  public void BuildAuthUri_DeUk_OriginalParamSetPerRegion (
      ERegion region, string domain, string marketPlaceId, string assocHandle, string returnToEncoded) {
    var login = new AudibleLogin ();
    Uri uri = login.BuildAuthUri (region, false);

    Assert.Equal (region, login.Region);
    Assert.False (login.WithPreAmazonUsername);
    Assert.StartsWith ($"https://www.amazon.{domain}/ap/signin?", uri.ToString ());

    string q = uri.Query;
    Assert.Contains ($"marketPlaceId={marketPlaceId}", q);
    Assert.Contains ($"openid.assoc_handle={assocHandle}", q);
    Assert.Contains ($"openid.return_to={returnToEncoded}", q);
    // region-independent PKCE/oauth params (same set as the us test)
    Assert.Contains ("openid.oa2.code_challenge_method=S256", q);
    Assert.Contains ("openid.oa2.code_challenge=" + Uri.EscapeDataString (login.CodeChallengeB64), q);
    Assert.Contains ("openid.oa2.client_id=device%3A" + login.ClientId, q);
    Assert.Equal (login.CodeChallengeB64,
        AudibleLogin.createSHA256CodeChallenge (login.CodeVerifierB64));
  }

  [Fact]
  public void BuildAuthUri_PreAmazonUsername_AcceptedForDeUkUs_AudibleDomainAndPrivatePoolPageId () {
    // the accepted side of the restriction (the fr rejection above is Task 8's): for de/uk/us
    // the original switches to the Audible domain, the lap_ assoc handle and the privatepool
    // pageId (original Login.cs:57-61)
    foreach (ERegion region in new [] { ERegion.de, ERegion.uk, ERegion.us }) {
      var login = new AudibleLogin ();
      Uri uri = login.BuildAuthUri (region, withPreAmazonUsername: true);
      ILocale locale = region.FromCountryCode ();

      Assert.Equal (region, login.Region);
      Assert.True (login.WithPreAmazonUsername);
      Assert.StartsWith ($"https://www.audible.{locale.Domain}/ap/signin?", uri.ToString ());

      string q = uri.Query;
      Assert.Contains ($"openid.return_to=https%3A%2F%2Fwww.audible.{locale.Domain}%2Fap%2Fmaplanding", q);
      Assert.Contains ($"openid.assoc_handle=amzn_audible_ios_lap_{region}", q);
      Assert.Contains ("pageId=amzn_audible_ios_privatepool", q);
      // marketPlaceId is region-independent of the pre-Amazon switch
      Assert.Contains ($"marketPlaceId={locale.MarketPlaceId}", q);
    }
  }

  // --- Authorize.cs ---

  [Fact]
  public void BuildRegisterBody_ValidJsonWithIphoneEmulationAndPkceFields () {
    var authorize = new Authorize (null, null);
    const string serial = "DEV0ICE5ER1AL";
    var profile = new Profile (
        ERegion.us,
        new Authorization { AuthorizationCode = "AUTHCODE123", CodeVerifier = "VERIFIER123" },
        serial,
        false);
    ILocale locale = ERegion.us.FromCountryCode ();

    string json = authorize.buildRegisterBody (profile, locale);

    Assert.True (json.ValidateJson ());
    // compacted (CompactJson strips whitespace outside strings)
    Assert.DoesNotContain ("\n", json);
    Assert.Contains ("\"device_serial\":\"" + serial + "\"", json);
    Assert.Contains ("\"device_type\":\"" + AudibleLogin.DEVICE_TYPE + "\"", json);
    Assert.Contains ("\"client_id\":\"" + AudibleLogin.buildClientId (serial) + "\"", json);
    Assert.Contains ("\"authorization_code\":\"AUTHCODE123\"", json);
    Assert.Contains ("\"code_verifier\":\"VERIFIER123\"", json);
    Assert.Contains ("\"code_algorithm\":\"SHA-256\"", json);
    Assert.Contains ("\"client_domain\":\"DeviceLegacy\"", json);
    // iPhone emulation + throttling-fix version constants
    Assert.Contains ("\"device_model\":\"iPhone\"", json);
    Assert.Contains ("\"os_version\":\"26.2\"", json);
    Assert.Contains ("\"app_version\":\"4.60\"", json);
    Assert.Contains ("\"software_version\":\"46000856\"", json);
    Assert.Contains ("\"app_name\":\"Audible\"", json);
    Assert.Contains ("\"domain\":\".amazon.com\"", json); // us -> com
    Assert.Contains ("\"requested_extensions\":[\"device_info\",\"customer_info\"]", json);
  }

  [Fact]
  public void ProfileRefresh_WidenedITokenBearer_UpdatesAccessTokenAndExpiration () {
    var token = new TokenBearer ("Atna|old", DateTime.UtcNow.AddHours (1));
    var profile = new Profile (
        ERegion.us, token, new List<KeyValuePair<string, string>> (), "S1");

    // call through the WIDENED interface (Task 7 deviation 2): IProfile.Refresh(ITokenBearer)
    IProfile profileAsInterface = profile;
    var fresh = new TokenBearer ("Atna|new", "Atnr|refresh", DateTime.UtcNow.AddDays (1));
    profileAsInterface.Refresh (fresh);

    Assert.Equal ("Atna|new", profile.Token.AccessToken);
    Assert.Equal (fresh.Expiration, profile.Token.Expiration);
    // Refresh only reads AccessToken/Expiration — RefreshToken stays untouched (original behavior)
    Assert.Null (profile.Token.RefreshToken);
  }

  [Fact]
  public void TokenBearerValidate_TokenStubsAndExpiration () {
    Assert.False (TokenBearer.Validate (null));
    Assert.False (TokenBearer.Validate (new TokenBearer ("wrong|stub", DateTime.UtcNow.AddHours (1))));
    Assert.False (TokenBearer.Validate (
        new TokenBearer ("Atna|x", "Atnr|y", DateTime.UtcNow.AddHours (-1)))); // expired
    Assert.True (TokenBearer.Validate (
        new TokenBearer ("Atna|x", DateTime.UtcNow.AddHours (1))));
  }

  [Fact]
  public void AuthorizationCreate_ParsesAuthorizationCodeFromCallbackUri () {
    var uri = new Uri ("https://www.amazon.com/ap/maplanding?openid.oa2.authorization_code=AUTH%2BCODE123&other=x");
    var auth = Authorization.Create (uri);
    Assert.NotNull (auth);
    Assert.Equal ("AUTH+CODE123", auth.AuthorizationCode);
    Assert.Null (Authorization.Create (new Uri ("https://www.amazon.com/ap/maplanding")));
  }

  // --- Configuration.json FILE path (ConnectFileJsonContext via the registry) ---

  [Fact]
  public void Profile_FilePathShape_OmitsNullsAndWritesRegionAsString () {
    var profile = new Profile (
        ERegion.uk,
        new TokenBearer ("Atna|x", DateTime.UtcNow.AddHours (1)),
        null,
        "S1");

    string json = profile.SerializeToJsonAny (); // JsonExtensions -> registry
    Assert.NotNull (json); // registered by the module initializer (ConnectJsonContext.RegisterAll)
    // indented + relaxed-escaping writer (JsonExtensions.serialize), string enum (file-path options)
    Assert.Contains ("\"Region\": \"uk\"", json);
    Assert.DoesNotContain ("\"Authorization\":null", json); // WhenWritingNull
    Assert.DoesNotContain ("\"Cookies\":null", json);

    var back = json.DeserializeJson<Profile> ();
    Assert.NotNull (back);
    Assert.Equal (ERegion.uk, back.Region);
    Assert.Equal ("S1", back.DeviceInfo.Serial);
  }

  [Fact]
  public void SerializableConfig_FilePath_RoundTripsAndEncryptedShapeOmitsProfiles () {
    var config = new Configuration.SerializableConfig {
      Profiles = new List<Profile> {
        new Profile (ERegion.de, new TokenBearer ("Atna|x", DateTime.UtcNow.AddHours (1)), null, "S1")
      }
    };
    string json = config.SerializeToJsonAny ();
    Assert.NotNull (json);
    var back = json.DeserializeJson<Configuration.SerializableConfig> ();
    Assert.NotNull (back);
    Assert.Single (back.Profiles);
    Assert.Equal (ERegion.de, back.Profiles[0].Region);

    // encrypted shape: Profiles=null -> omitted (WhenWritingNull), Secure carried
    var encrypted = new Configuration.SerializableConfig { Secure = "c2VjcmV0" };
    string encJson = encrypted.SerializeToJsonAny ();
    Assert.DoesNotContain ("Profiles", encJson);
    Assert.Contains ("\"Secure\": \"c2VjcmV0\"", encJson); // indented (original WriteIndented)
  }

  // --- Encrypt/decrypt BLOB path (ConnectProfileBlobJsonContext, default options) ---

  [Fact]
  public void ProfileBlobPath_DefaultOptions_NumericEnumsNullsWrittenCompact_RoundTrips () {
    var profiles = new List<Profile> {
      new Profile (ERegion.de, new TokenBearer ("Atna|x", DateTime.UtcNow.AddHours (1)), null, "S1")
    };

    string blob = JsonSerializer.Serialize (profiles, ConnectProfileBlobJsonContext.Default.ListProfile);
    // default-options semantics (the original's options-less calls): compact, numeric enum,
    // nulls written — byte-identical to reflection-default output (probe-verified Task 8)
    Assert.DoesNotContain ("\n", blob);
    Assert.Contains ("\"Region\":0", blob); // de = 0, NUMBER not string
    Assert.Contains ("\"Authorization\":null", blob);

    var back = JsonSerializer.Deserialize (blob, ConnectProfileBlobJsonContext.Default.ListProfile);
    Assert.NotNull (back);
    Assert.Single (back);
    Assert.Equal (ERegion.de, back[0].Region);
    Assert.Equal ("Atna|x", back[0].Token.AccessToken);
  }

  // --- Config token wiring (ConfigTokenProvider <- HardwareId, plan Q2/Task 4) ---

  [Fact]
  public void ConfigTokenProvider_NoTokenWhenEncryptionDisabledAndNotEnforced () {
    Assert.Null (ConfigTokenProvider.getConfigurationToken (
        new ConfigSettings { EncryptConfiguration = false }, enforce: false));
    // enforce=true overrides the setting (original behavior)
    Assert.NotNull (ConfigTokenProvider.getConfigurationToken (
        new ConfigSettings { EncryptConfiguration = false }, enforce: true));
  }

  [Fact]
  public void ConfigTokenProvider_TokenIsRot13UserPlusHardwareIds () {
    var result = ConfigTokenProvider.getConfigurationToken (
        new ConfigSettings { EncryptConfiguration = true }, enforce: false);
    Assert.NotNull (result);
    Assert.False (result.Weak); // IOPlatformUUID available on this machine (Task 4)
    Assert.StartsWith (ApplEnv.UserName.Rot13 (), result.Token);
    Assert.Contains (HardwareId.GetCpuId (), result.Token);
    Assert.Contains (HardwareId.GetMotherboardId (), result.Token);
  }
}