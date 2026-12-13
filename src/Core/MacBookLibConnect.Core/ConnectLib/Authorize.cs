// Ported from src/Connect.lib.core/Authorize.cs — deviations (plan Task 8):
// 1. "#nullable disable" added (the original project compiles nullable-oblivious; the ported
//    solution builds with Nullable=enable and the null-returning/default-parameter paths would
//    warn); original BOM not carried over.
// 2. WIDENED ITokenBearer (Task 7 deviation 2): the refreshToken call `profile.Refresh
//    (bearer)` (original Authorize.cs:267) now binds to IProfile.Refresh (ITokenBearer) —
//    bearer is a concrete TokenBearer, which converts implicitly; behavior identical (Profile.cs
//    Refresh only reads AccessToken/Expiration).
// 3. buildRegisterBody: `private` in the original -> `internal` here, per the plan Task 8
//    acceptance ("buildDeviceSerial/buildClientId/createCodeVerifier/createSHA256CodeChallenge/
//    buildRegisterBody reachable from the test project") — the same pattern as the original's
//    own "internal instead of private for testing only" members (addProfileToConfig,
//    updateProfile, which keep that comment verbatim). No behavior change.
// 4. Token-provider seam unchanged: the constructor takes a ConfigTokenDelegate (Delegates.cs,
//    Task 7) exactly as the original did (AudibleClient.cs:59 passes its getConfigurationToken
//    method group). The concrete hardware-token implementation is
//    ConfigTokenProvider.getConfigurationToken (ConfigToken.cs — the original
//    AudibleClient.getConfigurationToken body, AudibleClient.cs:230-254, lifted out ahead of
//    Task 10); Task 10's AudibleClient wires it there. Nothing in this file references any
//    Task 9/10 concrete type.
// 5. Everything else verbatim: the iPhone-emulation registration body (device_model "iPhone",
//    app_name "Audible", the throttling-fix version constants IOS_VERSION="26.2" /
//    APP_VERSION="4.60" / SOFTWARE_VERSION="46000856" per
//    https://github.com/audiamus/BookLibConnect/issues/211#issuecomment-6374898186 — including
//    the commented-out older values), the /auth/register + /auth/deregister + /auth/token
//    endpoints, the api.amazon./api.audible. authorities per profile region, the PKCE
//    auth_data (code_verifier/code_algorithm SHA-256/client_domain DeviceLegacy), the
//    RegistrationResponse parsing into Profile.Update, and the refresh-token flow.
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using core.audiamus.aux;
using core.audiamus.aux.ex;
using core.audiamus.connect.ex;
using static core.audiamus.aux.Logging;

namespace core.audiamus.connect {

  class Authorize {
    const string APP_NAME = "Audible";

    const string HTTP_AUTHORITY_AMZN = @"https://api.amazon.";
    const string HTTP_AUTHORITY_ADBL = @"https://api.audible.";
    const string HTTP_PATH_REGISTER = @"/auth/register";
    const string HTTP_PATH_DEREGISTER = @"/auth/deregister";
    const string HTTP_PATH_TOKEN = @"/auth/token";

    // The following fix was suggested by https://github.com/mkb79 to address the "throttling issue"
    // https://github.com/audiamus/BookLibConnect/issues/211#issuecomment-6374898186
    // All version consancts are set to higher values

    //const string IOS_VERSION = "15.0.0";
    //const string APP_VERSION = "3.56.2";
    //const string SOFTWARE_VERSION = "35602678";

    const string IOS_VERSION = "26.2";
    const string APP_VERSION = "4.60";
    const string SOFTWARE_VERSION = "46000856";


    private IAuthorizeSettings Settings { get; }

    //private Uri BaseUri => HttpClientAmazon?.BaseAddress;

    private Configuration Configuration { get; set; }

    // macOS port deviation (2026-12-13): serializes configuration reads. Configuration is
    // assigned BEFORE its read completes, so a concurrent GetRegisteredProfilesAsync caller
    // could observe the half-initialized instance and get a null profile list (the bootstrap
    // "could not read registered profiles" failure raced the Profiles view's load).
    // readConfigurationAsync now holds this lock across the whole read, so late callers wait
    // for the in-flight read instead of seeing a half-populated Configuration.
    private readonly SemaphoreSlim configReadLock = new (1, 1);

    private ConfigTokenDelegate GetTokenFunc { get; }

    public HttpClientEx HttpClientAmazon { get; private set; }
    public HttpClientEx HttpClientAudible { get; private set; }

    public Action WeakConfigEncryptionCallback { private get; set; }

    public Authorize (ConfigTokenDelegate getTokenFunc, IAuthorizeSettings settings) {
      Log (3, this);
      GetTokenFunc = getTokenFunc;
      Settings = settings;
    }

    internal IProfile GetProfile (IProfileKey key) => Configuration?.Get (key);

    public async Task<(bool, IProfile)> RegisterAsync (Profile profile) {
      using var _ = new LogGuard (3, this);

      ensureHttpClient (profile);

      try {
        var request = buildRegisterRequest (profile);

        var http = httpClient (profile);

        await request.LogAsync (4, this, http.DefaultRequestHeaders, http.CookieContainer, http.BaseAddress);

        var response = await http.SendAsync (request);
        await response.LogAsync (4, this, http.CookieContainer, http.BaseAddress);

        response.EnsureSuccessStatusCode ();
        string content = await response.Content.ReadAsStringAsync ();

        return await addProfileToConfig (profile, content);
      } catch (Exception exc) {
        Log (1, this, () => exc.Summary ());
        return (false, null);
      }
    }

    // internal instead of private for testing only
    internal async Task<(bool, IProfile)> addProfileToConfig (Profile profile, string content) {
      bool succ = updateProfile (profile, content);
      if (!succ)
        return (false, null);

      await readConfigurationAsync ();

      // Never replace an existing-but-undecryptable config (see Configuration.IsUnreadable).
      if (Configuration.IsUnreadable) {
        Log (1, this, () => "configuration present but unreadable — not adding profile (would overwrite existing profiles)");
        return (false, null);
      }

      IProfile prevProfile = Configuration.AddOrReplace (profile);

      await WriteConfigurationAsync ();

      return (true, prevProfile);
    }

    public async Task<bool> DeregisterAsync (IProfile profile) {
      ensureHttpClient (profile);
      try {
        await refreshTokenAsync (profile);

        var request = buildDeregisterRequest (profile);

        var http = httpClient (profile);

        await request.LogAsync (4, this, http.DefaultRequestHeaders, http.CookieContainer, http.BaseAddress);

        var response = await http.SendAsync (request);
        await response.LogAsync (4, this, http.CookieContainer, http.BaseAddress);

        response.EnsureSuccessStatusCode ();
        string content = await response.Content.ReadAsStringAsync ();

        return true;
      } catch (Exception exc) {
        Log (1, this, () => exc.Summary ());
        return false;
      }
    }

    public async Task<EAuthorizeResult> RemoveProfileAsync (IProfileKey key) {
      Log (3, this, () => key.ToString());

      IProfile profile = Configuration.Remove (key);
      if (profile is null)
        return EAuthorizeResult.removeProfileFailed;
      await WriteConfigurationAsync ();

      // TODO modify/test
      //bool succ = await DeregisterAsync (profile);
      //EAuthorizeResult result = succ ? EAuthorizeResult.succ : EAuthorizeResult.deregistrationFailed;
      //return result;
      return EAuthorizeResult.succ;
    }

    internal async Task WriteConfigurationAsync () {
      Log (3, this);

      if (Configuration is null)
        return;
      if (Configuration.IsUnreadable) {
        Log (1, this, () => "configuration present but unreadable — write skipped to preserve existing profiles");
        return;
      }
      var result = GetTokenFunc?.Invoke ();

      bool existed = Configuration.Existed;
      await Configuration.WriteAsync (result?.Token);

      if (!existed && (result?.Weak ?? false))
        WeakConfigEncryptionCallback?.Invoke ();

    }

    private HttpClientEx httpClient (IProfile profile) => profile.PreAmazon ? HttpClientAudible : HttpClientAmazon;

    private void ensureHttpClient (IProfile profile) {
      string domain = Locale.FromCountryCode (profile.Region).Domain;

      HttpClientAmazon = ensureHttpClient (HTTP_AUTHORITY_AMZN, HttpClientAmazon);
      HttpClientAudible = ensureHttpClient (HTTP_AUTHORITY_ADBL, HttpClientAudible);

      HttpClientEx ensureHttpClient (string authority, HttpClientEx httpClient) {

        Uri baseUri = new Uri (authority + domain);

        if (httpClient is not null) {
          if (httpClient.BaseAddress == baseUri)
            return httpClient;
          else
            httpClient.Dispose ();
        }

        return HttpClientEx.Create (baseUri);

      }

    }

    public async Task RefreshTokenAsync (IProfile profile) =>
      await RefreshTokenAsync (profile, false);

    internal async Task RefreshTokenAsync (IProfile profile, bool onAutoRefreshOnly) {
      using var _ = new LogGuard (3, this, () => $"auto={Settings?.AutoRefresh}, onAutoRefeshOnly={onAutoRefreshOnly}");
      ensureHttpClient (profile);

      await readConfigurationAsync ();

      if (onAutoRefreshOnly && (Settings?.AutoRefresh ?? false)) {
        if (profile is Profile prof1 && (Configuration.Profiles?.Contains (prof1) ?? false))
          await refreshTokenAsync (prof1);
        else {
          Profile prof2 = Configuration.Profiles?.FirstOrDefault (d => d.Matches (profile));
          if (prof2 is not null)
            await refreshTokenAsync (prof2);
        }
        await WriteConfigurationAsync ();
      }
    }

    private async Task refreshTokenAsync (IProfile profile) {
      if (profile is null)
        return;

      using var _ = new LogGuard (3, this);

      try {
        if (DateTime.UtcNow < profile.Token.Expiration - TimeSpan.FromMinutes (5))
          return;

        Log (3, this, () => "from server");

        HttpRequestMessage request = buildRefreshRequest (profile);

        var http = httpClient (profile);

        await request.LogAsync (4, this, http.DefaultRequestHeaders, http.CookieContainer, http.BaseAddress);

        var response = await http.SendAsync (request);
        await response.LogAsync (4, this, http.CookieContainer, http.BaseAddress);

        response.EnsureSuccessStatusCode ();
        string content = await response.Content.ReadAsStringAsync ();

        refreshToken (profile, content);
      } catch (Exception exc) {
        Log (1, this, () => exc.Summary ());
      }
    }

    private HttpRequestMessage buildRefreshRequest (IProfile profile) {

      var content = new Dictionary<string, string> {
        ["app_name"] = APP_NAME,
        ["app_version"] = APP_VERSION,
        ["source_token"] = profile.Token.RefreshToken,
        ["requested_token_type"] = "access_token",
        ["source_token_type"] = "refresh_token"
      };

      var http = httpClient (profile);

      Uri uri = new Uri (HTTP_PATH_TOKEN, UriKind.Relative);

      var request = new HttpRequestMessage {
        Method = HttpMethod.Post,
        RequestUri = uri,
        Content = new FormUrlEncodedContent (content)
      };
      request.Headers.Add ("x-amzn-identity-auth-domain", http.BaseAddress.Host);
      request.Headers.Add ("Accept", "application/json");
      return request;
    }

    private void refreshToken (IProfile profile, string json) {
      try {
        var jsonDoc = JsonDocument.Parse (json);
        var elRoot = jsonDoc.RootElement;

        string accessToken = elRoot.GetProperty ("access_token").GetString ();
        int expires = elRoot.GetProperty ("expires_in").GetInt32();
        DateTime expiration = DateTime.UtcNow.AddSeconds (expires);

        var bearer = new TokenBearer (
          elRoot.GetProperty ("access_token").GetString (),
          DateTime.UtcNow.AddSeconds (expires)
        );

        // Task 7 deviation (2): binds to IProfile.Refresh (ITokenBearer) — TokenBearer
        // converts implicitly; behavior identical to the original concrete-TypeBearer call.
        profile.Refresh (bearer);

      } catch (Exception exc) {
        Log (1, this, () => exc.Summary ());
      }

    }

    public async Task<IEnumerable<IProfile>> GetRegisteredProfilesAsync () {
      // Always route through readConfigurationAsync (lock + null-guard inside) so a concurrent
      // caller waits for an in-flight read instead of observing a half-initialized instance.
      await readConfigurationAsync ();
      return Configuration.GetSorted ();
    }

    private async Task readConfigurationAsync () {
      await configReadLock.WaitAsync ();
      try {
        using var _ = new LogGuard (3, this);

        if (Configuration is not null)
          return;
        Configuration = new Configuration ();
        await readConfigAsync (false);
        if (Configuration.IsEncrypted)
          await readConfigAsync (true);

        // macOS port deviation (2026-12-13): a failed decrypt leaves Profiles null while the
        // file exists and Secure is still set (Profile.decrypt swallows the exception, as the
        // original did). The historical cause was a weak hardware token from a failed ioreg subprocess (now
        // read in-process via gethostuuid — see PlatformInfo.cs). Re-attempt the encrypted
        // read once as a belt-and-braces measure. A persistent failure (config encrypted on another machine)
        // stays failed, as in the original.
        if (Configuration.Existed && Configuration.Profiles is null && Configuration.IsEncrypted) {
          Log (1, this, () => "config decrypt failed — retrying the encrypted read once");
          await readConfigAsync (true);
        }

        async Task readConfigAsync (bool enforce) {
          var cfgToken = GetTokenFunc?.Invoke (enforce);
          await Configuration.ReadAsync (cfgToken?.Token);
        }
      } finally {
        configReadLock.Release ();
      }
    }

    private HttpRequestMessage buildRegisterRequest (IProfile profile) {
      ILocale locale = profile.Region.FromCountryCode ();
      Uri uri = new Uri (HTTP_PATH_REGISTER, UriKind.Relative);
      string jsonBody = buildRegisterBody (profile, locale);
      HttpContent content = new StringContent (jsonBody, Encoding.UTF8, "application/json");
      var request = new HttpRequestMessage {
        Method = HttpMethod.Post,
        RequestUri = uri,
        Content = content
      };
      request.Headers.Accept.Add (new MediaTypeWithQualityHeaderValue ("application/json"));

      return request;
    }

    private HttpRequestMessage buildDeregisterRequest (IProfile profile) {
      Uri uri = new Uri (HTTP_PATH_DEREGISTER, UriKind.Relative);

      var content = new Dictionary<string, string> {
        ["deregister_all_existing_accounts"] = "false",
      };

      var request = new HttpRequestMessage {
        Method = HttpMethod.Post,
        RequestUri = uri,
        Content = new FormUrlEncodedContent (content)
      };
      request.Headers.Add ("Authorization", $"Bearer {profile.Token.AccessToken}");
      request.Headers.Add ("Accept", "application/json");

      return request;
    }

    // internal instead of private for testing only (plan Task 8 acceptance — the original was
    // private; widened like this file's other testing-only members; see file header deviation 3)
    internal string buildRegisterBody (IProfile profile, ILocale locale) {
      string json = $@"{{
        ""requested_token_type"":
            [""bearer"", ""mac_dms"", ""website_cookies"",
             ""store_authentication_cookie""],
        ""cookies"": {{
          ""website_cookies"": [],
          ""domain"": "".amazon.{locale.Domain}""
        }},
        ""registration_data"": {{
          ""domain"": ""Device"",
          ""app_version"": ""{APP_VERSION}"",
          ""device_serial"": ""{profile.DeviceInfo.Serial}"",
          ""device_type"": ""{AudibleLogin.DEVICE_TYPE}"",
          ""device_name"":
              ""%FIRST_NAME%%FIRST_NAME_POSSESSIVE_STRING%%DUPE_STRATEGY_1ST%Audible for iPhone"",
          ""os_version"": ""{IOS_VERSION}"",
          ""software_version"": ""{SOFTWARE_VERSION}"",
          ""device_model"": ""iPhone"",
          ""app_name"": ""{APP_NAME}""
          }},
        ""auth_data"": {{
          ""client_id"": ""{AudibleLogin.buildClientId(profile.DeviceInfo.Serial)}"",
          ""authorization_code"": ""{profile.Authorization.AuthorizationCode}"",
          ""code_verifier"": ""{profile.Authorization.CodeVerifier}"",
          ""code_algorithm"": ""SHA-256"",
          ""client_domain"": ""DeviceLegacy""
        }},
        ""requested_extensions"": [""device_info"", ""customer_info""]
      }}";

      if (Logging.Level >= 4) {
        string file = json.WriteTempTextFile ();
        Log (4, this, () => $"buildRegisterBody: {file}");
      }

      json = json.CompactJson ();

      if (!json.ValidateJson ())
        throw new InvalidOperationException ("invalid json");

      return json;
    }


    // internal instead of private for testing only
    internal bool updateProfile (Profile profile, string json) {
      try {
        if (Logging.Level >= 3) {
          const string REGISTRATION = "RegistrationResponse";
          if (Logging.Level >= 4)
            json.WriteTempJsonFile (REGISTRATION);
          string jsonCleaned = json.ExtractJsonStructure ();
          if (jsonCleaned is not null)
          jsonCleaned.WriteTempJsonFile (REGISTRATION + "(cleared)");
        }
        var root = adb.json.RegistrationResponse.Deserialize (json);
        if (root is null)
          return false;

        var response = root.response;
        var success = response.success;
        var extensions = success.extensions;
        var device_info = extensions.device_info;

        var deviceInfo = new DeviceInfo {
          Name = device_info.device_name,
          Type = device_info.device_type,
          Serial = device_info.device_serial_number
        };

        var customer_info = extensions.customer_info;

        var customerInfo = new CustomerInfo {
          Name = customer_info.name,
          AccountId = customer_info.user_id
        };

        var tokens = success.tokens;
        var website_cookies = tokens.website_cookies;

        var cookies = new List<KeyValuePair<string, string>> ();
        if (website_cookies is not null)
          foreach (var cookie in website_cookies) {
            cookies.Add (new KeyValuePair<string, string> (
              cookie.Name,
              cookie.Value.Replace ("\"", "")
            ));
          }

        var store_authentication_cookie = tokens.store_authentication_cookie;
        string storeAuthentCookie = store_authentication_cookie.cookie;

        var mac_dms = tokens.mac_dms;
        string devicePrivateKey = mac_dms.device_private_key;
        string adpToken = mac_dms.adp_token;

        var bearer = tokens.bearer;
        int.TryParse (bearer.expires_in, out var expires);

        var tokenBearer = new TokenBearer (
          bearer.access_token,
          bearer.refresh_token,
          DateTime.UtcNow.AddSeconds (expires)
        );

        profile.Update (
          tokenBearer,
          cookies,
          deviceInfo,
          customerInfo,
          devicePrivateKey,
          adpToken,
          storeAuthentCookie);

      } catch (Exception exc) {
        //Log (1, this, () => exc.Summary ());
        Log (1, this, () => exc.ToString());
        return false;
      }
      return true;
    }

  }
}