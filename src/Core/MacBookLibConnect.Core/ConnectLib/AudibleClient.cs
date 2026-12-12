// Ported from src/Connect.lib.core/AudibleClient.cs — verbatim except:
// (1) MANDATORY WIRING (plan Task 10; ConfigToken.cs header): the original line 59
//     `Authorize = new Authorize(getConfigurationToken, authSettings);` passed this class's
//     private getConfigurationToken method group as the ConfigTokenDelegate. That token logic
//     was lifted out to ConfigTokenProvider.getConfigurationToken in Task 8 (ConfigToken.cs),
//     so the constructor now reads (exactly the wiring example from ConfigToken.cs's header):
//       Authorize = new Authorize (enforce => ConfigTokenProvider.getConfigurationToken (ConfigSettings, enforce), authSettings);
//     and the duplicated private getConfigurationToken method (original lines 230-254) is REMOVED
//     — its body now lives in ConfigTokenProvider and is NOT copied here (no logic duplication).
// (2) Consequence of (1): `using System.Text;` and `using core.audiamus.sysmgmt;` dropped —
//     they existed only for the removed method (StringBuilder / HardwareId / MotherboardInfo).
//     `using core.audiamus.aux.ex;` stays (IsNullOrWhiteSpace in fromFileAsync).
// (3) `#nullable disable` added (the original project compiles nullable-oblivious; the ported
//     solution builds with Nullable=enable);
// (4) original BOM not carried over.
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using core.audiamus.aux;
using core.audiamus.aux.ex;
using core.audiamus.common;
using core.audiamus.connect.ex;
using static core.audiamus.aux.Logging;

namespace core.audiamus.connect {
  public class AudibleClient {

    private IAudibleApi _audibleApi;
    private AudibleLogin AudibleLogin { get; }
    private Authorize Authorize { get; }
    private BookLibrary BookLibrary { get; }

    private ProfileBundle Profile { get; set; }
    private IAuthorizeSettings AuthorizeSettings { get; }

    public IProfileKey ProfileKey => Profile?.Key;
    public IProfileAliasKey ProfileAliasKey => Profile?.AliasKey;

    public ConfigSettings ConfigSettings { get; }
    public IBookLibrary BookLibraryExcerpt => BookLibrary;

    public Action WeakConfigEncryptionCallback { set => Authorize.WeakConfigEncryptionCallback = value; }

    public IAudibleApi Api {
      get {
        if (_audibleApi is null) {
          if (Profile is null)
            return null;

          _audibleApi = new AudibleApi (
            Profile.Profile, 
            Authorize.HttpClientAmazon, 
            Authorize.HttpClientAudible, 
            BookLibrary,
            Authorize.RefreshTokenAsync);
        }
        return _audibleApi;
      }
    }

    internal AudibleApi FullApi => _audibleApi as AudibleApi;

    public AudibleClient (ConfigSettings configSettings, IAuthorizeSettings authSettings, string dbDir = null) {
      Log (3, this);

      ConfigSettings = configSettings;
      if (ConfigSettings is not null)
        ConfigSettings.ChangedSettings += settings_ChangedSettings;
      AuthorizeSettings = authSettings;
      BookLibrary = new BookLibrary (dbDir);
      Authorize = new Authorize (enforce => ConfigTokenProvider.getConfigurationToken (ConfigSettings, enforce), authSettings);
      AudibleLogin = new AudibleLogin ();
    }


    public async Task<RegisterResult> ConfigFromExternalLoginAsync (
      ERegion region,
      bool withPreAmazonUsername,
      Callbacks callbacks
    ) {
      Log (3, this, () => $"reg={region}, preAmznAccnt={withPreAmazonUsername}");
      Uri uri = ConfigBuildNewLoginUri (region, withPreAmazonUsername);

      if (callbacks.ExternalLoginCallback is null)
        return null;

      Uri responseUri = callbacks.ExternalLoginCallback (uri);
      
      var result = await ConfigParseExternalLoginResponseAsync (responseUri, callbacks);
      
      return result;
    }

    public Uri ConfigBuildNewLoginUri (
      ERegion region,
      bool withPreAmazonUsername
    ) {
      Log (3, this, () => $"reg={region}, preAmznAccnt={withPreAmazonUsername}");
      disposeProfileAndApi ();

      return AudibleLogin.BuildAuthUri (region, withPreAmazonUsername);
    }

    public async Task<RegisterResult> ConfigParseExternalLoginResponseAsync (
      Uri uri,
      Callbacks callbacks
    ) {
      using var _ = new LogGuard (3, this);

      var profile = AudibleLogin.ParseExternalResponse(uri);

      if (profile is null) {
        Log (1, this, () => "response parsing failed.");
        return new RegisterResult(EAuthorizeResult.authorizationFailed, null, null);
      }

      var (succ, prevProfile) = await Authorize.RegisterAsync (profile);
      if (!succ)
        return new RegisterResult (EAuthorizeResult.registrationFailed, null, null);

      EAuthorizeResult result = EAuthorizeResult.succ;

      if (profile.Matches (prevProfile))
        Profile = null;

      // TODO modify/test
      //bool deregister = prevProfile is not null &&
      //  (callbacks.DeregisterDeviceConfirmCallback?.Invoke (prevProfile.CreateKeyEx ()) ?? true);

      //if (deregister) {
      //  succ = await Authorize.DeregisterAsync (prevProfile);
      //  if (!succ)
      //    result = EAuthorizeResult.deregistrationFailed;
      //}
      bool deregister = prevProfile is not null;
      if (deregister)
        result = EAuthorizeResult.deregistrationFailed;
      
      return new (result, profile.CreateKeyEx(), prevProfile?.DeviceInfo?.Name);
    }

    public async Task<IProfileAliasKey> ConfigFromFileAsync (
      IProfileAliasKey aliasKey,
      Func<AccountAliasContext, bool> getAccountAliasFunc
    ) {
      Log (3, typeof (AudibleClient), () => aliasKey?.ToString());
      disposeProfileAndApi ();
      var resultKey = await fromFileAsync (aliasKey, getAccountAliasFunc);
      return resultKey;
    }

    public IEnumerable<AccountAlias> GetAccountAliases () => 
      BookLibrary.GetAccountAliases ();

    public void SetAccountAlias (IProfileKey key, string alias) =>
      BookLibrary.SetAccountAlias (key, alias);
  

    public async Task<string> GetProfileAliasAsync (
      IProfileKey key, Func<AccountAliasContext, bool> getAccountAliasFunc, bool newAlias
    ) {
      var profiles = await Authorize.GetRegisteredProfilesAsync ();
      if (profiles is null)
        return null;

      var profile = profiles.FirstOrDefault (p => p.Region == key.Region && string.Equals (p.CustomerInfo.AccountId, key.AccountId));
      if (profile is null)
        return null;
      string alias = profile.GetAccountAlias (BookLibrary, getAccountAliasFunc, newAlias);
      return alias;
    }

    public async Task<IEnumerable<IProfileKeyEx>> GetProfilesAsync () {
      Log (3, this);
      var profiles = await Authorize.GetRegisteredProfilesAsync ();
      if (profiles is null)
        return null;

      var profileKeys = profiles
        .Select (p => p.CreateKeyEx ())
        .ToList ();
      return profileKeys;
    }

    public async Task<EAuthorizeResult> RemoveProfileAsync (IProfileKey key) {
      Log (3, this, () => key.ToString());
      var result = await Authorize.RemoveProfileAsync (key);
      if (result >= EAuthorizeResult.succ) {
        BookLibrary.RemoveAccountId (key);
        setProfile (null, null);
      }
      return result;
    }

    public async Task<bool?> ChangeProfileAsync (IProfileKey key, bool aliasChanged) {
      Log (3, this, () => key.ToString());
      //Key may be the same but profile could still be different, check Id instead
      bool profileChanged = !Profile.MatchesId (key); 
      if (!profileChanged && !aliasChanged)
        return false;

      Log (3, this, () => Authorize?.GetProfile (key)?.CreateAliasKey(BookLibrary, null)?.ToString());
      disposeProfileAndApi ();
      
      var profiles = await Authorize.GetRegisteredProfilesAsync ();
      if (profiles is null)
        return null;

      var profile = profiles.FirstOrDefault (p => p.Matches(key));
      if (profile is null)
        return null;

      setProfile (profile, null);

      if (profileChanged)
        await Authorize.RefreshTokenAsync (profile, true);

      return true;
    }

    private IProfileAliasKey setProfile (IProfile profile, Func<AccountAliasContext, bool> getAccountAliasFunc) {
      if (profile is null) {
        Profile = null;
        return null;
      }

      var key = profile.CreateKey ();
      var aliasKey = profile.CreateAliasKey (BookLibrary, getAccountAliasFunc);
      Profile = new ProfileBundle (profile, key, aliasKey);
      return aliasKey;
    } 

    private void disposeProfileAndApi () {
      Profile = null;
      _audibleApi?.Dispose ();
      _audibleApi = null;
    }

    private async void settings_ChangedSettings (object sender, EventArgs e) => 
      await Authorize.WriteConfigurationAsync ();

    private async Task<IProfileAliasKey> fromFileAsync (
      IProfileAliasKey aliasKey,
      Func<AccountAliasContext, bool> getAccountAliasFunc
    ) {
      var accountAlisases = GetAccountAliases ();
      var profiles = await Authorize.GetRegisteredProfilesAsync ();
      if (profiles is null)
        return null;

      if (aliasKey is not null) {
        profiles = profiles.Where (p => p.Region == aliasKey.Region); 
        if (!aliasKey.AccountAlias.IsNullOrWhiteSpace ()) {
          string accountId = accountAlisases.FirstOrDefault (aa => aa.Alias == aliasKey.AccountAlias)?.AccountId;
          if (accountId is not null)
            profiles = profiles.Where (p => string.Equals(p.CustomerInfo.AccountId, accountId));
        }
      }
      
      if (!profiles.Any ())
        return null;

      var profile = profiles.First ();

      await Authorize.RefreshTokenAsync (profile, true);

      var resultKey = setProfile (profile, getAccountAliasFunc);
      return resultKey;
    }


  }
}
