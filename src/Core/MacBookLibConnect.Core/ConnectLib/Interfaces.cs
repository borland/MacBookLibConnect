// Ported from src/Connect.lib.core/Interfaces.cs — deviations (plan Task 7):
// 1. IBookLibrary widened (additive; supervisor 2026-12-12): added
//    `AccountAliasContext GetAccountId (IProfile profile, bool newAlias)` and
//    `void SetAccountAlias (AccountAliasContext ctxt)`. The concrete BookLibrary (Task 9) already
//    implements both publicly (BookLibrary.cs:139 and :192); the Task 7 port of ExtensionsVarious.cs
//    calls them through the interface so that file compiles standalone ahead of Task 9.
// 2. IProfile.Refresh takes ITokenBearer instead of the concrete TokenBearer (defined in Profile.cs,
//    Task 8) — the same widening pattern as (1), so Task 7 compiles standalone; behavior identical
//    (the only caller, Authorize.cs:267, passes a TokenBearer, which implements ITokenBearer, and
//    Refresh only reads AccessToken/Expiration — both on ITokenBearer). Task 8 note: implement
//    Profile.Refresh with the ITokenBearer parameter.
// 3. CONSEQUENCE of (1) — discovered during the Task 7 build: IBookLibrary is public but IProfile
//    is internal in the original, so adding GetAccountId(IProfile, ...) to the public IBookLibrary
//    triggers CS0051 (inconsistent accessibility). Minimal forced fix: IProfile and the four
//    interfaces appearing in its member signatures (IAuthorization, ITokenBearer, IDeviceInfo,
//    ICustomerInfo) are declared public. Behaviorally inert in the port: in the original none of
//    these five interfaces has a consumer outside Connect.lib.core (verified 2026-12-12); the
//    ported assembly's real external surface is the Task 11 C-ABI facade; and the internal
//    implementors (Profile, TokenBearer, Authorization, DeviceInfo, CustomerInfo — Task 8) keep
//    their original internal visibility (internal classes may implement public interfaces).
// Plus original BOM not carried over.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using core.audiamus.aux;
using core.audiamus.booksdb;
using core.audiamus.common;

namespace core.audiamus.connect {
  public interface IProfile {
    uint Id { get; }
    bool PreAmazon { get; }
    ERegion Region { get; }
    IAuthorization Authorization { get; }
    ICustomerInfo CustomerInfo { get; }
    IDeviceInfo DeviceInfo { get; }
    ITokenBearer Token { get; }
    IEnumerable<KeyValuePair<string, string>> Cookies { get; }
    string PrivateKey { get; }
    string AdpToken { get; }
    string StoreAuthentCookie { get; }

    void Refresh (ITokenBearer token);
  }

  public interface IAuthorization {
    string AuthorizationCode { get;}
    string CodeVerifier { get; }
  }
      
  public interface ITokenBearer {
    string RefreshToken { get; }
    string AccessToken { get; }
    DateTime Expiration { get; }
  }

  public interface IDeviceInfo {
    string Type { get; }
    string Name { get; }
    string Serial { get; set; }
  }

  public interface ICustomerInfo {
    string Name { get; }
    string AccountId { get; }
  }

  public interface IProfileKey {
    uint Id { get; }
    ERegion Region { get; }
    string AccountId { get; }
  }

  public interface IProfileKeyEx : IProfileKey {
    string AccountName { get; }
    string DeviceName{ get; }
  }

  public interface IProfileAliasKey {
    string AccountAlias { get; }
    ERegion Region { get; }
  }

  public interface ICancellation {
    CancellationToken CancellationToken { get; }
  }

  public interface IBookLibrary {
    IEnumerable<Book> GetBooks (ProfileId profileId);
    void GetChapters (IBookCommon item);
    IEnumerable<Chapter> GetChaptersFlattened (IBookCommon item, List<List<ChapterExtract>> accuChapters);
    EConversionState GetPersistentState (Conversion conversion);
    void SavePersistentState (Conversion conversion, EConversionState state);
    AccountAliasContext GetAccountId (IProfile profile, bool newAlias);
    void SetAccountAlias (AccountAliasContext ctxt);
  }

  public interface IAudibleApi : IProfileAliasKey, IDisposable {
    Func<Task> RefreshTokenAsyncFunc { get; }
    Func<AccountAliasContext, bool> GetAccountAliasFunc { set; }
    Task<adb.json.LibraryResponse> GetLibraryAsync (bool resync);
    Task<string> GetAccountInfoAsync ();
    Task<string> GetUserProfileAsync ();
    Task<bool> GetActivationBytesAsync ();
    Task<adb.json.LicenseResponse> GetDownloadLicenseAsync (
      string asin, EDownloadQuality quality
    );
    Task<bool> DownloadAsync (
      Conversion conversion, Action<Conversion, long> progressAction, CancellationToken cancToken
    );
    Task<bool> DecryptAsync (
      Conversion conversion, Action<Conversion, TimeSpan> progressAction, CancellationToken cancToken
    );
    Task DownloadCoverImagesAsync ();
    Task UpdateMetaInfo (IEnumerable<Component> components, Action<IEnumerable<Component>> onDone);
    Task<bool> GetDownloadLicenseAndSaveAsync (Conversion conversion, EDownloadQuality quality);
    IEnumerable<Book> GetBooks ();
    void SavePersistentState (Conversion conversion, EConversionState state);
    void RestorePersistentState (Conversion conversion);
    EConversionState GetPersistentState (Conversion conversion);
    void CheckUpdateFilesAndState (
      IDownloadSettings downloadSettings, 
      IExportSettings exportSettings, 
      Action<IConversion> callbackRefConversion,
      IInteractionCallback<InteractionMessage<BookLibInteract>, bool?> interactCallback
    );

  }
}