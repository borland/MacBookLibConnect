// Ported from src/Connect.lib.core/Profile.cs — deviations (plan Task 8):
// 1. "#nullable disable" added (the original project compiles nullable-oblivious; the ported
//    solution builds with Nullable=enable); original BOM not carried over.
// 2. WIDENED ITokenBearer (Task 7 deviation 2 — honored here, as Interfaces.cs instructs):
//    Profile.Refresh implements the interface's widened signature `public void Refresh
//    (ITokenBearer token)` instead of the original's concrete `TokenBearer` parameter (the
//    original IProfile declared `void Refresh (TokenBearer token)`,
//    src/Connect.lib.core/Interfaces.cs:23). Body unchanged — it only reads AccessToken/
//    Expiration, both on ITokenBearer. The sole caller (Authorize.cs refreshToken, the
//    original Authorize.cs:267) passes a concrete TokenBearer, which converts implicitly to
//    ITokenBearer; behavior identical.
// 3. Task 7a/8 AOT-safe JSON — the core must stay AOT-clean, so NO reflection-based
//    JsonSerializer anywhere; Profile.cs has TWO distinct JSON paths with DIFFERENT original
//    option sets (do not conflate them):
//    a. FILE path — Configuration.json via FileExtensions.ReadJsonFileAsync<SerializableConfig>
//       (:252) and config.WriteJsonFileAsync (:273). Code UNCHANGED: these route through
//       JsonExtensions -> the JsonSerialization Type->JsonTypeInfo registry (Task 7a). The
//       registry entries are the new ConnectFileJsonContext (ConnectJsonContext.cs), whose
//       options mirror the original AuxLib JsonExtensions.Options used by this path
//       (WriteIndented + comment/trailing-comma-tolerant reads + string enums +
//       DefaultIgnoreCondition=WhenWritingNull; the relaxed encoder is supplied per-call by
//       JsonExtensions.serialize). The Configuration.json file shape is preserved exactly:
//       null members omitted (encrypted writes carry only "Secure"; plaintext only
//       "Profiles"), ERegion written as a string.
//    b. ENCRYPT/DECRYPT BLOB path — the original `JsonSerializer.Serialize
//       (configuration.Profiles)` (:280) and `JsonSerializer.Deserialize<List<Profile>>
//       (json)` (:293) used DEFAULT options (no options argument). Replaced with the trim-safe
//       JsonTypeInfo overloads using the new ConnectProfileBlobJsonContext
//       (ConnectJsonContext.cs) — a bare context with NO [JsonSourceGenerationOptions], i.e.
//       default options. Probe-verified byte-identical to the original reflection-default
//       output (2026-12-12: compact, PascalCase property names, enums as NUMBERS, nulls
//       written, strict encoder). The blob is machine-internal (encrypt -> decrypt round-trip
//       on the same machine), so round-trip semantics are preserved exactly. The blob context
//       is NOT in the JsonSerialization registry — the registry serves only the generic
//       helpers; these two call sites use the JsonTypeInfo explicitly.
// 4. SerializableConfig: `private` nested class in the original -> `internal` here. Forced by
//    the source-gen JSON dispatch: a JsonSerializerContext's [JsonSerializable] attribute must
//    be able to NAME the type, and a private nested type is not nameable outside its declaring
//    type (CS0122 — probe-verified 2026-12-12). internal preserves assembly-scoped visibility;
//    no runtime or JSON-shape impact. (Consequently ConnectFileJsonContext is internal too —
//    a public context exposing internal types is CS0053, also probe-verified.)
// 5. Everything else verbatim: Authorization.Create / TokenBearer.Create + Validate (query-
//    string parsing, the +1h local-to-UTC expiration adjustment, the "Atna|"/"Atnr|" token
//    stubs), DeviceInfo/CustomerInfo, the Profile constructors and Update, Configuration's
//    AddOrReplace uniqueness-by-(AccountId, Region) logic, and ReadAsync/WriteAsync with the
//    optional SymmetricEncryptor encryption (token via ConfigTokenDelegate — the concrete
//    hardware-token implementation is ConfigTokenProvider.getConfigurationToken, ConfigToken.cs;
//    AudibleClient's own getConfigurationToken is Task 10).
// 6. Task 12 (2026-12-12): Configuration.encrypt/decrypt `private` -> `internal` — testing-only
//    visibility change following the original codebase's own "internal instead of private for
//    testing only" convention (plan Task 12 lists the Configuration encrypt/decrypt round-trip
//    via SymmetricEncryptor as a fidelity-test target; the methods are pure — no file I/O —
//    so they are testable without touching the real user config directory). No behavior change.
#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using core.audiamus.aux;
using core.audiamus.aux.ex;
using core.audiamus.common;
using core.audiamus.connect.ex;

namespace core.audiamus.connect {

  class Authorization : IAuthorization {
    public string AuthorizationCode { get; set; }
    public string CodeVerifier { get; set; }

    public static Authorization Create (Uri uri) {
      const string AUTH_KEY = "openid.oa2.authorization_code";

      if (!uri.IsAbsoluteUri)
        return null;

      var query = uri.Query;
      if (query is null)
        return null;

      NameValueCollection paras = HttpUtility.ParseQueryString (query);

      string auth = paras[AUTH_KEY];

      if (auth is null)
        return null;

      return new Authorization { AuthorizationCode = auth };
    }
  }

  class TokenBearer : ITokenBearer {

    public string RefreshToken { get; set; }
    public string AccessToken { get; set; }
    public DateTime Expiration { get; set; }

    public TokenBearer () { }
    public TokenBearer (string accToken, DateTime expiration) {
      AccessToken = accToken;
      Expiration = expiration;
    }

    public TokenBearer (string accToken, string refrToken, DateTime expiration) :
      this (accToken, expiration)
    {
      RefreshToken = refrToken;
    }

    public static TokenBearer Create (Uri uri) {
      const string TOKEN_KEY = "openid.oa2.access_token";
      const string EXPIR_KEY = "openid.pape.auth_time";


      if (!uri.IsAbsoluteUri) {
        return null;
      }

      var query = uri.Query;
      if (query is null)
        return null;

      NameValueCollection paras = HttpUtility.ParseQueryString (query);

      string token = paras[TOKEN_KEY];
      string expir = paras[EXPIR_KEY];

      if (token is null || expir is null)
        return null;

      DateTime.TryParse (expir, out DateTime expirTime);
      expirTime += TimeSpan.FromHours (1);
      expirTime = expirTime.ToUniversalTime ();

      var acctoken = new TokenBearer (token, expirTime);
      if (!Validate (acctoken))
        return null;

      return acctoken;

    }

    public static bool Validate (TokenBearer token) {
      const string ACC_TOKEN_STUB = "Atna|";
      const string REFR_TOKEN_STUB = "Atnr|";
      if (token is null)
        return false;

      if (token.AccessToken is null || !token.AccessToken.StartsWith (ACC_TOKEN_STUB))
        return false;

      if (token.RefreshToken is not null && !token.RefreshToken.StartsWith (REFR_TOKEN_STUB))
        return false;

      var utcnow = DateTime.UtcNow;
      return token.Expiration > utcnow;
    }

  }

  class DeviceInfo : IDeviceInfo {
    public string Type { get; set; }
    public string Name { get; set; }
    public string Serial { get; set; }
  }

  class CustomerInfo : ICustomerInfo {
    public string Name { get; set; }
    public string AccountId { get; set; }
  }

  class Profile : IProfile {
    public uint Id { get; set; }
    public bool PreAmazon { get; set; }
    public ERegion Region { get; set; }
    public Authorization Authorization { get; set; }
    public TokenBearer Token { get; set; }
    public DeviceInfo DeviceInfo { get; set; }
    public CustomerInfo CustomerInfo { get; set; }
    public IEnumerable<KeyValuePair<string, string>> Cookies { get; set; }

    public string PrivateKey { get; set; }
    public string AdpToken { get; set; }
    public string StoreAuthentCookie { get; set; }

    IAuthorization IProfile.Authorization => Authorization;
    ITokenBearer IProfile.Token => Token;
    IDeviceInfo IProfile.DeviceInfo => DeviceInfo;
    ICustomerInfo IProfile.CustomerInfo => CustomerInfo;

    public Profile () { }

    public Profile (ERegion region, TokenBearer token, IEnumerable<KeyValuePair<string, string>> cookies, string serial) {
      Region = region;
      Token = token;
      Cookies = cookies;
      DeviceInfo = new DeviceInfo {
        Serial = serial
      };
    }

    public Profile (ERegion region, Authorization authorization, string serial, bool preAmazonAccount) {
      Region = region;
      Authorization = authorization;
      DeviceInfo = new DeviceInfo {
        Serial = serial
      };
      PreAmazon = preAmazonAccount;
    }

    public void Update (
      TokenBearer token,
      IEnumerable<KeyValuePair<string, string>> cookies,
      DeviceInfo device,
      CustomerInfo customer,
      string privateKey,
      string adpToken,
      string storeAuthentCookie
    ) {
      Token = token;
      Cookies = cookies;
      DeviceInfo = device;
      CustomerInfo = customer;
      PrivateKey = privateKey;
      AdpToken = adpToken;
      StoreAuthentCookie = storeAuthentCookie;

      // TODO validate inputs
    }

    // Task 7 deviation (2) honored: widened ITokenBearer parameter (original: TokenBearer).
    public void Refresh (ITokenBearer token) {
      Token.AccessToken = token.AccessToken;
      Token.Expiration = token.Expiration;
    }
  }

  class Configuration {
    private static readonly string CONFIG_DIR = Path.Combine (ApplEnv.LocalApplDirectory, "config");

    /// <summary>
    /// True when Configuration.json exists on disk. The mblc facade uses this to tell a fresh
    /// install ("no profiles yet" -> mblc_profiles_list reports an EMPTY list, MBLC_OK) apart
    /// from a present-but-unreadable config (a genuine failure -> MBLC_ERR_OPERATION). File
    /// existence is the only reliable signal: FileExtensions.ReadJsonFileAsync returns null for
    /// BOTH a missing file and an unreadable/corrupt one, so the null profile list alone cannot
    /// distinguish them (first-run graceful-handling fix, 2026-12-13).
    /// </summary>
    internal static bool ConfigFileExists {
      get {
        string filename = nameof (Configuration) + ".json";
        return File.Exists (Path.Combine (CONFIG_DIR, filename));
      }
    }

    // Task 8 deviation (4): internal instead of the original's private — the source-gen
    // [JsonSerializable] attribute must be able to name this type (CS0122 otherwise).
    internal class SerializableConfig {
      public List<Profile> Profiles { get; set; }
      public string Secure { get; set; }
    }

    private List<Profile> _profiles;
    public IReadOnlyList<Profile> Profiles => _profiles;

    public bool Existed { get; private set; }
    public bool IsEncrypted { get; private set; }

    // macOS port safeguard (2026-12-14): the file holds an encrypted blob we could not decrypt
    // (wrong/weak token). Writing now would replace it with an EMPTY profile list — permanent
    // loss of every registered profile — so Authorize refuses to write in this state.
    public bool IsUnreadable => IsEncrypted && _profiles is null;

    public IProfile AddOrReplace (Profile profile) {
      if (_profiles is null)
        _profiles = new List<Profile> ();

      // uniqueness constraint is customer account id and region
      // this may create zombies unless old profile device is deregistered

      uint nextId = 0;
      if (_profiles.Any())
        nextId = _profiles.Select (p => p.Id).Max () + 1;
      profile.Id = nextId;

      var existing =
        Profiles.FirstOrDefault (d => d.Matches (profile));

      if (existing is null) {
        _profiles.Add (profile);
        return null;
      }


      int i = _profiles.IndexOf (existing);
      IProfile prevProfile = _profiles[i];
      _profiles[i] = profile;
      return prevProfile;

    }

    public IProfile Remove (IProfileKey key) {
      if (Profiles is null)
        return null;

      var existing =
        Profiles.FirstOrDefault (d => d.Matches (key));

      if (existing is null)
        return null;

      bool succ = _profiles.Remove (existing);

      return existing;
    }

    public Profile Get (IProfileKey key) =>
      Profiles?.FirstOrDefault (p => p.Matches (key));

    public IEnumerable<Profile> GetSorted () {
      // by customer and region
      return Profiles?.OrderBy (p => p.CustomerInfo.AccountId).ThenBy (p => p.Region).ToList ();
    }

    public async Task ReadAsync (string token) {
      // Task 8: file path — routes through JsonExtensions -> registry -> ConnectFileJsonContext
      // (WhenWritingNull + string enums — the original Configuration.json shape). Unchanged code.
      var config = await FileExtensions.ReadJsonFileAsync<SerializableConfig> (CONFIG_DIR, this.GetType().Name);
      if (config is null)
        return;
      Existed = true;
      bool encrypted = !token.IsNullOrWhiteSpace ();
      Logging.Log (3, this, () => $"{(encrypted ? "decrypt" : string.Empty)}");
      if (!token.IsNullOrWhiteSpace ())
        decrypt (config, token);
      IsEncrypted = config.Profiles is null && !config.Secure.IsNullOrWhiteSpace ();
      _profiles = config.Profiles;
    }

    public async Task WriteAsync (string token) {
      var config = new SerializableConfig { Profiles = _profiles };
      bool encrypted = !token.IsNullOrWhiteSpace ();
      Logging.Log (3, this, () => $"{(encrypted ? "encrypt" : string.Empty)}");
      if (encrypted)
        encrypt (config, token);

      Existed = true;
      Directory.CreateDirectory (CONFIG_DIR);
      // Task 8: file path — routes through JsonExtensions -> registry -> ConnectFileJsonContext.
      // Unchanged code.
      await config.WriteJsonFileAsync (CONFIG_DIR, this.GetType().Name);
    }

    // internal instead of private for testing only (plan Task 12 — Configuration
    // encrypt/decrypt round-trip fidelity test; see file header deviation 6).
    internal static void encrypt (SerializableConfig configuration, string token) {
      if (configuration.Profiles is null)
        return;

      // Task 8: blob path — original was reflection-based JsonSerializer.Serialize
      // (configuration.Profiles) with DEFAULT options; now the trim-safe JsonTypeInfo overload
      // with the bare (default-options) ConnectProfileBlobJsonContext — byte-identical output
      // (see file header deviation 3b).
      string json = JsonSerializer.Serialize (configuration.Profiles, ConnectProfileBlobJsonContext.Default.ListProfile);
      byte[] encrypted = SymmetricEncryptor.EncryptString (json, token);
      string base64 = Convert.ToBase64String (encrypted);
      configuration.Secure = base64;
      configuration.Profiles = null;
    }

    // internal instead of private for testing only (plan Task 12 — Configuration
    // encrypt/decrypt round-trip fidelity test; see file header deviation 6).
    internal static void decrypt (SerializableConfig configuration, string token) {
      if (configuration.Secure is null || configuration.Secure.IsNullOrWhiteSpace())
        return;
      try {
        byte[] encrypted = Convert.FromBase64String (configuration.Secure);
        string json = SymmetricEncryptor.DecryptToString (encrypted, token);
        // Task 8: blob path — original was reflection-based
        // JsonSerializer.Deserialize<List<Profile>> (json) with DEFAULT options; now the
        // trim-safe JsonTypeInfo overload with the same bare context (see file header 3b).
        var profiles = JsonSerializer.Deserialize (json, ConnectProfileBlobJsonContext.Default.ListProfile);
        configuration.Profiles = profiles;
        configuration.Secure = null;
      } catch (Exception exc) {
        // macOS port deviation (2026-12-13): the original swallowed this silently; log it at
        // error level so a wrong/weak hardware token (e.g. ioreg unavailable at cold start)
        // is diagnosable from the app log. Behavior is unchanged — Profiles stays null and
        // Authorize.readConfigurationAsync's retry handles the transient case.
        Logging.Log (1, typeof (Configuration), $"config decrypt failed: {exc.GetType ().Name}: {exc.Message}");
      }
    }
  }
}