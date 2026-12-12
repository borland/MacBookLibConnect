// Plan Task 12 — Configuration encrypt/decrypt round-trip via SymmetricEncryptor (checklist:
// "Configuration encrypt/decrypt round-trip via SymmetricEncryptor"). Task 8's tests covered
// the JSON blob SHAPE (ConnectProfileBlobJsonContext default-options round-trip); this covers
// the COMPOSITION the original performs in Configuration.encrypt/decrypt (Profile.cs): blob
// JSON -> SymmetricEncryptor.EncryptString(token) -> base64 "Secure" (Profiles nulled), and
// back. The two methods got a testing-only private->internal visibility tweak (Profile.cs
// header deviation 6); they are pure — no file I/O — so the real user config directory
// (CONFIG_DIR via ApplEnv.LocalApplDirectory, used by ReadAsync/WriteAsync) is deliberately
// NOT touched by these tests. Original behavior confirmed against src/Connect.lib.core/Profile.cs:
// encrypt no-ops on null Profiles; decrypt no-ops on null/blank Secure and CATCHES ALL
// EXCEPTIONS (a wrong token or tampered blob leaves the config object untouched).
using System;
using System.Collections.Generic;
using core.audiamus.aux;
using core.audiamus.common;
using core.audiamus.connect;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class ConfigurationEncryptionTests {

  const string TOKEN = "test-config-token-123";

  // MINIMUM_ENCRYPTED_MESSAGE_BYTE_SIZE of the ported SymmetricEncryptor (see its test file)
  const int MinEncryptedMessageByteSize = 96;

  // fixed expiration (encrypt/decrypt never validate the token; a fixed Utc value keeps the
  // blob round-trip assertion exact and race-free)
  static readonly DateTime EXPIRATION = new (2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

  static Configuration.SerializableConfig MakeConfig () => new () {
    Profiles = new List<Profile> {
      new Profile (ERegion.de, new TokenBearer ("Atna|x", EXPIRATION), null, "S1")
    }
  };

  [Fact]
  public void EncryptDecrypt_RoundTripsProfilesViaSymmetricEncryptor () {
    var config = MakeConfig ();

    Configuration.encrypt (config, TOKEN);

    // encrypted shape (original): Profiles nulled, Secure carries the base64 blob
    Assert.Null (config.Profiles);
    Assert.NotNull (config.Secure);
    Assert.True (Convert.FromBase64String (config.Secure).Length >= MinEncryptedMessageByteSize);

    Configuration.decrypt (config, TOKEN);

    // decrypted shape: Secure consumed, Profiles restored through the blob JSON path
    Assert.Null (config.Secure);
    Assert.NotNull (config.Profiles);
    Profile back = Assert.Single (config.Profiles);
    Assert.Equal (ERegion.de, back.Region);
    Assert.Equal ("Atna|x", back.Token.AccessToken);
    Assert.Equal (EXPIRATION, back.Token.Expiration);
    Assert.Equal ("S1", back.DeviceInfo.Serial);

    // null edge cases (original early-returns): encrypt with null Profiles is a no-op ...
    var empty = new Configuration.SerializableConfig ();
    Configuration.encrypt (empty, TOKEN);
    Assert.Null (empty.Secure);
    // ... and decrypt with null Secure is a no-op
    Configuration.decrypt (empty, TOKEN);
    Assert.Null (empty.Profiles);
  }

  [Fact]
  public void Decrypt_WrongToken_LeavesConfigUnchanged () {
    var config = MakeConfig ();
    Configuration.encrypt (config, TOKEN);
    string secure = config.Secure;

    // decrypt catches ALL exceptions (original behavior): the wrong password fails the
    // SymmetricEncryptor HMAC signature check ("Invalid signature") and the config is left
    // exactly as encrypt produced it — Secure intact, Profiles still null
    Configuration.decrypt (config, "wrong-token");

    Assert.Equal (secure, config.Secure);
    Assert.Null (config.Profiles);
  }

  [Fact]
  public void Decrypt_TamperedSecure_LeavesConfigUnchanged () {
    var config = MakeConfig ();
    Configuration.encrypt (config, TOKEN);

    // flip one base64 character (to another valid alphabet character, so FromBase64String
    // still succeeds): the tampered payload fails the signature check -> CryptographicException
    // -> decrypt's catch-all leaves the config untouched (Secure keeps the tampered value)
    char [] chars = config.Secure.ToCharArray ();
    int mid = chars.Length / 2;
    chars [mid] = chars [mid] == 'A' ? 'B' : 'A';
    config.Secure = new string (chars);

    Configuration.decrypt (config, TOKEN);

    Assert.Equal (new string (chars), config.Secure);
    Assert.Null (config.Profiles);
  }
}