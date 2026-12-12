// Plan Task 10/12 — fidelity tests for AudibleApi.decryptLicense (pure crypto; no Audible
// credentials needed, plan Section 2.4 / Q10): AES-CBC/PaddingMode.None with key+IV = first/
// second 16 bytes of SHA256(deviceType + serial + accountId + asin), decrypting a zero-padded
// voucher JSON. The fixture is encrypted IN-TEST with the independently derived key/IV and
// asserted to round-trip through the ported decryptLicense (internal visibility via the
// assembly's InternalsVisibleTo("MacBookLibConnect.Core.Tests") — the original codebase uses
// the same "internal instead of private for testing only" convention).
#nullable disable
using System;
using System.Security.Cryptography;
using System.Text;
using core.audiamus.adb.json;
using core.audiamus.booksdb;
using core.audiamus.common;
using core.audiamus.connect;
using core.audiamus.connect.ex;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class AudibleApiTests {

  const string DEVICE_TYPE = "TestDeviceType";
  const string DEVICE_SERIAL = "TESTSERIAL1234567890";
  const string ACCOUNT_ID = "TESTACCOUNT12345";
  const string ASIN = "B0TEST0001";

  static Profile MakeProfile () => new Profile {
    Region = ERegion.us,
    DeviceInfo = new DeviceInfo { Type = DEVICE_TYPE, Serial = DEVICE_SERIAL },
    CustomerInfo = new CustomerInfo { AccountId = ACCOUNT_ID }
  };

  static AudibleApi MakeApi () => new AudibleApi (MakeProfile (), null, null, null, null);

  // Mirrors decryptLicense's derivation: SHA256(deviceType+serial+accountId+asin),
  // first 16 bytes = key, second 16 bytes = iv.
  static void DeriveKeyIv (out byte[] key, out byte[] iv) {
    byte[] hash = SHA256.HashData (Encoding.ASCII.GetBytes (DEVICE_TYPE + DEVICE_SERIAL + ACCOUNT_ID + ASIN));
    key = new byte[16];
    iv = new byte[16];
    Array.Copy (hash, 0, key, 0, 16);
    Array.Copy (hash, 16, iv, 0, 16);
  }

  // Builds the license_response blob exactly as Audible does: zero-padded voucher JSON,
  // AES-CBC/NoPadding encrypted under the derived key/IV, base64-encoded.
  static string EncryptVoucher (string voucherJson) {
    DeriveKeyIv (out byte[] key, out byte[] iv);
    byte[] plain = Encoding.ASCII.GetBytes (voucherJson);
    int paddedLen = (plain.Length / 16 + 1) * 16; // zero-pad to a full multiple of 16
    byte[] padded = new byte[paddedLen];
    Array.Copy (plain, padded, plain.Length);

    using var aes = Aes.Create ();
    aes.Mode = CipherMode.CBC;
    aes.Padding = PaddingMode.None;
    using var encryptor = aes.CreateEncryptor (key, iv);
    using var ms = new MemoryStream ();
    using (var cs = new CryptoStream (ms, encryptor, CryptoStreamMode.Write)) {
      cs.Write (padded, 0, padded.Length);
    }
    return Convert.ToBase64String (ms.ToArray ());
  }

  [Fact]
  public void DecryptLicense_Sha256DerivedKeyIv_RoundTripsVoucherJson () {
    const string VOUCHER_JSON =
      "{\"key\":\"dGVzdC1rZXktMzIxNg==\",\"iv\":\"dGVzdC1pdi0xMjM0NA==\","
      + "\"rules\":[{\"name\":\"Watermark\",\"parameters\":[{\"type\":\"Watermark\",\"expireDate\":\"2030-01-01T00:00:00Z\"}]}]}";

    var api = MakeApi ();
    var license = new ContentLicense {
      asin = ASIN,
      status_code = "Granted",
      license_response = EncryptVoucher (VOUCHER_JSON)
    };

    api.decryptLicense (license);

    Assert.NotNull (license.voucher);
    Assert.Equal ("dGVzdC1rZXktMzIxNg==", license.voucher.key);
    Assert.Equal ("dGVzdC1pdi0xMjM0NA==", license.voucher.iv);
    Assert.NotNull (license.voucher.rules);
    Assert.Single (license.voucher.rules);
    Assert.Equal ("Watermark", license.voucher.rules[0].name);
    Assert.NotNull (license.voucher.rules[0].parameters);
    Assert.Single (license.voucher.rules[0].parameters);
    Assert.Equal ("Watermark", license.voucher.rules[0].parameters[0].type);
    Assert.Equal (new DateTime (2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), license.voucher.rules[0].parameters[0].expireDate);
  }

  [Fact]
  public void DecryptLicense_NotGranted_DoesNotDecrypt () {
    var api = MakeApi ();
    var license = new ContentLicense {
      asin = ASIN,
      status_code = "Denied",
      license_response = EncryptVoucher ("{\"key\":\"x\"}")
    };

    api.decryptLicense (license);

    Assert.Null (license.voucher);
  }

  // Plan Task 12 — license-request-body JSON validity + required fields (checklist item).
  // buildlicenseRequestBody got a testing-only private->internal visibility tweak (AudibleApi.cs
  // file header (4)); the body itself is verbatim from the original AudibleApi.cs:500-514 —
  // verbatim-interpolated, CompactJson'd, then ValidateJson'd (throwing InvalidOperationException
  // on invalid — unreachable for any EDownloadQuality value, pinned here for Normal).
  [Fact]
  public void BuildLicenseRequestBody_ValidCompactJsonWithRequiredFields () {
    string json = AudibleApi.buildlicenseRequestBody (EDownloadQuality.Normal);

    Assert.True (json.ValidateJson ());
    // CompactJson: no whitespace survives outside strings (and this body has none inside)
    Assert.DoesNotContain ("\n", json);
    Assert.DoesNotContain (" ", json);

    // exact compact form — independent expectation of the whole body (original field set,
    // order, and the quality enum's ToString interpolation)
    Assert.Equal (
        "{\"consumption_type\":\"Download\",\"supported_drm_types\":[\"Adrm\",\"Mpeg\"],"
        + "\"quality\":\"Normal\",\"response_groups\":\"last_position_heard,pdf_url,"
        + "content_reference,chapter_info\"}",
        json);

    // required-field spot checks (readable form of the same assertions)
    Assert.Contains ("\"consumption_type\":\"Download\"", json);
    Assert.Contains ("\"supported_drm_types\":[\"Adrm\",\"Mpeg\"]", json);
    Assert.Contains ("\"quality\":\"Normal\"", json);
    Assert.Contains ("\"response_groups\":\"last_position_heard,pdf_url,content_reference,chapter_info\"", json);

    // the quality field tracks the enum's name (the original interpolates {quality} directly —
    // no reduced-choices mapping on this path)
    Assert.Contains ("\"quality\":\"Extreme\"",
        AudibleApi.buildlicenseRequestBody (EDownloadQuality.Extreme));
  }
}